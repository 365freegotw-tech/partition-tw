using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PartitionTW.Core;

[JsonConverter(typeof(PartitionStyleJsonConverter))]
public enum PartitionStyle { Other = 0, Mbr = 1, Gpt = 2 }
public enum Operation { Create, Expand, Delete, Format }
public enum FileSystemKind { Ntfs, ExFat }
public enum HibernationState { None, Active, Unknown }

public sealed class PartitionStyleJsonConverter : JsonConverter<PartitionStyle>
{
    public override PartitionStyle Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var text = reader.GetString()?.Trim();
            if (string.IsNullOrEmpty(text)) return PartitionStyle.Other;
            if (text.Equals("Gpt", StringComparison.OrdinalIgnoreCase) || text == "2") return PartitionStyle.Gpt;
            if (text.Equals("Mbr", StringComparison.OrdinalIgnoreCase) || text == "1") return PartitionStyle.Mbr;
            return PartitionStyle.Other;
        }
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var number))
            return number switch { 1 => PartitionStyle.Mbr, 2 => PartitionStyle.Gpt, _ => PartitionStyle.Other };
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
        return PartitionStyle.Other;
    }
    public override void Write(Utf8JsonWriter writer, PartitionStyle value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

public sealed class NullableCharJsonConverter : JsonConverter<char?>
{
    public override char? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType == JsonTokenType.String)
        {
            var s = reader.GetString()?.Trim('\0', ' ', '\t', '\r', '\n', ':');
            return string.IsNullOrEmpty(s) ? null : s[0];
        }
        return null;
    }
    public override void Write(Utf8JsonWriter writer, char? value, JsonSerializerOptions options)
    {
        if (value.HasValue) writer.WriteStringValue(value.Value.ToString());
        else writer.WriteNullValue();
    }
}

public sealed class CharJsonConverter : JsonConverter<char>
{
    public override char Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var s = reader.GetString()?.Trim('\0', ' ', '\t', '\r', '\n', ':');
            if (!string.IsNullOrEmpty(s)) return s[0];
        }
        throw new JsonException("Invalid char value.");
    }
    public override void Write(Utf8JsonWriter writer, char value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

public static class StorageJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions();
    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            NumberHandling = JsonNumberHandling.AllowReadingFromString
        };
        options.Converters.Add(new PartitionStyleJsonConverter());
        options.Converters.Add(new NullableCharJsonConverter());
        options.Converters.Add(new CharJsonConverter());
        options.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: true));
        return options;
    }
    public static T Deserialize<T>(string json)
    {
        var span = json.AsSpan().Trim().TrimStart('\uFEFF').Trim();
        return JsonSerializer.Deserialize<T>(span, Options) ?? throw new JsonException("Deserialized value is null.");
    }
    public static T Deserialize<T>(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.StartsWith("\uFEFF"u8)) utf8Json = utf8Json[3..];
        while (utf8Json.Length > 0 && utf8Json[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') utf8Json = utf8Json[1..];
        if (utf8Json.StartsWith("\uFEFF"u8)) utf8Json = utf8Json[3..];
        return JsonSerializer.Deserialize<T>(utf8Json, Options) ?? throw new JsonException("Deserialized value is null.");
    }
    public static StorageSnapshot ReadSnapshot(string json) => Normalize(Deserialize<StorageSnapshot>(json));
    public static StorageSnapshot ReadSnapshot(ReadOnlySpan<byte> utf8Json) => Normalize(Deserialize<StorageSnapshot>(utf8Json));
    private static StorageSnapshot Normalize(StorageSnapshot s) => new(
        (s.Disks ?? []).Select(d => d with { BusType = d.BusType ?? "" }).ToArray(),
        (s.Partitions ?? []).Select(p => p with { FileSystem = p.FileSystem ?? "", Label = p.Label ?? "", GptType = p.GptType ?? "" }).ToArray(),
        s.UsedLetters, s.UsedLettersKnown);
}

