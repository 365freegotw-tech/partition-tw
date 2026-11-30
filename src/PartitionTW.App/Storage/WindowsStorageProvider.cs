using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using PartitionTW.Core;

namespace PartitionTW.App.Storage;

public sealed class WindowsStorageProvider : IStorageProvider, IRecoveryProvider, IVolumeProbe, IReadProbeSource, IDisposable
{
    private sealed class WorkerSession(Process process, StringBuilder errors)
    {
        public Process Process { get; } = process;
        public StringBuilder Errors { get; } = errors;
        public bool IsReady { get; set; }
        public string CurrentContext { get; set; } = "WARMUP";
    }

    private readonly SemaphoreSlim _workerLock = new(1, 1);
    private WorkerSession? _worker;
    private int _requestId;

    public Action<string>? ReadLog { get; set; }

    private static TimeSpan Timeout(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out var seconds) && seconds is > 0 and <= 3600
        ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(fallback);

    private ReadCoordinator Coordinator() => new(this,
        Timeout("PARTITIONTW_READ_ITEM_SECONDS", 45),
        int.TryParse(Environment.GetEnvironmentVariable("PARTITIONTW_READ_TOTAL_SECONDS"), out var seconds) && seconds is > 0 and <= 3600 ? TimeSpan.FromSeconds(seconds) : null,
        Timeout("PARTITIONTW_WARMUP_SECONDS", 90));

    private ReadCoordinator PostWriteCoordinator() => new(this,
        Timeout("PARTITIONTW_POSTWRITE_SECONDS", 60),
        Timeout("PARTITIONTW_POSTWRITE_SECONDS", 60),
        Timeout("PARTITIONTW_WARMUP_SECONDS", 90));

