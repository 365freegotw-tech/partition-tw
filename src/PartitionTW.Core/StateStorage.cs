using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PartitionTW.Core;

// Every file that the elevated process persists (resume instructions, move journals, staged raw
// disk blocks, logs and the materialized PowerShell scripts) lives in one administrator-only
// directory. The directory is created atomically with a protected DACL and is re-verified before
// every read and write, so a standard-user process can neither read nor replace its contents.
public interface IStateArea
{
    byte[]? Read(string name);
    void Write(string name, ReadOnlySpan<byte> data);
    void Append(string name, ReadOnlySpan<byte> data);
    void Delete(string name);
    IStateArea Child(string name);
    string PathOf(string name);
}

public sealed record StateObject(bool IsDirectory, bool IsReparsePoint, string Sddl, uint LinkCount = 1);

// Platform layer. Implementations must open the final path component without following reparse
// points and must evaluate the verify callback against the opened handle, not a second lookup.
public interface IStateFileSystem
{
    StateObject? Inspect(string path);
    void CreateDirectory(string path, string sddl);
    byte[]? ReadFile(string path, Func<StateObject, string?> verify);
    void WriteFileAtomic(string path, ReadOnlySpan<byte> data);
    void AppendFile(string path, ReadOnlySpan<byte> data, Func<StateObject, string?> verify);
    // When verify returns a problem the object is left untouched.
    void DeleteFile(string path, Func<StateObject, string?>? verify = null);
    void Rename(string from, string to);
}

public sealed class StateSecurityException(string message) : IOException(message);

public sealed record StateAce(string Type, string Flags, uint Rights, string Sid)
{
    public bool IsAllow => Type is "A" or "OA" or "XA" or "ZA";
    public bool IsDeny => Type is "D" or "OD" or "XD";
    public bool InheritOnly => Flags.Contains("IO", StringComparison.Ordinal);
}

public sealed record StateSecurity(string? Owner, bool DaclPresent, bool DaclProtected, IReadOnlyList<StateAce> Aces);

public static class StateAclPolicy
{
    // Owner Administrators, group SYSTEM, protected DACL: SYSTEM and Administrators full control,
    // inherited by all files and subdirectories. Nothing for Users, Authenticated Users or Everyone.
    public const string ProtectedDirectorySddl = "O:BAG:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
    // Applied by CreateFileW to every new state file: same owner and entries, inheritance disabled.
    public const string ProtectedFileSddl = "O:BAG:SYD:P(A;;FA;;;SY)(A;;FA;;;BA)";
    public const uint FileReadOnlyRights = 0x001200A9; // FILE_GENERIC_READ | FILE_GENERIC_EXECUTE
    public const uint GenericRead = 0x80000000, GenericExecute = 0x20000000;
    // Rights that let a principal replace, rename, re-permission or take over an object or its children.
    public const uint TakeoverRights = 0x00010000 | 0x00040000 | 0x00080000 | 0x00000040 | 0x10000000 | 0x40000000;
    private static readonly HashSet<string> Trusted = new(StringComparer.OrdinalIgnoreCase) { "SY", "BA", "S-1-5-18", "S-1-5-32-544" };
    private static readonly Dictionary<string, uint> RightCodes = new(StringComparer.Ordinal)
    {
        ["GA"] = 0x10000000, ["GR"] = 0x80000000, ["GW"] = 0x40000000, ["GX"] = 0x20000000,
        ["RC"] = 0x00020000, ["SD"] = 0x00010000, ["WD"] = 0x00040000, ["WO"] = 0x00080000,
        ["RP"] = 0x10, ["WP"] = 0x20, ["CC"] = 0x1, ["DC"] = 0x2, ["LC"] = 0x4, ["SW"] = 0x8,
        ["LO"] = 0x80, ["DT"] = 0x40, ["CR"] = 0x100,
        ["FA"] = 0x001F01FF, ["FR"] = 0x00120089, ["FW"] = 0x00120116, ["FX"] = 0x001200A0,
        ["KA"] = 0x000F003F, ["KR"] = 0x00020019, ["KW"] = 0x00020006, ["KX"] = 0x00020019
    };

    public static bool IsTrustedSid(string? sid) => sid is not null && Trusted.Contains(sid);

