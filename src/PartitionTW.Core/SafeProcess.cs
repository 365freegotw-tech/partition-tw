using System.Collections;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace PartitionTW.Core;

// External programs are resolved only from the Windows system directory returned by
// GetSystemDirectoryW (Environment.SystemDirectory), never from PATH or %SystemRoot%, which a
// standard user can redefine for their own session through HKCU\Environment.
public static class SystemTools
{
    public static string PowerShell(string systemDirectory) => Path.Combine(Checked(systemDirectory), "WindowsPowerShell", "v1.0", "powershell.exe");
    public static string PowerShellModules(string systemDirectory) => Path.Combine(Checked(systemDirectory), "WindowsPowerShell", "v1.0", "Modules");

    private static string Checked(string systemDirectory) =>
        Path.IsPathFullyQualified(systemDirectory) && systemDirectory.EndsWith("System32", StringComparison.OrdinalIgnoreCase) &&
        !systemDirectory.Contains("..", StringComparison.Ordinal)
            ? systemDirectory : throw new ArgumentException("系統資料夾路徑無法確認。");
}

// The elevated PowerShell child receives a rebuilt environment: variables that can load code
// (PSModulePath, PATH, COR_*/COMPlus_* profilers, execution policy overrides) are never inherited.
public static class SafeProcessEnvironment
{
    private static readonly string[] Informational =
    [
        "USERNAME", "USERDOMAIN", "COMPUTERNAME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "PUBLIC",
        "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "PROCESSOR_LEVEL", "PROCESSOR_REVISION", "OS"
    ];
    private static readonly string[] TrustedFolders =
        ["ProgramData", "ALLUSERSPROFILE", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432"];

    public static IReadOnlyDictionary<string, string> Build(string systemDirectory, string temporaryDirectory,
        IReadOnlyDictionary<string, string> trustedFolders, IDictionary inherited)
    {
        _ = SystemTools.PowerShell(systemDirectory); // validates the path
        var system = systemDirectory;
        var windows = Path.GetDirectoryName(system)!;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = windows,
            ["windir"] = windows,
            ["SystemDrive"] = Path.GetPathRoot(windows)!.TrimEnd('\\'),
            ["ComSpec"] = Path.Combine(system, "cmd.exe"),
            ["PATH"] = string.Join(';', system, windows, Path.Combine(system, "Wbem"), Path.Combine(system, "WindowsPowerShell", "v1.0")),
            ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
            ["PSModulePath"] = SystemTools.PowerShellModules(system),
            ["TEMP"] = temporaryDirectory,
            ["TMP"] = temporaryDirectory
        };
        foreach (var name in TrustedFolders)
            if (trustedFolders.TryGetValue(name, out var value) && Path.IsPathFullyQualified(value)) result[name] = value;
        foreach (var name in Informational)
            if (inherited[name] is string value && value.Length is > 0 and < 512 && !value.Any(char.IsControl)) result[name] = value;
        return result;
    }
}

// Which disk/partition numbers an action takes. Unused numbers are always the sentinel -1;
// partition 0 is only readable because Get-Partition reports MBR extended containers as 0.
public enum BridgeTarget { None, Disk, PartitionRead, Partition }

