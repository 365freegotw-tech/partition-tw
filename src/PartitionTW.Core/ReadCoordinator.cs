using System.Diagnostics;

namespace PartitionTW.Core;

public interface IReadProbeSource
{
    Task WarmupAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task ResetAsync(CancellationToken cancellationToken) => WarmupAsync(cancellationToken);
    Task<string> QueryAsync(string action, int disk, int partition, CancellationToken cancellationToken);
}

public sealed record SafetyProbe(bool IsDirty, bool IsEncrypted, bool IsPageFile, string? DirtyError = null);
public sealed record VolumeDetails(string FileSystem, string Label, ulong FreeBytes, bool OtherWindows);
public sealed record SizeDetails(ulong SupportedMin, ulong SupportedMax);

public sealed class ReadCoordinator(IReadProbeSource source, TimeSpan? itemTimeout = null, TimeSpan? totalTimeout = null, TimeSpan? warmupTimeout = null)
{
    public TimeSpan WarmupTimeout { get; } = warmupTimeout ?? TimeSpan.FromSeconds(90);
    public TimeSpan ItemTimeout { get; } = itemTimeout ?? TimeSpan.FromSeconds(45);
    public TimeSpan? TotalTimeout { get; } = totalTimeout;

    public TimeSpan GetQueryTimeout(int diskCount) =>
        TotalTimeout ?? TimeSpan.FromSeconds(Math.Min(180, Math.Max(60, diskCount * 30)));

    public TimeSpan GetOverallTimeout(int diskCount) =>
        WarmupTimeout + GetQueryTimeout(diskCount);

    public Task<StorageSnapshot> ReadAsync(Action<string>? progress = null, Action<string>? log = null, CancellationToken cancellationToken = default) =>
        ReadCoreAsync(null, -1, 0, progress, log, cancellationToken);

    public Task<StorageSnapshot> ReadDiskAsync(int disk, int partition = -1, ulong offset = 0, Action<string>? progress = null, Action<string>? log = null, CancellationToken cancellationToken = default) =>
        ReadCoreAsync(disk, partition, offset, progress, log, cancellationToken);

    private async Task<StorageSnapshot> ReadCoreAsync(int? targetDisk, int targetPartition, ulong targetOffset, Action<string>? progress, Action<string>? log, CancellationToken cancellationToken)
    {
        var restarts = 0;
        async Task WarmupCoreAsync(bool isRestart)
        {
            var phase = isRestart ? "WARMUP RESTART" : "WARMUP";
            var timer = Stopwatch.StartNew();
            log?.Invoke($"{phase} START Windows Storage");
            progress?.Invoke(isRestart ? "正在重新啟動 Windows Storage 服務…" : "正在啟動 Windows Storage 服務…");
            try
            {
                using var warmupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                warmupCts.CancelAfter(WarmupTimeout);
                var task = isRestart ? source.ResetAsync(warmupCts.Token) : source.WarmupAsync(warmupCts.Token);
                await task.WaitAsync(warmupCts.Token);
                log?.Invoke($"{phase} END Windows Storage elapsed_ms={timer.ElapsedMilliseconds} result=ok");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                log?.Invoke($"{phase} END Windows Storage elapsed_ms={timer.ElapsedMilliseconds} result=canceled");
                throw;
            }
            catch (Exception ex)
            {
                var reason = ex is OperationCanceledException ? $"暖機超過 {WarmupTimeout.TotalSeconds:0.###} 秒" : ex.Message;
                log?.Invoke($"{phase} END Windows Storage elapsed_ms={timer.ElapsedMilliseconds} result=failed reason={reason}");
                throw new InvalidOperationException($"Windows Storage 暖機失敗：{reason}");
            }
        }

        await WarmupCoreAsync(isRestart: false);

        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        async Task<(T? Value, string? Error)> Query<T>(string action, int disk = BridgeRequests.Unused, int partition = BridgeRequests.Unused)
        {
            var item = disk < 0 ? "磁碟清單" : partition < 0 ? $"Disk {disk}" : $"Disk {disk} / 分割區 {partition}";
            var label = $"{item} · {action}";
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var timer = Stopwatch.StartNew();
                log?.Invoke($"READ START {label}");
                try
                {
                    progress?.Invoke($"正在讀取 {label}…");
                    using var one = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
                    one.CancelAfter(ItemTimeout);
                    var json = await source.QueryAsync(action, disk, partition, one.Token).WaitAsync(one.Token);
                    var value = StorageJson.Deserialize<T>(json);
                    log?.Invoke($"READ END {label} elapsed_ms={timer.ElapsedMilliseconds} result=ok");
                    return (value, null);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    log?.Invoke($"READ END {label} elapsed_ms={timer.ElapsedMilliseconds} result=canceled");
                    throw;
                }
                catch (Exception ex)
                {
                    var isItemTimeout = ex is OperationCanceledException && !total.IsCancellationRequested;
                    var reason = total.IsCancellationRequested ? "整體讀取逾時" : isItemTimeout ? $"單項超過 {ItemTimeout.TotalSeconds:0.###} 秒" : ex.Message;
                    log?.Invoke($"READ END {label} elapsed_ms={timer.ElapsedMilliseconds} result=failed reason={reason}");
                    if (isItemTimeout && attempt == 0 && restarts < 1 && !total.IsCancellationRequested)
                    {
                        restarts++;
                        try
                        {
                            await WarmupCoreAsync(isRestart: true);
                            continue;
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception restartEx)
                        {
                            return (default, restartEx.Message);
                        }
                    }
                    return (default, reason);
                }
            }
            return (default, $"單項超過 {ItemTimeout.TotalSeconds:0.###} 秒");
        }