    public static StateSecurity? Parse(string sddl)
    {
        if (string.IsNullOrWhiteSpace(sddl)) return null;
        var owner = Regex.Match(sddl, @"O:(?<v>.*?)(?=G:|D:|S:|$)");
        var dacl = Regex.Match(sddl, @"D:(?<flags>[A-Z_]*)(?<aces>(?:\([^)]*\))*)");
        if (!dacl.Success) return new(owner.Success ? owner.Groups["v"].Value : null, false, false, []);
        var flags = dacl.Groups["flags"].Value;
        if (flags.Contains("NO_ACCESS_CONTROL", StringComparison.Ordinal)) return new(owner.Success ? owner.Groups["v"].Value : null, false, false, []);
        var aces = new List<StateAce>();
        foreach (Match ace in Regex.Matches(dacl.Groups["aces"].Value, @"\((?<body>[^)]*)\)"))
        {
            var fields = ace.Groups["body"].Value.Split(';');
            if (fields.Length < 6) return null;
            if (!TryRights(fields[2], out var rights)) return null;
            aces.Add(new(fields[0], fields[1], rights, fields[5]));
        }
        return new(owner.Success ? owner.Groups["v"].Value : null, true, flags.Contains('P', StringComparison.Ordinal), aces);
    }

    private static bool TryRights(string text, out uint rights)
    {
        rights = 0;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rights);
        if (text.Length == 0 || text.Length % 2 != 0) return false;
        for (var i = 0; i < text.Length; i += 2)
        {
            if (!RightCodes.TryGetValue(text.Substring(i, 2), out var bit)) return false;
            rights |= bit;
        }
        return true;
    }

    // Strict rule for every directory and file inside the state area.
    public static string? Check(StateObject entry, bool directory)
    {
        if (entry.IsReparsePoint) return "是重新導向的連結，不是一般資料夾或檔案";
        if (entry.IsDirectory != directory) return directory ? "預期是資料夾，實際是檔案" : "預期是檔案，實際是資料夾";
        if (!directory && entry.LinkCount != 1) return "檔案有多個硬式連結";
        var security = Parse(entry.Sddl);
        if (security is null || !security.DaclPresent) return "權限資訊無法判讀";
        if (!IsTrustedSid(security.Owner)) return "擁有者不是系統管理員群組或 SYSTEM";
        if (directory && !security.DaclProtected) return "沒有停用權限繼承";
        if (security.Aces.Any(x => !x.IsAllow && !x.IsDeny)) return "權限資訊無法判讀";
        if (security.Aces.Any(x => x.IsAllow && x.Rights != 0 && !IsTrustedSid(x.Sid))) return "權限允許一般使用者存取";
        return null;
    }

    // Rule for data left by the previous release under the shared ProgramData folder. Its files were
    // created by the elevated process (owner Administrators) and other principals had read access only.
    public static string? CheckLegacy(StateObject entry, bool directory)
    {
        if (entry.IsReparsePoint) return "是重新導向的連結，不是一般資料夾或檔案";
        if (entry.IsDirectory != directory) return directory ? "預期是資料夾，實際是檔案" : "預期是檔案，實際是資料夾";
        if (!directory && entry.LinkCount != 1) return "檔案有多個硬式連結";
        var security = Parse(entry.Sddl);
        if (security is null || !security.DaclPresent) return "權限資訊無法判讀";
        if (!IsTrustedSid(security.Owner)) return "擁有者不是系統管理員群組或 SYSTEM";
        foreach (var ace in security.Aces.Where(x => x.IsAllow && !x.InheritOnly && !IsTrustedSid(x.Sid)))
        {
            if (directory ? (ace.Rights & TakeoverRights) != 0 : (ace.Rights & ~(FileReadOnlyRights | GenericRead | GenericExecute)) != 0)
                return "權限允許一般使用者修改";
        }
        return null;
    }
}

