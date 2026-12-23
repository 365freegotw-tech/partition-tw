using System.Diagnostics;

namespace PartitionTW.Core;

public sealed record Confirmation(bool BackedUp, bool OtherSystemConfirmed = false);
public sealed record RunResult(bool Succeeded, string Message, StorageSnapshot Current, IReadOnlyList<ScanResult>? Checks = null, bool Incomplete = false);

public sealed class OperationRunner(IStorageProvider provider, char? systemDrive, IVolumeProbe? probe = null, IPendingCreateStore? pendingStore = null, IPendingRecoveryStore? recoveryStore = null)
{
    public static bool CanClose(bool running) => !running;
    internal IFaultPoint? Faults { get; set; }
    public Action<string>? Log { get; init; }

    // §5.6 cases 1 and 3 for an interrupted create.
    public static AbandonDecision CheckAbandon(PendingCreate pending, StorageSnapshot all)
    {
        var request = pending.Request;
        var disk = all.Disks.SingleOrDefault(x => !string.IsNullOrWhiteSpace(x.Identity) &&
            string.Equals(x.Identity, pending.DiskIdentity, StringComparison.OrdinalIgnoreCase));
        if (disk is null)
            return all.Disks.Any(x => x.ProbeError is not null || string.IsNullOrWhiteSpace(x.Identity))
                ? AbandonDecision.Deny("無法確認所有磁碟的識別碼，不能放棄。請重新掃描。")
                : AbandonDecision.Allow(AbandonCase.DiskMissing);
        if (pending.Stage is not ("ShrinkStarted" or "Shrunk") || pending.CreatedPartition is not null)
            return AbandonDecision.Deny("新槽可能已經建立，不能放棄。請按「檢查並繼續」或選擇併回原槽。");
        var offset = pending.SourceOffset + pending.OriginalSize - request.Bytes;
        if (all.Partitions.Any(x => x.DiskNumber == disk.Number && x.Offset < offset + request.Bytes && x.Offset + x.Size > offset &&
            !(x.Number == request.SourcePartition && x.Offset == pending.SourceOffset)))
            return AbandonDecision.Deny("新槽可能已經建立，不能放棄。請按「檢查並繼續」或選擇併回原槽。");
        return AbandonDecision.Allow(AbandonCase.CreateNotStarted);
    }