public readonly record struct BridgeRequest(string Action, int Disk, int Partition, string Value, string Extra)
{
    // One tab-separated line for the worker. Numbers are formatted with the invariant culture:
    // ICU cultures such as sv-SE render -1 with U+2212, which the script would reject.
    public string ToWireLine(string id) => string.Join('\t', id, Action,
        Disk.ToString(CultureInfo.InvariantCulture), Partition.ToString(CultureInfo.InvariantCulture), Clean(Value), Clean(Extra));

    private static string Clean(string? text) => (text ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
}

// The exact requests WindowsStorageProvider sends; built here so tests exercise the real arguments.
public static class BridgeRequests
{
    public const int Unused = -1;
    private static string N(ulong value) => value.ToString(CultureInfo.InvariantCulture);
    private static string L(char letter) => char.ToUpperInvariant(letter).ToString();

    public static BridgeRequest Query(string action, int disk, int partition) => new(action, disk, partition, "", "");
    public static BridgeRequest Resize(int disk, int partition, ulong size) => new("resize", disk, partition, N(size), "");
    public static BridgeRequest Create(int disk, ulong offset, ulong size) => new("create", disk, Unused, N(offset), N(size));
    public static BridgeRequest Format(int disk, int partition, FileSystemKind fileSystem) =>
        new("format", disk, partition, fileSystem == FileSystemKind.Ntfs ? "NTFS" : "exFAT", "");
    public static BridgeRequest Label(int disk, int partition, string label) => new("label", disk, partition, label ?? "", "");
    public static BridgeRequest Letter(int disk, int partition, char letter) => new("letter", disk, partition, L(letter), "");
    public static BridgeRequest LetterFree(char letter) => new("letter-free", Unused, Unused, L(letter), "");
    public static BridgeRequest Delete(int disk, int partition) => new("delete", disk, partition, "", "");
    public static BridgeRequest WinReInfo() => new("recovery-info", Unused, Unused, "", "");
    public static BridgeRequest WinReImageSize(string location) => new("winre-size", Unused, Unused, location ?? "", "");
    public static BridgeRequest WinReImageSha256(string location) => new("winre-hash", Unused, Unused, location ?? "", "");
    public static BridgeRequest StandardRecoveryOnly(int disk, int partition) => new("recovery-standard", disk, partition, "", "");
    public static BridgeRequest DisableWinRe() => new("recovery-disable", Unused, Unused, "", "");
    public static BridgeRequest StageWinReImage(int disk, int partition) => new("recovery-stage", disk, partition, "", "");
    public static BridgeRequest EnableWinRe() => new("recovery-enable", Unused, Unused, "", "");
    public static BridgeRequest DeleteRecovery(int disk, int partition, ulong offset, ulong size, string diskIdentity) =>
        new("recovery-delete", disk, partition, $"{N(offset)}:{N(size)}", diskIdentity ?? "");
    public static BridgeRequest CreateRecovery(int disk, ulong offset, ulong size) => new("recovery-create", disk, Unused, N(offset), N(size));
    public static BridgeRequest PrepareRecovery(int disk, int partition) => new("recovery-prepare", disk, partition, "", "");
    public static BridgeRequest RegisterRecovery(int disk, int partition) => new("recovery-register", disk, partition, "", "");
    public static BridgeRequest Scan(int disk, int partition) => new("scan", disk, partition, "", "");
    public static BridgeRequest Repair(char letter, bool systemDrive) => new(systemDrive ? "schedule" : "repair", Unused, Unused, L(letter), "");
}

// Whitelist for every request sent to the persistent PowerShell bridge. The same rules are
// enforced again by Assert-BridgeRequest in PartitionGuards.ps1 before any cmdlet runs.
public static class BridgeCommand
{
    public const int MaxNumber = 1023;
    public const string UnsupportedAction = "不支援的磁碟指令。";
    public const string NumbersRejected = "磁碟或分割區編號不符合此指令的規則。";
    public const string ArgumentsRejected = "磁碟指令參數不符合規則，已拒絕執行。";

    public static readonly IReadOnlyDictionary<string, BridgeTarget> Targets = new Dictionary<string, BridgeTarget>(StringComparer.Ordinal)
    {
        ["read-disks"] = BridgeTarget.None, ["read-letters"] = BridgeTarget.None, ["letter-free"] = BridgeTarget.None,
        ["recovery-info"] = BridgeTarget.None, ["winre-size"] = BridgeTarget.None, ["winre-hash"] = BridgeTarget.None, ["recovery-disable"] = BridgeTarget.None,
        ["recovery-enable"] = BridgeTarget.None, ["schedule"] = BridgeTarget.None, ["repair"] = BridgeTarget.None,
        ["read-disk"] = BridgeTarget.Disk, ["read-partitions"] = BridgeTarget.Disk, ["create"] = BridgeTarget.Disk,
        ["recovery-create"] = BridgeTarget.Disk,
        ["read-safety"] = BridgeTarget.PartitionRead, ["read-volume"] = BridgeTarget.PartitionRead, ["read-limits"] = BridgeTarget.PartitionRead,
        ["resize"] = BridgeTarget.Partition, ["format"] = BridgeTarget.Partition, ["label"] = BridgeTarget.Partition,
        ["letter"] = BridgeTarget.Partition, ["delete"] = BridgeTarget.Partition, ["scan"] = BridgeTarget.Partition,
        ["recovery-standard"] = BridgeTarget.Partition, ["recovery-stage"] = BridgeTarget.Partition, ["recovery-delete"] = BridgeTarget.Partition,
        ["recovery-prepare"] = BridgeTarget.Partition, ["recovery-register"] = BridgeTarget.Partition
    };
    public static readonly IReadOnlySet<string> Actions = new HashSet<string>(Targets.Keys, StringComparer.Ordinal);

    private static readonly Regex Letter = new(@"^[A-Z]\z", RegexOptions.CultureInvariant);
    private static readonly Regex Digits = new(@"^[0-9]{1,20}\z", RegexOptions.CultureInvariant);
    private static readonly Regex WinReLocation = new(@"^\\\\\?\\GLOBALROOT\\device\\harddisk[0-9]{1,4}\\partition[0-9]{1,4}\\Recovery\\WindowsRE\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly char[] LabelForbidden = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    public static bool IsLabel(string value) => value.Length <= 32 && !value.Any(char.IsControl) && value.IndexOfAny(LabelForbidden) < 0;

    // A positive decimal UInt64 without sign, spaces or separators.
    public static bool IsPositiveNumber(string value) => Digits.IsMatch(value) &&
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0;

    private static bool IsGeometry(string value) => value.Split(':') is [var offset, var size] && IsPositiveNumber(offset) && IsPositiveNumber(size);

    private static bool IsIdentity(string value) => value.Length is > 0 and <= 512 && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    public static bool NumbersMatch(BridgeTarget target, int disk, int partition) => target switch
    {
        BridgeTarget.None => disk == BridgeRequests.Unused && partition == BridgeRequests.Unused,
        BridgeTarget.Disk => disk is >= 0 and <= MaxNumber && partition == BridgeRequests.Unused,
        BridgeTarget.PartitionRead => disk is >= 0 and <= MaxNumber && partition is >= 0 and <= MaxNumber,
        BridgeTarget.Partition => disk is >= 0 and <= MaxNumber && partition is >= 1 and <= MaxNumber,
        _ => false
    };

    public static string? Validate(BridgeRequest request) => Validate(request.Action, request.Disk, request.Partition, request.Value, request.Extra);

    public static string? Validate(string action, int disk, int partition, string value, string extra)
    {
        if (action is null || !Targets.TryGetValue(action, out var target)) return UnsupportedAction;
        if (!NumbersMatch(target, disk, partition)) return NumbersRejected;
        value ??= ""; extra ??= "";
        bool ok = action switch
        {
            "letter-free" or "letter" or "schedule" or "repair" => Letter.IsMatch(value) && extra.Length == 0,
            "resize" => IsPositiveNumber(value) && extra.Length == 0,
            "create" or "recovery-create" => IsPositiveNumber(value) && IsPositiveNumber(extra),
            "format" => value is "NTFS" or "exFAT" && extra.Length == 0,
            "label" => IsLabel(value) && extra.Length == 0,
            "winre-size" or "winre-hash" => (value.Length == 0 || (value.All(c => c <= '\x7f') && WinReLocation.IsMatch(value))) && extra.Length == 0,
            "recovery-delete" => IsGeometry(value) && IsIdentity(extra),
            _ => value.Length == 0 && extra.Length == 0
        };
        return ok ? null : ArgumentsRejected;
    }
}

// The PowerShell scripts are compiled into the executable as resources and written to the
// administrator-only state area right before the worker starts, then read back and compared.
public static class BridgeScripts
{
    public static readonly IReadOnlyList<string> Names = ["StorageBridge.ps1", "RecoverySafety.ps1", "PartitionGuards.ps1", "DeleteService.ps1"];

    public static string Materialize(IStateArea area, IReadOnlyDictionary<string, byte[]> scripts)
    {
        if (scripts.Count != Names.Count || Names.Any(x => !scripts.ContainsKey(x))) throw new InvalidDataException("程式內建的磁碟指令檔不完整。");
        foreach (var name in Names)
        {
            var expected = scripts[name];
            area.Write(name, expected);
            var actual = area.Read(name);
            if (actual is null || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(actual), SHA256.HashData(expected)))
                throw new InvalidDataException("磁碟指令檔寫入後內容不符，已停止。");
        }
        return area.PathOf(Names[0]);
    }
}