public sealed class SecureStateDirectory : IStateArea
{
    private static readonly Regex SafeName = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,47}(\.[A-Za-z0-9]{1,8})?$", RegexOptions.CultureInvariant);
    private readonly IStateFileSystem fs;
    private readonly SecureStateDirectory? parent;
    private readonly Action<string>? notice;
    public string Root { get; }

    public SecureStateDirectory(IStateFileSystem fileSystem, string root, Action<string>? notice = null)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) throw new ArgumentException("狀態資料夾路徑必須是完整路徑。");
        fs = fileSystem; Root = root; this.notice = notice;
    }

    private SecureStateDirectory(SecureStateDirectory parent, string name)
    {
        fs = parent.fs; this.parent = parent; notice = parent.notice; Root = Path.Combine(parent.Root, name);
    }

    private static readonly Regex DeviceName = new(@"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public static bool IsSafeName(string name) => SafeName.IsMatch(name) && !DeviceName.IsMatch(name) && !name.EndsWith(".new", StringComparison.OrdinalIgnoreCase);

    private static string Validate(string name) => IsSafeName(name) ? name : throw new ArgumentException("狀態檔名稱不符合規則。");

    public string PathOf(string name) => Path.Combine(Root, Validate(name));

    // Verifies (or atomically creates) this directory and every managed ancestor before each operation.
    public void EnsureReady()
    {
        parent?.EnsureReady();
        var entry = fs.Inspect(Root);
        if (entry is null)
        {
            try { fs.CreateDirectory(Root, StateAclPolicy.ProtectedDirectorySddl); }
            catch (IOException) when (fs.Inspect(Root) is not null) { /* Created concurrently: verified below. */ }
            entry = fs.Inspect(Root) ?? throw new StateSecurityException("無法建立受保護的狀態資料夾。");
        }
        var problem = StateAclPolicy.Check(entry, true);
        if (problem is null) return;
        // Never trust or repair an unsafe directory in place: move it aside untouched and start clean.
        var quarantine = $"{Root}.untrusted-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
        try { fs.Rename(Root, quarantine); }
        catch (Exception) { throw new StateSecurityException($"狀態資料夾安全檢查未通過（{problem}），且無法移開。請以系統管理員身分刪除該資料夾後再開啟本程式。"); }
        notice?.Invoke($"狀態資料夾安全檢查未通過（{problem}），已移到 {quarantine}，內容不會被讀取。");
        fs.CreateDirectory(Root, StateAclPolicy.ProtectedDirectorySddl);
        entry = fs.Inspect(Root) ?? throw new StateSecurityException("無法建立受保護的狀態資料夾。");
        problem = StateAclPolicy.Check(entry, true);
        if (problem is not null) throw new StateSecurityException($"狀態資料夾安全檢查未通過（{problem}），已停止讀寫。");
    }

    private static string? FileProblem(StateObject entry) => StateAclPolicy.Check(entry, false);

    public byte[]? Read(string name)
    {
        var path = PathOf(name);
        EnsureReady();
        string? problem = null;
        var data = fs.ReadFile(path, entry => problem = FileProblem(entry));
        if (problem is not null) throw new StateSecurityException($"狀態檔安全檢查未通過（{problem}），已拒絕讀取。");
        return data;
    }

    public void Write(string name, ReadOnlySpan<byte> data)
    {
        var path = PathOf(name);
        EnsureReady();
        var existing = fs.Inspect(path);
        if (existing is not null && FileProblem(existing) is { } problem)
            throw new StateSecurityException($"狀態檔安全檢查未通過（{problem}），已拒絕覆寫。");
        fs.WriteFileAtomic(path, data);
    }

    public void Append(string name, ReadOnlySpan<byte> data)
    {
        var path = PathOf(name);
        EnsureReady();
        string? problem = null;
        fs.AppendFile(path, data, entry => problem = FileProblem(entry));
        if (problem is not null) throw new StateSecurityException($"狀態檔安全檢查未通過（{problem}），已拒絕寫入。");
    }

    public void Delete(string name)
    {
        var path = PathOf(name);
        EnsureReady();
        fs.DeleteFile(path + ".new");
        fs.DeleteFile(path);
    }

    public IStateArea Child(string name) => Subdirectory(name);
    public SecureStateDirectory Subdirectory(string name) => new(this, Validate(name));
}

public sealed class StateJsonFile<T>(IStateArea area, string name) where T : class
{
    public T? Load() => area.Read(name) is { } data ? StorageJson.Deserialize<T>(data) : null;
    public void Save(T value) => area.Write(name, JsonSerializer.SerializeToUtf8Bytes(value, StorageJson.Options));
    public void Clear() => area.Delete(name);
}