public static class HibernationStateDetector
{
    public static HibernationState FromHeader(ReadOnlySpan<byte> header) => header.Length >= 4 &&
        ((header[0] | 32) == 'h' && (header[1] | 32) == 'i' && (header[2] | 32) == 'b' && (header[3] | 32) == 'r' ||
         (header[0] | 32) == 'w' && (header[1] | 32) == 'a' && (header[2] | 32) == 'k' && (header[3] | 32) == 'e')
        ? HibernationState.Active : HibernationState.None;
}
public sealed record VolumeProbe(bool OtherWindows, HibernationState Hibernation, IReadOnlyList<string> TopFolders);
public sealed record ScanResult(int Disk, int Partition, char? Letter, bool HasErrors, string Message);
public sealed record DiskInfo(int Number, ulong Size, PartitionStyle Style, string BusType, bool IsDynamic, bool IsStorageSpaces, bool IsRaid, bool IsOffline, bool IsReadOnly, string? ProbeError = null, string? Identity = null, string? Model = null, Guid? GptDiskId = null);
public sealed record PartitionInfo(int DiskNumber, int Number, ulong Offset, ulong Size, char? Letter, string FileSystem, string Label,
    ulong FreeBytes, string GptType, int MbrType, bool IsSystem, bool IsBoot, bool IsHidden, bool IsReadOnly,
    bool IsOffline, bool NoDefaultDriveLetter, bool IsActive, bool IsOem, bool IsDirty, bool IsEncrypted,
    ulong SupportedMin, ulong SupportedMax, bool IsPrimary = true, bool IsPageFile = false, string? DirtyError = null, string? ProbeError = null, bool OtherWindows = false,
    Guid? PartitionGuid = null, ulong GptAttributes = 0);
public sealed record StorageSnapshot(IReadOnlyList<DiskInfo> Disks, IReadOnlyList<PartitionInfo> Partitions, IReadOnlyList<char>? UsedLetters = null, bool UsedLettersKnown = true)
{
    public static StorageSnapshot FromJson(string json) => StorageJson.ReadSnapshot(json);
    public static StorageSnapshot FromJson(ReadOnlySpan<byte> utf8Json) => StorageJson.ReadSnapshot(utf8Json);
}
// SourcePartition = 0 means create directly in the free interval beginning at Offset.
public sealed record OperationRequest(Operation Kind, int DiskNumber, int SourcePartition, ulong Bytes,
    ulong Offset = 0, FileSystemKind FileSystem = FileSystemKind.Ntfs, string Label = "", char? Letter = null, bool RebuildRecovery = false);
public sealed record Validation(bool Allowed, string Reason, ulong MaxBytes = 0, ulong TargetOffset = 0);
public sealed record FreeSpace(int DiskNumber, ulong Offset, ulong Size);
public sealed record LayoutSegment(ulong Offset, ulong Size, string Name, bool IsProtected, bool IsFree, bool IsContainer = false, bool IsUnreadable = false);
public sealed record LayoutPlacement(LayoutSegment Segment, double X, double Width, bool InsideContainer);
public sealed record TargetChoice(int DiskNumber, int PartitionNumber, ulong Offset, ulong Size, char? Letter, string Name, bool IsSelectable, bool IsFree);
public interface IStorageProvider
{
    StorageSnapshot Read();
    StorageSnapshot ReadDisk(int disk, int partition = -1, ulong offset = 0);
    bool IsLetterAvailable(char letter);
    void Resize(int disk, int partition, ulong size);
    int Create(int disk, ulong offset, ulong size);
    void Format(int disk, int partition, FileSystemKind fileSystem);
    void SetLabel(int disk, int partition, string label);
    void SetLetter(int disk, int partition, char letter);
    void Delete(int disk, int partition);
    ScanResult Scan(int disk, int partition);
    string Repair(char letter, bool systemDrive);
    bool IsOnAcPower();
}
public interface IVolumeProbe { VolumeProbe Probe(char letter); }
