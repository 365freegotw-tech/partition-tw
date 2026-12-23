using System.Text.Json;
using System.Text.Json.Serialization;

namespace PartitionTW.Core;

// Summary of an unfinished operation. It never contains paths, journals, chunk hashes or disk data.
public sealed record PendingSummary(string Kind, int Step, int Of, string Stage, int Disk, string? FailureCode, DateTimeOffset Updated)
{
    public const string Create = "create", Recovery = "recovery", Merge = "merge", Unknown = "unknown";
    public const string StateInvalid = "STATE_INVALID";

    public static PendingSummary From(PendingCreate p, DateTimeOffset now)
    {
        var index = StateValidation.CreateStages.ToList().IndexOf(p.Stage);
        return new(Create, Math.Max(index, 0) + 1, StateValidation.CreateStages.Count, p.Stage, p.Request.DiskNumber, null, now);
    }

    public static PendingSummary From(PendingRecovery p, DateTimeOffset now)
    {
        var index = StateValidation.RecoveryStages.ToList().IndexOf(p.Stage);
        return new(Recovery, Math.Max(index, 0) + 1, StateValidation.RecoveryStages.Count, p.Stage, p.Plan.Request.DiskNumber,
            p.FailureCode ?? (p.Failure is null ? null : MergeFailure.Stopped), now);
    }

    public static PendingSummary From(PendingMerge p, DateTimeOffset now)
    {
        var count = p.Plan.Steps.Count;
        var stage = p.StepIndex < count ? p.Plan.Steps[p.StepIndex].Kind.ToString() : "Finished";
        return new(Merge, Math.Min(p.StepIndex + 1, count), count, stage, p.Plan.Disk,
            p.FailureCode ?? (p.Failure is null ? null : MergeFailure.Stopped), now);
    }

    // Display name (Traditional Chinese key, translated by the UI layer) for an internal stage code, so
    // dialogs and status text never show codes such as "Move" or "RebuildRecovery" to the user.
    public static string StageName(string kind, string stage) => (kind, stage) switch
    {
        (Merge, "DeleteRecovery") => "刪除舊復原分割區",
        (Merge, "Move") => "搬移分割區",
        (Merge, "RebuildRecovery") => "重建復原分割區",
        (Merge, "Expand") => "擴大分割區",
        (Merge, "Finished") => "最後檢查",
        (Create, "ShrinkStarted") => "壓縮來源分割區",
        (Create, "Shrunk") => "來源分割區已壓縮",
        (Create, "Creating") => "建立新分割區",
        (Create, "Created") => "新分割區已建立",
        (Create, "Formatting") => "格式化新分割區",
        (Recovery, "Planned") => "準備開始",
        (Recovery, "Disabling") => "停用 Windows 復原環境",
        (Recovery, "Staging") => "備存 winre.wim",
        (Recovery, "Disabled") => "Windows 復原環境已停用",
        (Recovery, "Deleting") => "刪除舊復原分割區",
        (Recovery, "Deleted") => "舊復原分割區已刪除",
        (Recovery, "Expanding") => "擴大分割區",
        (Recovery, "Expanded") => "分割區已擴大",
        (Recovery, "Creating") => "建立新復原分割區",
        (Recovery, "Created") => "新復原分割區已建立",
        (Recovery, "Preparing") => "準備新復原分割區",
        (Recovery, "Prepared") => "新復原分割區已準備",
        (Recovery, "Registering") => "註冊 Windows 復原環境",
        (Recovery, "Registered") => "Windows 復原環境已註冊",
        (Recovery, "Enabling") => "啟用 Windows 復原環境",
        (Recovery, "EnableOnly") => "只重新啟用 Windows 復原環境",
        _ => "未知階段"
    };

    // Reads the protected records (worker side). A record that fails its checks is reported as such.
    public static PendingSummary? Read(IStateArea state, DateTimeOffset now)
    {
        try
        {
            if (new PendingMergeStateStore(state).Load() is { } merge) return From(merge, now);
            if (new PendingRecoveryStateStore(state).Load() is { } recovery) return From(recovery, now);
            if (new PendingCreateStateStore(state).Load() is { } create) return From(create, now);
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return new(Unknown, 0, 0, "", -1, StateInvalid, now);
        }
    }
}

// %ProgramData%\PartitionTWStatus\status.json, readable by standard users. It is only a hint for the
// application; every decision is made again by the worker from the protected state folder.
public sealed record StatusDocument(
    [property: JsonPropertyName("v")] int V,
    [property: JsonPropertyName("pending")] string? Pending,
    [property: JsonPropertyName("step")] int Step,
    [property: JsonPropertyName("of")] int Of,
    [property: JsonPropertyName("stage")] string Stage,
    [property: JsonPropertyName("disk")] int Disk,
    [property: JsonPropertyName("failureCode")] string? FailureCode,
    [property: JsonPropertyName("updated")] DateTimeOffset Updated,
    [property: JsonPropertyName("workerVersion")] string WorkerVersion);

public sealed class StatusBeacon(IStateArea statusArea, string workerVersion)
{
    public const string FileName = "status.json";
    public const string SummaryFileName = "operations-summary.log";
    public const int Version = 1;
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 4
    };

    public static StatusDocument Document(PendingSummary? pending, string workerVersion, DateTimeOffset now) => pending is null
        ? new(Version, null, 0, 0, "", -1, null, now, workerVersion)
        : new(Version, pending.Kind, pending.Step, pending.Of, pending.Stage, pending.Disk, pending.FailureCode, pending.Updated, workerVersion);

    public static byte[] Serialize(StatusDocument document) => JsonSerializer.SerializeToUtf8Bytes(document, Options);

    // Application side: anything malformed is ignored (returns null) and simply not shown.
    public static StatusDocument? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length is 0 or > 4096) return null;
        try
        {
            var document = JsonSerializer.Deserialize<StatusDocument>(data, Options);
            if (document is null || document.V != Version || document.Step < 0 || document.Of < 0 || document.Step > document.Of ||
                document.Disk < -1 || document.Disk > BridgeCommand.MaxNumber || document.Stage.Length > 32 || document.WorkerVersion.Length > 32 ||
                document.Pending is not (null or PendingSummary.Create or PendingSummary.Recovery or PendingSummary.Merge or PendingSummary.Unknown) ||
                document.FailureCode is { Length: > 48 })
                return null;
            return document;
        }
        catch (JsonException) { return null; }
    }

    public void Write(PendingSummary? pending, DateTimeOffset now) =>
        statusArea.Write(FileName, Serialize(Document(pending, workerVersion, now)));

    // Best effort after every pending save/clear and on every probe: failures are only logged.
    public bool TryRefresh(IStateArea state, Action<string>? log = null)
    {
        try
        {
            var now = DateTimeOffset.Now;
            Write(PendingSummary.Read(state, now), now);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log?.Invoke($"STATUS beacon update failed: {ex.Message}");
            return false;
        }
    }
}
