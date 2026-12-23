using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PartitionTW.Core;

// Fixed whitelist of what the elevated worker can be asked to do. There is no unconfirmed resume.
public enum WorkerTask { Probe, Execute, Resume, Abandon, RetryWinRe, Repair, ScheduleChkdsk }

public enum WorkerExit
{
    Success = 0, SafeStop = 1, BadArguments = 2, Cancelled = 3, PendingSaved = 4, AlreadyRunning = 5, StateUnsafe = 6, InternalError = 7
}

public static class WorkerTasks
{
    private static readonly Dictionary<string, WorkerTask> Names = new(StringComparer.Ordinal)
    {
        ["probe"] = WorkerTask.Probe, ["execute"] = WorkerTask.Execute, ["resume"] = WorkerTask.Resume,
        ["abandon"] = WorkerTask.Abandon, ["retry-winre"] = WorkerTask.RetryWinRe, ["repair"] = WorkerTask.Repair,
        ["schedule-chkdsk"] = WorkerTask.ScheduleChkdsk
    };
    public static IReadOnlyCollection<string> All => Names.Keys;
    public static bool TryParse(string? text, out WorkerTask task) => Names.TryGetValue(text ?? "", out task);
    public static string Name(WorkerTask task) => Names.Single(x => x.Value == task).Key;
    // Every task except the read-only probe must pass the worker's own confirmation dialog.
    public static bool Writes(WorkerTask task) => task != WorkerTask.Probe;
}

public sealed record DiskAnchor(int Number, Guid? GptDiskId = null, string? Identity = null);
public sealed record PartitionAnchor(int Number, ulong Offset, ulong Size, Guid? PartitionGuid = null);
// Kind: create | expand | format | delete | recovery-rebuild. Offset is the free interval start for create.
public sealed record OperationParams(string Kind, ulong Bytes = 0, ulong Offset = 0, string? FileSystem = null, string? Label = null, string? Letter = null);
public sealed record MergeIntent(int TargetPartition, IReadOnlyList<ulong> SelectedFreeOffsets);

// The request only describes intent. Anchors let the worker check that it is looking at the same disk
// and partition the user saw; they are never used as facts. Mode applies to resume: continue | restore-original.
public sealed record WorkerRequest(int V, string Task, string Lang, string Nonce, DiskAnchor? Disk = null, PartitionAnchor? Target = null,
    OperationParams? Params = null, MergeIntent? Merge = null, string? Mode = null);

public sealed record WorkerResult(int V, string Nonce, int Exit, string MessageCode, string Message,
    StorageSnapshot? Snapshot = null, PendingSummary? Pending = null, IReadOnlyList<ScanResult>? Checks = null);

public sealed record WorkerCommandLine(WorkerTask Task, WorkerRequest Request, string ResultPipe, int Parent);

