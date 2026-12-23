using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PartitionTW.Core;

// A pending record or move journal that failed its integrity or schema checks. Nothing in it is used.
public sealed class StateIntegrityException(string problem)
    : IOException($"續做紀錄未通過安全檢查（{problem}），已停止執行。請勿自行修改磁碟，可匯出紀錄後聯絡支援。")
{
    public string Problem { get; } = problem;
}

// { "schema": "partitiontw.pending-merge", "v": 2, "payload": {...}, "sha256": "<hex of the payload's exact UTF-8 bytes>" }
// The hash detects torn or corrupted writes; it is not a secret-keyed MAC (administrators are out of scope).
public static class StateEnvelope
{
    public const int Version = 2;
    private static readonly Regex Hex64 = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Members = new(StringComparer.Ordinal) { "schema", "v", "payload", "sha256" };

    // Strict reader for state records: unknown members, nulls for non-nullable members, missing
    // constructor parameters and numbers in strings are all rejected.
    public static readonly JsonSerializerOptions Strict = CreateStrict();
    private static JsonSerializerOptions CreateStrict()
    {
        var options = new JsonSerializerOptions(StorageJson.Options)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            NumberHandling = JsonNumberHandling.Strict,
            MaxDepth = 16
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    public static string Hash(ReadOnlySpan<byte> payload) => Convert.ToHexStringLower(SHA256.HashData(payload));

    public static byte[] Seal<T>(string schema, T value)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, Strict);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", schema);
            writer.WriteNumber("v", Version);
            writer.WritePropertyName("payload");
            writer.WriteRawValue(payload, skipInputValidation: false);
            writer.WriteString("sha256", Hash(payload));
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    public static T Open<T>(ReadOnlySpan<byte> data, string schema, Func<T, string?> validate, out bool legacy) where T : class
    {
        if (data.StartsWith("\uFEFF"u8)) data = data[3..];
        if (data.Length == 0 || data.Length > 4 * 1024 * 1024) throw new StateIntegrityException("檔案大小不符");
        JsonDocument document;
        try { document = JsonDocument.Parse(data.ToArray(), new JsonDocumentOptions { MaxDepth = 16 }); }
        catch (JsonException) { throw new StateIntegrityException("格式無法解析"); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new StateIntegrityException("格式無法解析");
            T? value;
            legacy = !root.TryGetProperty("schema", out _);
            if (legacy)
            {
                // 0.3.2 wrote the record itself (v1, no envelope) in the same protected folder.
                value = Deserialize<T>(root);
            }
            else
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var member in root.EnumerateObject())
                    if (!Members.Contains(member.Name) || !names.Add(member.Name)) throw new StateIntegrityException("封套欄位不符");
                if (names.Count != Members.Count) throw new StateIntegrityException("封套欄位不符");
                if (root.GetProperty("schema").ValueKind != JsonValueKind.String || root.GetProperty("schema").GetString() != schema)
                    throw new StateIntegrityException("紀錄種類不符");
                if (root.GetProperty("v").ValueKind != JsonValueKind.Number || !root.GetProperty("v").TryGetInt32(out var version) || version != Version)
                    throw new StateIntegrityException("紀錄版本不支援");
                var hash = root.GetProperty("sha256");
                if (hash.ValueKind != JsonValueKind.String || !Hex64.IsMatch(hash.GetString()!))
                    throw new StateIntegrityException("內容雜湊格式不符");
                var payload = root.GetProperty("payload");
                if (payload.ValueKind != JsonValueKind.Object) throw new StateIntegrityException("格式無法解析");
                var raw = JsonMarshal.GetRawUtf8Value(payload);
                if (!CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(Hash(raw)), System.Text.Encoding.ASCII.GetBytes(hash.GetString()!)))
                    throw new StateIntegrityException("內容雜湊不符");
                value = Deserialize<T>(payload);
            }
            if (validate(value) is { } problem) throw new StateIntegrityException(problem);
            return value;
        }
    }

    private static T Deserialize<T>(JsonElement element) where T : class
    {
        try { return element.Deserialize<T>(Strict) ?? throw new StateIntegrityException("格式無法解析"); }
        catch (JsonException) { throw new StateIntegrityException("欄位或型別不符"); }
        catch (NotSupportedException) { throw new StateIntegrityException("欄位或型別不符"); }
        catch (ArgumentException) { throw new StateIntegrityException("欄位或型別不符"); }
    }
}