public sealed class PendingCreateStateStore(IStateArea area) : IPendingCreateStore
{
    private readonly StateJsonFile<PendingCreate> file = new(area, "pending-create.json");
    public PendingCreate? Load() => file.Load();
    public void Save(PendingCreate pending) => file.Save(pending);
    public void Clear() => file.Clear();
}

public sealed class PendingRecoveryStateStore(IStateArea area) : IPendingRecoveryStore
{
    private readonly StateJsonFile<PendingRecovery> file = new(area, "pending-recovery.json");
    public PendingRecovery? Load() => file.Load();
    public void Save(PendingRecovery pending) => file.Save(pending);
    public void Clear() => file.Clear();
}

public sealed class PendingMergeStateStore(IStateArea area) : IPendingMergeStore
{
    private readonly StateJsonFile<PendingMerge> file = new(area, "pending-merge.json");
    public PendingMerge? Load() => file.Load();
    public void Save(PendingMerge pending) => file.Save(pending);
    public void Clear() => file.Clear();
}

// Imports an interrupted merge left by the previous release in %ProgramData%\PartitionTW\merge.
// Only files owned by Administrators/SYSTEM that standard users could not modify are imported;
// anything else is ignored and reported. Per-user %LOCALAPPDATA% resume files are never read.
public static class LegacyMergeMigration
{
    public const string PendingName = "pending-merge.json";
    private static readonly string[] MoveFiles = ["move-journal.json", "move-stage.bin"];

    public static string? Run(IStateFileSystem fs, string legacyRoot, IStateArea state)
    {
        var merge = Path.Combine(legacyRoot, "merge");
        var legacyPending = Path.Combine(merge, PendingName);
        if (fs.Inspect(legacyPending) is null) return null;
        foreach (var directory in new[] { legacyRoot, merge })
        {
            var entry = fs.Inspect(directory);
            var problem = entry is null ? "找不到資料夾" : StateAclPolicy.CheckLegacy(entry, true);
            if (problem is not null) return $"舊版未完成合併紀錄的資料夾安全檢查未通過（{problem}），不會自動續做。";
        }
        if (state.Read(PendingName) is not null)
        {
            Remove(fs, merge, legacyPending, null);
            return null;
        }
        string? fileProblem = null;
        var pendingBytes = fs.ReadFile(legacyPending, entry => fileProblem = StateAclPolicy.CheckLegacy(entry, false));
        if (fileProblem is not null || pendingBytes is null)
            return $"舊版未完成合併紀錄的檔案安全檢查未通過（{fileProblem ?? "找不到檔案"}），不會自動續做。";
        var pending = StorageJson.Deserialize<PendingMerge>(pendingBytes);
        var copied = new List<(string Directory, string Name, byte[] Data)>();
        for (var i = 0; i < pending.Plan.Steps.Count; i++)
        {
            var moveDirectory = Path.Combine(merge, $"move-{i}");
            var entry = fs.Inspect(moveDirectory);
            if (entry is null) continue;
            if (StateAclPolicy.CheckLegacy(entry, true) is { } problem)
                return $"舊版搬移紀錄的資料夾安全檢查未通過（{problem}），不會自動續做。";
            foreach (var name in MoveFiles)
            {
                var data = fs.ReadFile(Path.Combine(moveDirectory, name), item => fileProblem = StateAclPolicy.CheckLegacy(item, false));
                if (fileProblem is not null) return $"舊版搬移紀錄的檔案安全檢查未通過（{fileProblem}），不會自動續做。";
                if (data is not null) copied.Add(($"move-{i}", name, data));
            }
        }
        foreach (var (directory, name, data) in copied) state.Child(directory).Write(name, data);
        state.Write(PendingName, pendingBytes);
        Remove(fs, merge, legacyPending, pending.Plan.Steps.Count);
        return null;
    }

    private static void Remove(IStateFileSystem fs, string merge, string legacyPending, int? steps)
    {
        static string? Verify(StateObject x) => StateAclPolicy.CheckLegacy(x, false);
        fs.DeleteFile(legacyPending, Verify);
        for (var i = 0; i < (steps ?? 64); i++)
            foreach (var name in MoveFiles)
                fs.DeleteFile(Path.Combine(merge, $"move-{i}", name), Verify);
    }
}

public static class StateText
{
    public static byte[] Line(string message) => Encoding.UTF8.GetBytes($"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
}