    public RunResult Abandon(PendingCreate pending, StorageSnapshot all)
    {
        var decision = CheckAbandon(pending, all);
        if (!decision.Allowed) return new(false, decision.Reason, all, Incomplete: true);
        pendingStore?.Clear();
        return new(true, decision.Case == AbandonCase.CreateNotStarted
            ? "已放棄未完成的建立紀錄；壓縮出的未配置空間會保留，之後可再建立新槽或併回原槽。"
            : "已放棄未完成的建立紀錄。", all);
    }
    private StorageSnapshot ReadTarget(StorageSnapshot previous, int disk, int partition, ulong offset, Action<string>? log)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                var target = provider.ReadDisk(disk, partition, offset);
                if (target.Disks.SingleOrDefault(x => x.Number == disk) is not { ProbeError: null })
                    throw new InvalidOperationException(target.Disks.SingleOrDefault()?.ProbeError ?? "目標磁碟無法確認");
                var priorDisk = previous.Disks.SingleOrDefault(x => x.Number == disk);
                if (!string.IsNullOrWhiteSpace(priorDisk?.Identity) &&
                    !string.Equals(priorDisk.Identity, target.Disks.Single(x => x.Number == disk).Identity, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("目標磁碟識別已變更。");
                var relevant = target.Partitions.Where(x => x.DiskNumber == disk && (partition < 0 || x.Number == partition || offset != 0 && x.Offset == offset)).ToArray();
                if (relevant.Any(x => x.ProbeError is not null))
                    throw new InvalidOperationException(relevant.First(x => x.ProbeError is not null).ProbeError);
                var parts = target.Partitions.Select(part =>
                {
                    if (partition < 0 || part.Number == partition || offset != 0 && part.Offset == offset) return part;
                    var prior = previous.Partitions.SingleOrDefault(x => x.DiskNumber == disk && x.Number == part.Number);
                    return prior is not null && prior.Offset == part.Offset && prior.Size == part.Size && prior.Letter == part.Letter &&
                        prior.GptType == part.GptType && prior.MbrType == part.MbrType ? prior : part with { ProbeError = "分割區配置已變更，請重新讀取。" };
                }).ToArray();
                log?.Invoke($"READBACK disk={disk} attempt={attempt} elapsed_ms={watch.ElapsedMilliseconds} result=ok");
                return new StorageSnapshot(
                    [.. previous.Disks.Where(x => x.Number != disk), .. target.Disks],
                    [.. previous.Partitions.Where(x => x.DiskNumber != disk), .. parts],
                    partition < 0 ? target.UsedLetters : previous.UsedLetters,
                    partition < 0 ? target.UsedLettersKnown : previous.UsedLettersKnown);
            }
            catch (Exception ex)
            {
                log?.Invoke($"READBACK disk={disk} attempt={attempt} elapsed_ms={watch.ElapsedMilliseconds} result=failed reason={ex.Message}");
                if (attempt == 3) throw;
                Thread.Sleep(attempt * 500);
            }
        }
        throw new InvalidOperationException("讀回失敗");
    }

    public RunResult Recover(PendingCreate pending, bool restoreOriginal, Action<string>? progress = null)
    {
        var request = pending.Request;
        var current = new StorageSnapshot([], []);
        var scans = new List<ScanResult>();
        void Scan(int partition)
        {
            try { scans.Add(provider.Scan(request.DiskNumber, partition)); }
            catch (Exception ex) { scans.Add(new(request.DiskNumber, partition, null, false, $"唯讀檢查無法完成：{ex.Message}")); }
        }
        try
        {
            if (request.Kind != Operation.Create || request.SourcePartition == 0 || request.Bytes == 0 || request.Bytes >= pending.OriginalSize)
                throw new InvalidOperationException("未完成操作紀錄無效。");
            var offset = checked(pending.SourceOffset + pending.OriginalSize - request.Bytes);
            void VerifySource()
            {
                var observed = current.Partitions.Single(x => x.DiskNumber == request.DiskNumber && x.Number == request.SourcePartition);
                if (observed.Offset != pending.SourceOffset || observed.Size != pending.OriginalSize - request.Bytes)
                    throw new InvalidOperationException("來源分割區位置或大小已變更。");
            }
            current = ReadTarget(current, request.DiskNumber, request.SourcePartition, offset, progress);
            var disk = current.Disks.Single(x => x.Number == request.DiskNumber);
            if (string.IsNullOrWhiteSpace(pending.DiskIdentity) || !string.Equals(disk.Identity, pending.DiskIdentity, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("目標磁碟識別與未完成操作紀錄不符。");
            var source = current.Partitions.SingleOrDefault(x => x.DiskNumber == request.DiskNumber && x.Number == request.SourcePartition)
                ?? throw new InvalidOperationException("找不到原分割區。");
            if (source.Offset != pending.SourceOffset || source.Letter != pending.SourceLetter || source.ProbeError is not null ||
                source.IsDirty || source.IsEncrypted || source.DirtyError is not null || (source.IsPageFile && !PartitionRules.IsWindows(source, systemDrive)) ||
                !source.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) || disk.IsOffline || disk.IsReadOnly || disk.IsDynamic || disk.IsStorageSpaces || disk.IsRaid)
                throw new InvalidOperationException("來源分割區或磁碟狀態已變更，無法安全繼續。");
            if (source.Size == pending.OriginalSize)
            {
                pendingStore?.Clear();
                return new(false, "原槽未壓縮；未完成操作紀錄已清除。", current);
            }
            if (source.Size != pending.OriginalSize - request.Bytes)
                throw new InvalidOperationException("原槽大小與未完成操作紀錄不符。");
            if (!provider.IsOnAcPower()) throw new InvalidOperationException("請接上電源後再繼續。");
            if (source.Letter is char letter && probe is not null && !PartitionRules.IsWindows(source, systemDrive) &&
                probe.Probe(letter).Hibernation == HibernationState.Active)
                throw new InvalidOperationException("來源槽處於休眠狀態，無法繼續。");
            var matching = current.Partitions.Where(x => x.DiskNumber == request.DiskNumber && x.Offset == offset).ToArray();
            if (matching.Length > 1 || matching.Length == 1 && matching[0].Size != request.Bytes)
                throw new InvalidOperationException("預期位置已有不同分割區。");
            var created = matching.SingleOrDefault();
            if (created is not null && pending.CreatedPartition is null && pending.Stage == "Creating" && pending.ExistingOffsets is { } before)
            {
                // G1: power was lost after New-Partition but before "Created" was saved. Adopt the partition only
                // when it is the single new entry at the planned start and size, raw and without a drive letter.
                var now = current.Partitions.Where(x => x.DiskNumber == request.DiskNumber).Select(x => x.Offset).ToHashSet();
                var expected = before.Append(offset).ToHashSet();
                if (now.SetEquals(expected) && !before.Contains(offset) && created.Letter is null && !created.IsBoot && !created.IsSystem &&
                    !created.IsEncrypted && created.FileSystem is "" or "RAW" or "Unknown")
                {
                    progress?.Invoke("確認中斷前已建立的新分割區");
                    Log?.Invoke($"CREATE adopt partition={created.Number} offset={offset} size={request.Bytes}");
                    pending = pending with { Stage = "Created", CreatedPartition = created.Number };
                    pendingStore?.Save(pending);
                }
            }
            if (created is not null && (pending.CreatedPartition != created.Number || pending.Stage is "Shrunk" or "ShrinkStarted"))
                throw new InvalidOperationException("新分割區身分無法確認，停止避免覆寫。");
            if (restoreOriginal)
            {
                if (created is not null || !PartitionRules.FreeSpaces(current, request.DiskNumber).Any(x => x.Offset <= offset && offset - x.Offset <= x.Size && request.Bytes <= x.Size - (offset - x.Offset)))
                    throw new InvalidOperationException("未配置空間已被佔用，不能併回原槽。");
                var check = PartitionRules.Check(current with { UsedLettersKnown = true }, new(Operation.Expand, request.DiskNumber, request.SourcePartition, request.Bytes), systemDrive);
                if (!check.Allowed || source.SupportedMax < pending.OriginalSize) throw new InvalidOperationException(check.Allowed ? "原槽可擴大上限不足。" : check.Reason);
                progress?.Invoke("把空間併回原槽");
                provider.Resize(request.DiskNumber, request.SourcePartition, pending.OriginalSize);
                current = ReadTarget(current, request.DiskNumber, request.SourcePartition, 0, progress);
                var restored = current.Partitions.Single(x => x.DiskNumber == request.DiskNumber && x.Number == request.SourcePartition);
                if (restored.Offset != pending.SourceOffset || restored.Size != pending.OriginalSize) throw new InvalidOperationException("併回後讀回狀態不符。");
                pendingStore?.Clear();
                Scan(request.SourcePartition);
                return new(true, "空間已併回原槽。", current, scans);
            }
            if (created is null)
            {
                if (!request.Letter.HasValue || !provider.IsLetterAvailable(request.Letter.Value)) throw new InvalidOperationException("預定的新槽代號已被使用。");
                var check = PartitionRules.Check(current with { UsedLettersKnown = true }, request with { SourcePartition = 0, Offset = offset }, systemDrive);
                if (!check.Allowed) throw new InvalidOperationException(check.Reason);
                progress?.Invoke("繼續建立新槽");
                pending = pending with { Stage = "Creating", ExistingOffsets = current.Partitions.Where(x => x.DiskNumber == request.DiskNumber).Select(x => x.Offset).Distinct().ToArray() };
                pendingStore?.Save(pending);
                Faults?.Hit("create.after-creating-save");
                var number = provider.Create(request.DiskNumber, offset, request.Bytes);
                Faults?.Hit("create.after-new-partition");
                pending = pending with { Stage = "Created", CreatedPartition = number };
                pendingStore?.Save(pending);
                Faults?.Hit("create.after-created-save");
                current = ReadTarget(current, request.DiskNumber, request.SourcePartition, offset, progress);
                VerifySource();
                created = current.Partitions.SingleOrDefault(x => x.DiskNumber == request.DiskNumber && x.Number == number && x.Offset == offset && x.Size == request.Bytes)
                    ?? throw new InvalidOperationException("新分割區讀回狀態不符。");
            }
            if (PartitionRules.IsProtected(created with { NoDefaultDriveLetter = false }) || created.IsBoot || created.IsEncrypted || created.ProbeError is not null ||
                created.FileSystem is not ("" or "RAW" or "Unknown" or "NTFS" or "exFAT"))
                throw new InvalidOperationException("新槽狀態無法安全確認。");
            var expectedFs = request.FileSystem == FileSystemKind.Ntfs ? "NTFS" : "exFAT";
            if (!created.FileSystem.Equals(expectedFs, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(created.FileSystem) && !created.FileSystem.Equals("RAW", StringComparison.OrdinalIgnoreCase) &&
                    !created.FileSystem.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("新槽已有不同的檔案系統，停止避免覆寫。");
                pending = pending with { Stage = "Formatting" };
                pendingStore?.Save(pending);
                provider.Format(request.DiskNumber, created.Number, request.FileSystem);
                Faults?.Hit("create.after-format");
                current = ReadTarget(current, request.DiskNumber, created.Number, pending.SourceOffset, progress);
                VerifySource();
                created = current.Partitions.Single(x => x.DiskNumber == request.DiskNumber && x.Number == created.Number);
                if (created.Offset != offset || created.Size != request.Bytes || !created.FileSystem.Equals(expectedFs, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("格式化後讀回狀態不符。");
            }
            if (created.Label != request.Label)
            {
                provider.SetLabel(request.DiskNumber, created.Number, request.Label);
                Faults?.Hit("create.after-label");
                current = ReadTarget(current, request.DiskNumber, created.Number, pending.SourceOffset, progress);
                VerifySource();
                created = current.Partitions.Single(x => x.DiskNumber == request.DiskNumber && x.Number == created.Number);
                if (created.Offset != offset || created.Size != request.Bytes || created.Label != request.Label) throw new InvalidOperationException("標籤讀回不符。");
            }
            if (created.Letter != request.Letter)
            {
                if (created.Letter.HasValue || !request.Letter.HasValue || !provider.IsLetterAvailable(request.Letter.Value))
                    throw new InvalidOperationException("新槽代號已被使用或變更。");
                provider.SetLetter(request.DiskNumber, created.Number, request.Letter.Value);
                Faults?.Hit("create.after-letter");
                current = ReadTarget(current, request.DiskNumber, created.Number, pending.SourceOffset, progress);
                VerifySource();
                created = current.Partitions.Single(x => x.DiskNumber == request.DiskNumber && x.Number == created.Number);
                if (created.Offset != offset || created.Size != request.Bytes || created.Letter != request.Letter) throw new InvalidOperationException("磁碟代號讀回不符。");
            }
            Scan(created.Number);
            pendingStore?.Clear();
            return new(true, "新槽建立完成。", current, scans);
        }
        catch (Exception ex) when (!FaultPoints.IsSimulated(ex))
        {
            return new(false, $"未完成操作仍保留：{ex.Message}", current, scans, true);
        }
    }
    public RunResult Execute(StorageSnapshot preview, OperationRequest request, Confirmation confirmation, Action<string>? progress = null)
    {
        var current = provider.Read();
        if (request.RebuildRecovery)
        {
            if (provider is not IRecoveryProvider recovery || recoveryStore is null)
                return new(false, "復原分割區重建服務無法使用。", current);
            if (LayoutChanges(preview, current).Count > 0)
                return new(false, "磁碟配置已變更。", current);
            var recoverySource = current.Partitions.SingleOrDefault(x => x.DiskNumber == request.DiskNumber && x.Number == request.SourcePartition);
            if (recoverySource?.Letter is char recoveryLetter && probe is not null && !PartitionRules.IsWindows(recoverySource, systemDrive))
            {
                var volume = probe.Probe(recoveryLetter);
                if (volume.Hibernation == HibernationState.Active)
                    return new(false, "這個槽處於休眠或快速啟動狀態，請先進入該系統完整關機或停用快速啟動。", current);
                if (volume.OtherWindows && !confirmation.OtherSystemConfirmed)
                    return new(false, "請先閱讀並確認其他 Windows 系統提示。", current);
            }
            return new RecoveryRebuildRunner(provider, recovery, recoveryStore, systemDrive, probe).Start(current, request, confirmation, progress);
        }
        var scans = new List<ScanResult>();
        static bool Known(StorageSnapshot state, int disk, int partition) =>
            state.Disks.SingleOrDefault(x => x.Number == disk) is { ProbeError: null } &&
            state.Partitions.SingleOrDefault(x => x.DiskNumber == disk && x.Number == partition) is { ProbeError: null };
        PendingCreate? pending = null;
        RunResult Stop(string reason) => new(false, reason + " 請重新整理並確認目前磁碟狀態；若有新槽已建立，請勿重複執行。", current, scans, pending is not null);
        void Scan(int disk, int partition)
        {
            try { scans.Add(provider.Scan(disk, partition)); }
            catch (Exception ex) { scans.Add(new(disk, partition, null, false, $"唯讀檢查無法完成：{ex.Message}")); }
        }
        try
        {
            if (!confirmation.BackedUp) return Stop("請先確認已備份。");
            var layoutChanges = LayoutChanges(preview, current);
            if (layoutChanges.Count > 0)
            {
                foreach (var change in layoutChanges) progress?.Invoke($"LAYOUT CHANGE {change}");
                return Stop("磁碟配置已變更。");
            }
            var source = current.Partitions.SingleOrDefault(x => x.DiskNumber == request.DiskNumber && x.Number == request.SourcePartition);
            if (source?.Letter is char sourceLetter && probe is not null)
            {
                var state = probe.Probe(sourceLetter);
                if (!PartitionRules.IsWindows(source, systemDrive) && state.Hibernation == HibernationState.Active) return Stop("這個槽處於休眠或快速啟動狀態，請先進入該系統完整關機或停用快速啟動。");
                if (!PartitionRules.IsWindows(source, systemDrive) && state.OtherWindows && !confirmation.OtherSystemConfirmed) return Stop("請先閱讀並確認其他 Windows 系統提示。");
            }
            if (!provider.IsOnAcPower()) return Stop("筆電使用電池時不能執行，請接上電源。");
            var check = PartitionRules.Check(current, request, systemDrive);
            if (!check.Allowed) return Stop(check.Reason);
            if (request.Kind is Operation.Delete or Operation.Format)
            {
                if (request.Kind == Operation.Delete)
                    return new DeleteService(provider, systemDrive).Execute(current, request, scans,
                        () => ReadTarget(current, request.DiskNumber, -1, 0, progress), progress);
                progress?.Invoke("格式化資料槽");
                provider.Format(request.DiskNumber, request.SourcePartition, request.FileSystem);
                current = ReadTarget(current, request.DiskNumber, request.SourcePartition, 0, progress);
                var formattedExisting = current.Partitions.Single(x => x.DiskNumber == request.DiskNumber && x.Number == request.SourcePartition);
                if (!Known(current, request.DiskNumber, request.SourcePartition) || formattedExisting.Offset != source!.Offset || formattedExisting.Size != source.Size ||
                    !formattedExisting.FileSystem.Equals(request.FileSystem == FileSystemKind.Ntfs ? "NTFS" : "exFAT", StringComparison.OrdinalIgnoreCase))
                    return Stop("格式化後讀回狀態不符。");
                Scan(request.DiskNumber, request.SourcePartition);
                return new(true, "格式化完成。", current, scans);
            }
            if (request.Kind == Operation.Expand)
            {
                progress?.Invoke("擴大分割區");
                provider.Resize(request.DiskNumber, request.SourcePartition, checked(source!.Size + request.Bytes));
                current = ReadTarget(current, request.DiskNumber, request.SourcePartition, 0, progress);
                var now = current.Partitions.Single(x => x.DiskNumber == request.DiskNumber && x.Number == request.SourcePartition);
                if (!Known(current, request.DiskNumber, request.SourcePartition) || now.Size != source.Size + request.Bytes || now.Offset != source.Offset) return Stop("擴大後讀回大小或位置不符。");
                Scan(request.DiskNumber, request.SourcePartition);
                return new(true, "擴大完成。", current, scans);
            }
            ulong offset = check.TargetOffset;
            if (source is not null)
            {
                var diskIdentity = current.Disks.Single(x => x.Number == request.DiskNumber).Identity;
                if (pendingStore is not null && string.IsNullOrWhiteSpace(diskIdentity)) return Stop("無法取得目標磁碟識別，不能安全記錄未完成操作。");
                pending = new(request, source.Size, source.Offset, source.Letter, "ShrinkStarted", DiskIdentity: diskIdentity);
                pendingStore?.Save(pending);
                Faults?.Hit("create.after-shrinkstarted-save");
                progress?.Invoke("壓縮來源分割區");
                provider.Resize(request.DiskNumber, request.SourcePartition, source.Size - request.Bytes);
                Faults?.Hit("create.after-shrink");
                pending = pending with { Stage = "Shrunk" };
                pendingStore?.Save(pending);
                Faults?.Hit("create.after-shrunk-save");
                current = ReadTarget(current, request.DiskNumber, request.SourcePartition, offset, progress);
                var now = current.Partitions.Single(x => x.DiskNumber == request.DiskNumber && x.Number == request.SourcePartition);
                if (!Known(current, request.DiskNumber, request.SourcePartition) || now.Size != source.Size - request.Bytes || now.Offset != source.Offset) return Stop("壓縮後讀回大小或位置不符。");
                if (now.IsDirty || now.IsEncrypted || now.DirtyError is not null) return Stop("壓縮後來源槽的安全狀態已變更。");
                if (!PartitionRules.FreeSpaces(current, request.DiskNumber).Any(x => x.Offset <= offset && offset - x.Offset <= x.Size && request.Bytes <= x.Size - (offset - x.Offset)))
                    return Stop("壓縮後未找到預期的未配置空間。");
                Scan(request.DiskNumber, request.SourcePartition);
            }
            else if (!PartitionRules.FreeSpaces(current, request.DiskNumber).Any(x => x.Offset <= offset && offset - x.Offset <= x.Size && request.Bytes <= x.Size - (offset - x.Offset)))
                return Stop("未配置空間已變更。");
            progress?.Invoke("建立新分割區");
            var previousNumbers = current.Partitions.Where(x => x.DiskNumber == request.DiskNumber).Select(x => x.Number).ToHashSet();
            if (pending is not null)
            {
                pending = pending with { Stage = "Creating", ExistingOffsets = current.Partitions.Where(x => x.DiskNumber == request.DiskNumber).Select(x => x.Offset).Distinct().ToArray() };
                pendingStore?.Save(pending);
                Faults?.Hit("create.after-creating-save");
            }
            var createdNumber = provider.Create(request.DiskNumber, offset, request.Bytes);
            Faults?.Hit("create.after-new-partition");
            if (pending is not null) { pending = pending with { Stage = "Created", CreatedPartition = createdNumber }; pendingStore?.Save(pending); Faults?.Hit("create.after-created-save"); }
            current = ReadTarget(current, request.DiskNumber, request.SourcePartition, offset, progress);
            var created = current.Partitions.Where(x => x.DiskNumber == request.DiskNumber && x.Number == createdNumber &&
                !previousNumbers.Contains(x.Number) && x.Offset == offset && x.Size == request.Bytes).ToArray();
            if (current.Disks.SingleOrDefault(x => x.Number == request.DiskNumber) is not { ProbeError: null } ||
                source is not null && !Known(current, source.DiskNumber, source.Number)) return Stop("新分割區讀回狀態不符，未進行格式化。");
            if (source is not null && current.Partitions.Single(x => x.DiskNumber == source.DiskNumber && x.Number == source.Number).Offset != source.Offset)
                return Stop("建立新槽後來源起點 Offset 改變。");
            if (source is not null && current.Partitions.Single(x => x.DiskNumber == source.DiskNumber && x.Number == source.Number) is { IsDirty: true } or { IsEncrypted: true })
                return Stop("壓縮後來源槽的安全狀態已變更。");
            if (created.Length != 1 || PartitionRules.IsProtected(created[0] with { NoDefaultDriveLetter = false }) || created[0].IsBoot || created[0].IsEncrypted || created[0].Letter.HasValue ||
                !string.IsNullOrEmpty(created[0].FileSystem) && !created[0].FileSystem.Equals("RAW", StringComparison.OrdinalIgnoreCase) && !created[0].FileSystem.Equals("Unknown", StringComparison.OrdinalIgnoreCase)) return Stop("新分割區讀回狀態不符，未進行格式化。");
            var number = created[0].Number;
            progress?.Invoke("格式化新分割區");
            if (pending is not null) { pending = pending with { Stage = "Formatting" }; pendingStore?.Save(pending); }
            provider.Format(request.DiskNumber, number, request.FileSystem);
            Faults?.Hit("create.after-format");
            current = ReadTarget(current, request.DiskNumber, number, source?.Offset ?? 0, progress);
            var formatted = current.Partitions.Single(x => x.DiskNumber == request.DiskNumber && x.Number == number);
            if (!Known(current, request.DiskNumber, number) || formatted.Offset != offset || formatted.Size != request.Bytes ||
                !formatted.FileSystem.Equals(request.FileSystem == FileSystemKind.Ntfs ? "NTFS" : "exFAT", StringComparison.OrdinalIgnoreCase))
                return Stop("格式化後讀回狀態不符。");
            if (source is not null && (!Known(current, source.DiskNumber, source.Number) || current.Partitions.Single(x => x.DiskNumber == source.DiskNumber && x.Number == source.Number).Offset != source.Offset))
                return Stop("格式化後來源起點 Offset 改變。");
            progress?.Invoke("設定標籤");
            provider.SetLabel(request.DiskNumber, number, request.Label);
            Faults?.Hit("create.after-label");
            current = ReadTarget(current, request.DiskNumber, number, source?.Offset ?? 0, progress);
            if (!Known(current, request.DiskNumber, number) || current.Partitions.Single(x => x.DiskNumber == request.DiskNumber && x.Number == number) is not { Offset: var labelOffset, Label: var label } || labelOffset != offset || label != request.Label ||
                source is not null && (!Known(current, source.DiskNumber, source.Number) || current.Partitions.Single(x => x.DiskNumber == source.DiskNumber && x.Number == source.Number).Offset != source.Offset))
                return Stop("標籤讀回不符。");
            progress?.Invoke("指派磁碟代號");
            provider.SetLetter(request.DiskNumber, number, request.Letter!.Value);
            Faults?.Hit("create.after-letter");
            current = ReadTarget(current, request.DiskNumber, number, source?.Offset ?? 0, progress);
            if (!Known(current, request.DiskNumber, number) || current.Partitions.Single(x => x.DiskNumber == request.DiskNumber && x.Number == number) is not { Offset: var letterOffset, Letter: var letter } || letterOffset != offset || letter != request.Letter ||
                source is not null && (!Known(current, source.DiskNumber, source.Number) || current.Partitions.Single(x => x.DiskNumber == source.DiskNumber && x.Number == source.Number).Offset != source.Offset))
                return Stop("磁碟代號讀回不符。");
            Scan(request.DiskNumber, number);
            if (pending is not null) pendingStore?.Clear();
            return new(true, "新槽建立完成。", current, scans);
        }
        catch (Exception ex) when (!FaultPoints.IsSimulated(ex))
        {
            return new(false, $"執行停止：{ex.Message} 請檢查目前磁碟狀態，勿重複執行已完成的步驟。", current, scans, pending is not null);
        }
    }
    private static List<string> LayoutChanges(StorageSnapshot before, StorageSnapshot after)
    {
        var changes = new List<string>();
        foreach (var disk in before.Disks.Select(x => x.Number).Union(after.Disks.Select(x => x.Number)).Order())
            if (before.Disks.All(x => x.Number != disk) || after.Disks.All(x => x.Number != disk))
                changes.Add($"Disk {disk}: {(before.Disks.Any(x => x.Number == disk) ? "removed" : "added")}");
        var oldParts = before.Partitions.ToDictionary(x => (x.DiskNumber, x.Number));
        var newParts = after.Partitions.ToDictionary(x => (x.DiskNumber, x.Number));
        foreach (var key in oldParts.Keys.Union(newParts.Keys).OrderBy(x => x.DiskNumber).ThenBy(x => x.Number))
        {
            if (!oldParts.TryGetValue(key, out var oldPart) || !newParts.TryGetValue(key, out var newPart))
            {
                changes.Add($"Disk {key.DiskNumber} Partition {key.Number}: {(oldPart is null ? "added" : "removed")}");
                continue;
            }
            var name = $"Disk {key.DiskNumber} Partition {key.Number}";
            if (oldPart.Offset != newPart.Offset) changes.Add($"{name} Offset: {oldPart.Offset} -> {newPart.Offset}");
            if (oldPart.Size != newPart.Size) changes.Add($"{name} Size: {oldPart.Size} -> {newPart.Size}");
            if (!string.Equals(oldPart.GptType, newPart.GptType, StringComparison.OrdinalIgnoreCase)) changes.Add($"{name} GptType: {oldPart.GptType} -> {newPart.GptType}");
            if (oldPart.Letter != newPart.Letter) changes.Add($"{name} Letter: {oldPart.Letter} -> {newPart.Letter}");
        }
        return changes;
    }
}