        DiskInfo[]? found;
        string? discoveryError;
        if (targetDisk.HasValue)
        {
            total.CancelAfter(TotalTimeout ?? TimeSpan.FromSeconds(60));
            var (one, error) = await Query<DiskInfo>("read-disk", targetDisk.Value);
            found = one is null ? null : [one];
            discoveryError = error;
        }
        else
        {
            if (TotalTimeout.HasValue) total.CancelAfter(TotalTimeout.Value);
            (found, discoveryError) = await Query<DiskInfo[]>("read-disks");
            if (found is not null && !TotalTimeout.HasValue)
            {
                var queryBudget = GetQueryTimeout(found.Length);
                total.CancelAfter(queryBudget);
                log?.Invoke($"READ BUDGET disks={found.Length} warmup_s={WarmupTimeout.TotalSeconds:0.###} item_s={ItemTimeout.TotalSeconds:0.###} query_total_s={queryBudget.TotalSeconds:0.###} overall_s={GetOverallTimeout(found.Length).TotalSeconds:0.###}");
            }
        }
        if (found is null) throw new InvalidOperationException($"無法取得磁碟清單：{discoveryError}");
        var (letters, _) = targetDisk.HasValue && targetPartition >= 0 ? ((char[]?)null, (string?)null) : await Query<char[]>("read-letters");
        var results = new List<(DiskInfo Disk, PartitionInfo[] Parts)>(found.Length);
        foreach (var discovered in found)
        {
            var (disk, diskError) = targetDisk.HasValue ? (discovered, (string?)null) : await Query<DiskInfo>("read-disk", discovered.Number);
            if (disk is null)
            {
                results.Add((discovered with { ProbeError = diskError }, []));
                continue;
            }
            var (basic, partError) = await Query<PartitionInfo[]>("read-partitions", disk.Number);
            if (basic is null)
            {
                results.Add((disk with { ProbeError = partError }, []));
                continue;
            }
            var parts = new List<PartitionInfo>(basic.Length);
            foreach (var rawPart in basic)
            {
                var part = rawPart;
                if (targetDisk.HasValue && targetPartition >= 0 && part.Number != targetPartition && (targetOffset == 0 || part.Offset != targetOffset))
                {
                    parts.Add(part);
                    continue;
                }
                // Recovery volumes have no letter and are protected, but geometry needs their file system.
                if (PartitionRules.IsProtected(part) && !PartitionRules.IsRecovery(part))
                {
                    parts.Add(part);
                    continue;
                }
                if (part.Letter.HasValue)
                {
                    var (safety, safetyError) = await Query<SafetyProbe>("read-safety", disk.Number, part.Number);
                    if (safety is null)
                    {
                        parts.Add(part with { ProbeError = $"安全狀態無法確認：{safetyError}" });
                        continue;
                    }
                    part = part with { IsDirty = safety.IsDirty, IsEncrypted = safety.IsEncrypted, IsPageFile = safety.IsPageFile, DirtyError = safety.DirtyError };
                    if (part.IsDirty || part.IsEncrypted || part.DirtyError is not null)
                    {
                        parts.Add(part);
                        continue;
                    }
                }
                var (volume, volumeError) = await Query<VolumeDetails>("read-volume", disk.Number, part.Number);
                if (volume is null || PartitionRules.IsRecovery(part) && string.IsNullOrWhiteSpace(volume.FileSystem))
                {
                    parts.Add(part with { ProbeError = $"卷資訊無法確認：{volumeError ?? "Windows 未回傳檔案系統"}" });
                    continue;
                }
                part = part with { FileSystem = volume.FileSystem ?? "", Label = volume.Label ?? "", FreeBytes = volume.FreeBytes, OtherWindows = volume.OtherWindows };
                if (!part.Letter.HasValue || !part.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                {
                    parts.Add(part);
                    continue;
                }
                var (limits, limitsError) = await Query<SizeDetails>("read-limits", disk.Number, part.Number);
                parts.Add(limits is null ? part with { ProbeError = $"調整範圍無法確認：{limitsError}" } : part with { SupportedMin = limits.SupportedMin, SupportedMax = limits.SupportedMax });
            }
            results.Add((disk, parts.ToArray()));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new StorageSnapshot(results.Select(x => x.Disk).OrderBy(x => x.Number).ToArray(), results.SelectMany(x => x.Parts).ToArray(), letters ?? [], letters is not null);
    }
}