// Field and range rules for every record that can authorize a disk write when resumed.
public static class StateValidation
{
    public const int MaxNumber = BridgeCommand.MaxNumber;
    public static readonly IReadOnlyList<string> CreateStages = ["ShrinkStarted", "Shrunk", "Creating", "Created", "Formatting"];
    public static readonly IReadOnlyList<string> RecoveryStages =
    [
        "Planned", "Disabling", "Staging", "Disabled", "Deleting", "Deleted", "Expanding", "Expanded",
        "Creating", "Created", "Preparing", "Prepared", "Registering", "Registered", "Enabling", "EnableOnly"
    ];
    public static readonly IReadOnlySet<string> FailureCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        MergeFailure.PausedOnBattery, MergeFailure.VerifyFailed, MergeFailure.DiskChanged, MergeFailure.WinReImageMismatch,
        MergeFailure.ScanIssues, MergeFailure.Stopped
    };
    private static readonly Regex Hex64 = new("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant);
    private const ulong Limit = 1UL << 62;

    private static bool Aligned(ulong value) => value % PartitionRules.MiB == 0 && value < Limit;
    private static bool Disk(int value) => value is >= 0 and <= MaxNumber;
    private static bool Part(int value) => value is >= 1 and <= MaxNumber;
    private static bool Text(string? value, int max) => value is not null && value.Length <= max && !value.Any(char.IsControl);
    private static bool Identity(string? value) => !string.IsNullOrWhiteSpace(value) && Text(value, 512);
    private static bool Letter(char? value) => value is null or (>= 'A' and <= 'Z');
    private static bool Hash(string? value, bool required) => value is null ? !required : Hex64.IsMatch(value);
    private static bool Failure(string? value) => value is null || value.Length <= 4096;

    public static string? Check(OperationRequest r)
    {
        if (!Enum.IsDefined(r.Kind) || !Enum.IsDefined(r.FileSystem)) return "操作種類不符";
        if (!Disk(r.DiskNumber) || r.SourcePartition is < 0 or > MaxNumber) return "磁碟或分割區編號超出範圍";
        if (r.Bytes >= Limit || r.Offset >= Limit) return "大小或位置超出範圍";
        if (!BridgeCommand.IsLabel(r.Label) || !Letter(r.Letter)) return "標籤或代號不符";
        return null;
    }

    public static string? Check(PendingCreate p)
    {
        if (Check(p.Request) is { } request) return request;
        if (p.Request.Kind != Operation.Create || !Part(p.Request.SourcePartition) || p.Request.Bytes == 0 || !Aligned(p.Request.Bytes))
            return "建立新槽紀錄的大小或來源不符";
        if (p.OriginalSize <= p.Request.Bytes || p.OriginalSize >= Limit || p.SourceOffset >= Limit) return "原槽大小或位置不符";
        if (!CreateStages.Contains(p.Stage)) return "紀錄階段不符";
        if (p.CreatedPartition is { } created && !Part(created)) return "新分割區編號超出範圍";
        if (!Identity(p.DiskIdentity) || !Letter(p.SourceLetter)) return "磁碟識別或代號不符";
        if (p.ExistingOffsets is { } offsets && (offsets.Count > 256 || offsets.Any(x => x >= Limit) || offsets.Distinct().Count() != offsets.Count))
            return "建立前分割區清單不符";
        return null;
    }

    public static string? Check(PendingRecovery p)
    {
        var plan = p.Plan;
        if (Check(plan.Request) is { } request) return request;
        if (plan.Request.Kind != Operation.Expand || !plan.Request.RebuildRecovery || !Part(plan.Request.SourcePartition) || plan.Request.Bytes == 0 || !Aligned(plan.Request.Bytes))
            return "重建復原分割區紀錄的操作不符";
        if (!Part(plan.RecoveryPartition) || !Disk(plan.WindowsDisk) || !Part(plan.WindowsPartition)) return "磁碟或分割區編號超出範圍";
        if (!Aligned(plan.RecoveryOffset) || !Aligned(plan.RecoverySize) || !Aligned(plan.NewRecoveryOffset) || !Aligned(plan.NewRecoverySize) ||
            plan.SourceOffset >= Limit || plan.SourceSize >= Limit || plan.ImageBytes >= Limit)
            return "大小或位置超出範圍";
        if (!Identity(plan.DiskIdentity) || !Hash(plan.ImageSha256, false)) return "磁碟識別或映像雜湊不符";
        if (!RecoveryStages.Contains(p.Stage) || p.CreatedPartition is { } created && !Part(created) || !Failure(p.Failure)) return "紀錄階段不符";
        if (p.FailureCode is not null && !FailureCodes.Contains(p.FailureCode)) return "暫停原因代碼不符";
        return null;
    }

    public static string? Check(PendingMerge p)
    {
        var plan = p.Plan;
        if (p.DiskId == Guid.Empty || !Disk(plan.Disk) || !Identity(plan.DiskIdentity) || !Part(plan.TargetPartition)) return "磁碟識別不符";
        if (plan.Steps.Count is < 1 or > 64 || p.StepIndex < 0 || p.StepIndex > plan.Steps.Count) return "合併步驟不符";
        if (plan.Selected.Count is < 1 or > 64 || plan.Selected.Any(x => x.DiskNumber != plan.Disk || !Aligned(x.Offset) || !Aligned(x.Size))) return "所選空間不符";
        if (plan.TargetOffset >= Limit || plan.TargetSize >= Limit || plan.AddedBytes >= Limit) return "大小或位置超出範圍";
        foreach (var step in plan.Steps)
            if (!Enum.IsDefined(step.Kind) || !Part(step.Partition) || step.SourceOffset >= Limit || step.DestinationOffset >= Limit || step.Size == 0 || step.Size >= Limit ||
                step.Kind == MergeStepKind.Move && (!Aligned(step.SourceOffset) || !Aligned(step.DestinationOffset) || !Aligned(step.Size) || step.DestinationOffset <= step.SourceOffset))
                return "合併步驟不符";
        if (p.Moves.Count > 64 || p.Moves.Any(x => x.Id == Guid.Empty || !Part(x.Number) || x.Offset >= Limit || x.Size >= Limit || !Text(x.Name, 36) || !Letter(x.Letter)))
            return "搬移分割區清單不符";
        if (p.RecoveryImageBytes >= Limit || !Hash(p.RecoveryImageSha256, false) || !Failure(p.Failure)) return "映像大小或雜湊不符";
        if (p.FailureCode is not null && !FailureCodes.Contains(p.FailureCode)) return "暫停原因代碼不符";
        return null;
    }

    public static string? Check(MoveJournal j)
    {
        if (!Identity(j.DiskIdentity) || !Aligned(j.Source) || !Aligned(j.Destination) || !Aligned(j.Size) || j.Size == 0 || j.Destination <= j.Source)
            return "搬移範圍不符";
        if (j.ChunkBytes < (int)PartitionRules.MiB || j.ChunkBytes > 64 * (int)PartitionRules.MiB || j.ChunkBytes % (int)PartitionRules.MiB != 0)
            return "區塊大小不符";
        var count = j.Size / (ulong)j.ChunkBytes + (j.Size % (ulong)j.ChunkBytes == 0 ? 0UL : 1UL);
        if ((ulong)j.Completed.Count > count) return "搬移進度超出範圍";
        foreach (var chunk in j.Completed.Append(j.Staged).OfType<CopiedChunk>())
            if (!Hash(chunk.Sha256, true) || chunk.Length <= 0 || chunk.Length > j.ChunkBytes || chunk.Source >= Limit || chunk.Destination >= Limit)
                return "區塊紀錄不符";
        return null;
    }
}