    private static ProcessStartInfo CreateWorkerStartInfo()
    {
        var windows = Environment.GetEnvironmentVariable("SystemRoot") ?? Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var psi = new ProcessStartInfo(Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(AppContext.BaseDirectory, "Storage", "StorageBridge.ps1"), "-Action", "worker" })
            psi.ArgumentList.Add(arg);
        return psi;
    }

    private void KillWorkerLocked()
    {
        var current = _worker;
        _worker = null;
        if (current is null) return;
        try
        {
            if (!current.Process.HasExited)
                current.Process.Kill(entireProcessTree: true);
        }
        catch { }
        finally
        {
            try { current.Process.Dispose(); } catch { }
        }
    }

    private async Task EnsureWorkerLockedAsync(CancellationToken cancellationToken)
    {
        if (_worker is { IsReady: true, Process.HasExited: false }) return;
        KillWorkerLocked();
        var psi = CreateWorkerStartInfo();
        var process = Process.Start(psi) ?? throw new InvalidOperationException("無法啟動 Windows Storage 常駐服務。");
        var errors = new StringBuilder();
        var session = new WorkerSession(process, errors);
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is null) return;
            lock (errors) errors.AppendLine(args.Data);
            if (args.Data.StartsWith("CMDLET ", StringComparison.Ordinal))
                ReadLog?.Invoke($"{session.CurrentContext} {args.Data}");
        };
        process.BeginErrorReadLine();
        try
        {
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync(cancellationToken);
                if (line is null)
                {
                    process.WaitForExit(500);
                    string errorText;
                    lock (errors) errorText = errors.ToString().Trim();
                    var lastLine = errorText.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => x.Trim())
                        .LastOrDefault(x => !x.StartsWith("CMDLET ", StringComparison.Ordinal));
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(lastLine) ? "無法啟動 Windows Storage 常駐服務。" : lastLine);
                }
                if (line.Trim().TrimStart('\uFEFF').Trim() == "@@READY@@")
                {
                    session.IsReady = true;
                    _worker = session;
                    return;
                }
            }
        }
        catch
        {
            _worker = session;
            KillWorkerLocked();
            throw;
        }
    }

    public async Task WarmupAsync(CancellationToken cancellationToken)
    {
        await _workerLock.WaitAsync(cancellationToken);
        try
        {
            await EnsureWorkerLockedAsync(cancellationToken);
        }
        finally
        {
            _workerLock.Release();
        }
    }

    public async Task ResetAsync(CancellationToken cancellationToken)
    {
        await _workerLock.WaitAsync(cancellationToken);
        try
        {
            ReadLog?.Invoke("WORKER RESET killing and restarting persistent PowerShell process");
            KillWorkerLocked();
            await EnsureWorkerLockedAsync(cancellationToken);
        }
        finally
        {
            _workerLock.Release();
        }
    }

    private async Task<string> SendCommandAsync(string action, int disk, int partition, string value, string extra, CancellationToken cancellationToken, bool isWrite = false)
    {
        await _workerLock.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                await EnsureWorkerLockedAsync(cancellationToken);
                var worker = _worker!;
                var id = Interlocked.Increment(ref _requestId).ToString(System.Globalization.CultureInfo.InvariantCulture);
                worker.CurrentContext = isWrite ? $"RUN {action} disk={disk} partition={partition}" : $"READ {action} disk={disk} partition={partition}";
                try
                {
                    var sanitizedValue = (value ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                    var sanitizedExtra = (extra ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                    await worker.Process.StandardInput.WriteLineAsync($"{id}\t{action}\t{disk}\t{partition}\t{sanitizedValue}\t{sanitizedExtra}".AsMemory(), cancellationToken);
                    await worker.Process.StandardInput.FlushAsync(cancellationToken);
                    var beginMarker = $"@@BEGIN:{id}@@";
                    var okMarker = $"@@END:{id}:OK@@";
                    var errMarker = $"@@END:{id}:ERR@@";
                    var capturing = false;
                    var output = new StringBuilder();
                    while (true)
                    {
                        var line = await worker.Process.StandardOutput.ReadLineAsync(cancellationToken);
                        if (line is null)
                            throw new EndOfStreamException("Windows Storage 常駐程序已中斷。");
                        var trimmed = line.Trim().TrimStart('\uFEFF').Trim();
                        if (!capturing)
                        {
                            if (trimmed == beginMarker) capturing = true;
                            continue;
                        }
                        if (trimmed == okMarker)
                            return output.ToString().Trim().TrimStart('\uFEFF').Trim();
                        if (trimmed == errMarker)
                            throw new InvalidOperationException(output.ToString().Trim());
                        if (output.Length > 0) output.AppendLine();
                        output.Append(line);
                    }
                }
                catch (OperationCanceledException)
                {
                    ReadLog?.Invoke($"WORKER KILL action={action} disk={disk} partition={partition} reason=timeout");
                    KillWorkerLocked();
                    throw;
                }
                catch (EndOfStreamException) when (attempt == 0 && !isWrite)
                {
                    ReadLog?.Invoke($"WORKER RESTART action={action} disk={disk} partition={partition} reason=eof");
                    KillWorkerLocked();
                }
                catch (IOException) when (attempt == 0 && !isWrite)
                {
                    ReadLog?.Invoke($"WORKER RESTART action={action} disk={disk} partition={partition} reason=io");
                    KillWorkerLocked();
                }
            }
            throw new InvalidOperationException("Windows Storage 常駐程序重啟後仍無法回應。");
        }
        finally
        {
            _workerLock.Release();
        }
    }

    private string Run(string action, int disk = 0, int partition = 0, string value = "", string extra = "") =>
        SendCommandAsync(action, disk, partition, value, extra, CancellationToken.None, isWrite: true).GetAwaiter().GetResult();

    public StorageSnapshot Read() => ReadAsync().GetAwaiter().GetResult();
    public StorageSnapshot ReadDisk(int disk, int partition = -1, ulong offset = 0) => PostWriteCoordinator()
        .ReadDiskAsync(disk, partition, offset, log: ReadLog).GetAwaiter().GetResult();
    public Task<StorageSnapshot> ReadDiskAsync(int disk, Action<string>? progress = null, CancellationToken cancellationToken = default) =>
        PostWriteCoordinator()
            .ReadDiskAsync(disk, progress: progress, log: ReadLog, cancellationToken: cancellationToken);
    public Task<StorageSnapshot> ReadAsync(Action<string>? progress = null, CancellationToken cancellationToken = default) =>
        Coordinator().ReadAsync(progress, ReadLog, cancellationToken);
    public Task<string> QueryAsync(string action, int disk, int partition, CancellationToken cancellationToken) =>
        SendCommandAsync(action, disk, partition, "", "", cancellationToken, isWrite: false);
    public void Resize(int disk, int partition, ulong size) => Run("resize", disk, partition, size.ToString());
    public int Create(int disk, ulong offset, ulong size) => int.Parse(Run("create", disk, 0, offset.ToString(), size.ToString()), System.Globalization.CultureInfo.InvariantCulture);
    public void Format(int disk, int partition, FileSystemKind fileSystem) => Run("format", disk, partition, fileSystem == FileSystemKind.Ntfs ? "NTFS" : "exFAT");
    public void SetLabel(int disk, int partition, string label) => Run("label", disk, partition, label);
    public void SetLetter(int disk, int partition, char letter) => Run("letter", disk, partition, char.ToUpperInvariant(letter).ToString());
    public bool IsLetterAvailable(char letter) => bool.Parse(Run("letter-free", value: char.ToUpperInvariant(letter).ToString()));
    public void Delete(int disk, int partition) => Run("delete", disk, partition);
    public string WinReInfo() => Run("recovery-info");
    public ulong WinReImageSize(string location) => ulong.Parse(Run("winre-size", value: location), System.Globalization.CultureInfo.InvariantCulture);
    public bool StandardRecoveryOnly(int disk, int partition) => bool.Parse(Run("recovery-standard", disk, partition));
    public void DisableWinRe() => Run("recovery-disable");
    public void StageWinReImage(int disk, int partition) => Run("recovery-stage", disk, partition);
    public void EnableWinRe() => Run("recovery-enable");
    public void DeleteRecovery(int disk, int partition, ulong offset, ulong size, string diskIdentity) =>
        Run("recovery-delete", disk, partition, $"{offset}:{size}", diskIdentity);
    public int CreateRecovery(int disk, ulong offset, ulong size) => int.Parse(Run("recovery-create", disk, value: offset.ToString(), extra: size.ToString()), System.Globalization.CultureInfo.InvariantCulture);
    public void PrepareRecovery(int disk, int partition) => Run("recovery-prepare", disk, partition);
    public void RegisterRecovery(int disk, int partition) => Run("recovery-register", disk, partition);
    public ScanResult Scan(int disk, int partition) => StorageJson.Deserialize<ScanResult>(Run("scan", disk, partition));
    public string Repair(char letter, bool systemDrive) => Run(systemDrive ? "schedule" : "repair", value: char.ToUpperInvariant(letter).ToString());
    public bool IsOnAcPower() => GetSystemPowerStatus(out var status) && status.ACLineStatus == 1;

    public VolumeProbe Probe(char letter)
    {
        var root = $"{char.ToUpperInvariant(letter)}:\\";
        var other = File.Exists(Path.Combine(root, "Windows", "System32", "config", "SYSTEM"));
        var hibernation = HibernationState.None;
        var hiber = Path.Combine(root, "hiberfil.sys");
        try
        {
            using var stream = new FileStream(hiber, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[4];
            hibernation = stream.Read(header) == 4 ? HibernationStateDetector.FromHeader(header) : HibernationState.Unknown;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception) { hibernation = HibernationState.Unknown; }
        IReadOnlyList<string> folders;
        try { folders = Directory.EnumerateDirectories(root).Take(10).Select(Path.GetFileName).Where(x => x is not null).Select(x => x!).ToArray(); }
        catch { folders = ["（無法讀取）"]; }
        return new(other, hibernation, folders);
    }

    public void Dispose()
    {
        KillWorkerLocked();
        _workerLock.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct PowerStatus
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public uint BatteryLifeTime, BatteryFullLifeTime;
    }
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus status);
}