public static class WorkerProtocol
{
    public const int Version = 1;
    public const int MaxRequestBytes = 8 * 1024;
    public const string PipePrefix = "PartitionTW-";
    public const string MutexName = @"Global\PartitionTW.Elevated";
    public static readonly IReadOnlyList<string> Arguments = ["--v", "--task", "--request", "--result-pipe", "--parent"];
    public static readonly IReadOnlyList<string> OperationKinds = ["create", "expand", "format", "delete", "recovery-rebuild"];
    private static readonly Regex PipeName = new("^PartitionTW-[0-9a-f]{32}$", RegexOptions.CultureInvariant);
    private static readonly Regex Nonce = new("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);
    private static readonly Regex Base64Url = new("^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant);
    private static readonly Regex Digits = new("^[1-9][0-9]{0,9}$", RegexOptions.CultureInvariant);
    private static readonly Regex Letter = new("^[A-Z]$", RegexOptions.CultureInvariant);
    private const ulong Limit = 1UL << 63;

    private static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 8
    };
    public static readonly JsonSerializerOptions ResultOptions = CreateResultOptions();
    private static JsonSerializerOptions CreateResultOptions()
    {
        var options = new JsonSerializerOptions(StorageJson.Options) { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    public static bool IsPipeName(string? value) => value is not null && PipeName.IsMatch(value);

    public static string EncodeRequest(WorkerRequest request) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(request, Strict)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // PartitionTW.Worker.exe --v 1 --task <task> --request <base64url JSON> --result-pipe <name> --parent <pid>
    // Exactly these five named arguments, each once, in any order. Anything else is rejected (exit code 2).
    public static WorkerCommandLine? TryParse(IReadOnlyList<string> args, out string error)
    {
        error = "";
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (args.Count != Arguments.Count * 2) return Fail("參數數量不符", out error);
        for (var i = 0; i < args.Count; i += 2)
        {
            var name = args[i];
            if (!Arguments.Contains(name)) return Fail("不支援的參數", out error);
            if (!values.TryAdd(name, args[i + 1])) return Fail("參數重複", out error);
        }
        if (values["--v"] != "1") return Fail("協議版本不符", out error);
        if (!WorkerTasks.TryParse(values["--task"], out var task)) return Fail("不支援的工作", out error);
        if (!IsPipeName(values["--result-pipe"])) return Fail("回傳管道名稱不符", out error);
        if (!Digits.IsMatch(values["--parent"]) || !int.TryParse(values["--parent"], NumberStyles.None, CultureInfo.InvariantCulture, out var parent) || parent <= 0)
            return Fail("父程序編號不符", out error);
        var encoded = values["--request"];
        if (encoded.Length == 0 || encoded.Length > (MaxRequestBytes + 2) / 3 * 4 || !Base64Url.IsMatch(encoded)) return Fail("請求編碼不符", out error);
        byte[] bytes;
        try
        {
            var padded = encoded.Replace('-', '+').Replace('_', '/');
            padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => throw new FormatException() };
            bytes = Convert.FromBase64String(padded);
        }
        catch (FormatException) { return Fail("請求編碼不符", out error); }
        if (bytes.Length > MaxRequestBytes) return Fail("請求過大", out error);
        var request = ParseRequest(bytes, task, out error);
        return request is null ? null : new(task, request, values["--result-pipe"], parent);
    }

    public static WorkerRequest? ParseRequest(ReadOnlySpan<byte> json, WorkerTask task, out string error)
    {
        WorkerRequest? request;
        try { request = JsonSerializer.Deserialize<WorkerRequest>(json, Strict); }
        catch (JsonException) { return Fail<WorkerRequest>("請求格式不符", out error); }
        if (request is null) return Fail<WorkerRequest>("請求格式不符", out error);
        error = Validate(request, task) ?? "";
        return error.Length == 0 ? request : null;
    }

    public static string? Validate(WorkerRequest r, WorkerTask task)
    {
        if (r.V != Version) return "協議版本不符";
        if (r.Task != WorkerTasks.Name(task)) return "請求工作與命令列不符";
        if (r.Lang is not ("zh-TW" or "en")) return "語言不符";
        if (!Nonce.IsMatch(r.Nonce)) return "請求編號不符";
        if (r.Disk is { } disk && (disk.Number is < 0 or > BridgeCommand.MaxNumber || disk.GptDiskId == Guid.Empty ||
            disk.Identity is { } identity && (identity.Length is 0 or > 512 || identity.Any(char.IsControl))))
            return "磁碟錨點不符";
        if (r.Target is { } target && (target.Number is < 1 or > BridgeCommand.MaxNumber || target.Size == 0 || target.Size >= Limit ||
            target.Offset >= Limit || target.PartitionGuid == Guid.Empty))
            return "分割區錨點不符";
        if (r.Mode is not null && (task != WorkerTask.Resume || r.Mode is not ("continue" or "restore-original"))) return "續做方式不符";
        if (r.Params is { } p)
        {
            if (!OperationKinds.Contains(p.Kind)) return "操作種類不符";
            if (p.Bytes >= Limit || p.Bytes % PartitionRules.MiB != 0 || p.Offset >= Limit || p.Offset % PartitionRules.MiB != 0) return "大小必須以 1 MiB 對齊";
            if (p.FileSystem is not (null or "NTFS" or "exFAT")) return "檔案系統不符";
            if (p.Label is { } label && !BridgeCommand.IsLabel(label)) return "標籤不符";
            if (p.Letter is { } letter && !Letter.IsMatch(letter)) return "磁碟代號不符";
            if (p.Kind is "create" or "expand" or "recovery-rebuild" && p.Bytes == 0) return "大小必須以 1 MiB 對齊";
            if (p.Kind == "create" && (p.Letter is null || p.FileSystem is null)) return "新槽設定不完整";
        }
        if (r.Merge is { } m && (m.TargetPartition is < 1 or > BridgeCommand.MaxNumber || m.SelectedFreeOffsets.Count is < 1 or > 64 ||
            m.SelectedFreeOffsets.Distinct().Count() != m.SelectedFreeOffsets.Count || m.SelectedFreeOffsets.Any(x => x == 0 || x >= Limit || x % PartitionRules.MiB != 0)))
            return "合併選取不符";
        switch (task)
        {
            case WorkerTask.Probe:
                if (r.Params is not null || r.Merge is not null || r.Target is not null) return "掃描不接受操作內容";
                break;
            case WorkerTask.Execute:
                if (r.Disk is null || (r.Params is null) == (r.Merge is null)) return "執行請求不完整";
                if (r.Params is { Kind: not "create" } && r.Target is null) return "執行請求不完整";
                if (r.Params is { Kind: "create" } && r.Target is null && r.Params.Offset == 0) return "執行請求不完整";
                break;
            case WorkerTask.Repair:
            case WorkerTask.ScheduleChkdsk:
                if (r.Disk is null || r.Target is null || r.Params is not null || r.Merge is not null) return "修復請求不完整";
                break;
            default:
                if (r.Params is not null || r.Merge is not null) return "續做類工作不接受新的操作內容";
                break;
        }
        return null;
    }

    public static OperationRequest ToOperation(WorkerRequest r)
    {
        var p = r.Params ?? throw new InvalidOperationException("執行請求不完整");
        var kind = p.Kind switch
        {
            "create" => Operation.Create, "expand" or "recovery-rebuild" => Operation.Expand, "format" => Operation.Format, "delete" => Operation.Delete,
            _ => throw new InvalidOperationException("操作種類不符")
        };
        return new(kind, r.Disk!.Number, r.Target?.Number ?? 0, p.Bytes, p.Offset,
            p.FileSystem == "exFAT" ? FileSystemKind.ExFat : FileSystemKind.Ntfs, p.Label ?? "", p.Letter is { } l ? l[0] : null,
            p.Kind == "recovery-rebuild");
    }

    public static byte[] SerializeResult(WorkerResult result) => JsonSerializer.SerializeToUtf8Bytes(result, ResultOptions);
    public static WorkerResult? ParseResult(ReadOnlySpan<byte> json)
    {
        try { return JsonSerializer.Deserialize<WorkerResult>(json, ResultOptions); }
        catch (JsonException) { return null; }
    }

    public static WorkerExit ExitFor(RunResult result) =>
        result.Succeeded ? WorkerExit.Success : result.Incomplete ? WorkerExit.PendingSaved : WorkerExit.SafeStop;

    private static WorkerCommandLine? Fail(string reason, out string error) { error = reason; return null; }
    private static T? Fail<T>(string reason, out string error) where T : class { error = reason; return null; }
}
