using System.Diagnostics;
using System.IO;
using System.Reflection;
using PartitionTW.Core;

namespace PartitionTW.Worker.Storage;

// Single administrator-only state directory: %ProgramData%\PartitionTWState.
// Resolved through the ProgramData known folder (not an environment variable). Under MSIX this is
// the real C:\ProgramData because the package declares no VFS for Common AppData.
internal static class AppState
{
    private static readonly object LogSync = new();
    private static readonly List<string> Notices = [];
    public static string ProgramData => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    public static readonly WindowsStateFileSystem FileSystem = new();
    public static readonly SecureStateDirectory Root = new(FileSystem, Path.Combine(ProgramData, "PartitionTWState"), Notice);
    public static SecureStateDirectory Bridge => Root.Subdirectory("bridge");
    public static SecureStateDirectory Mount => Root.Subdirectory("mount");
    public static SecureStateDirectory Work => Root.Subdirectory("work");

    // Windows drive from GetSystemDirectoryW, not from the user-definable %SystemDrive% variable.
    public static char? SystemDrive => Path.GetPathRoot(Environment.SystemDirectory) is { Length: > 0 } root && char.IsAsciiLetter(root[0])
        ? char.ToUpperInvariant(root[0]) : null;

    private static void Notice(string message) { lock (Notices) Notices.Add(message); }

    public static IReadOnlyList<string> TakeNotices() { lock (Notices) { var copy = Notices.ToArray(); Notices.Clear(); return copy; } }

    // Verifies the state directory. Records left by 0.3.2 in this same protected folder are read by the
    // stores (strict schema, then rewritten with an integrity envelope); 0.3.1 locations are no longer read.
    // Returns a plain-language problem description, or null when the state area is usable.
    public static string? Prepare()
    {
        try
        {
            Root.EnsureReady();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return ex is StateSecurityException ? ex.Message : "暫存與續做資料夾無法使用，已停止磁碟操作。";
        }
    }

    public static void Log(string message)
    {
        lock (LogSync)
        {
            try { Root.Append("operations.log", StateText.Line(message)); }
            catch (Exception) { /* Logging must never stop a disk operation or its cleanup. */ }
        }
    }

    public static IReadOnlyDictionary<string, byte[]> EmbeddedScripts()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var scripts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in BridgeScripts.Names)
        {
            using var stream = assembly.GetManifestResourceStream("PartitionTW.Bridge." + name)
                ?? throw new InvalidDataException("程式內建的磁碟指令檔不完整。");
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            scripts[name] = memory.ToArray();
        }
        return scripts;
    }

    // powershell.exe from GetSystemDirectoryW, a rebuilt environment, TEMP inside the protected area.
    public static ProcessStartInfo PowerShell()
    {
        var system = Environment.SystemDirectory;
        var path = SystemTools.PowerShell(system);
        if (!File.Exists(path)) throw new FileNotFoundException("找不到 Windows PowerShell。");
        var work = Work;
        work.EnsureReady();
        Mount.EnsureReady();
        // The .NET default never goes through the shell: the executable is started directly, without a window.
        var psi = new ProcessStartInfo(path) { CreateNoWindow = true, WorkingDirectory = system };
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
        var folders = new Dictionary<string, string>
        {
            ["ProgramData"] = ProgramData, ["ALLUSERSPROFILE"] = ProgramData,
            ["ProgramFiles"] = programFiles, ["ProgramW6432"] = programFiles,
            ["ProgramFiles(x86)"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            ["CommonProgramFiles"] = common, ["CommonProgramW6432"] = common,
            ["CommonProgramFiles(x86)"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86)
        };
        psi.Environment.Clear();
        foreach (var (name, value) in SafeProcessEnvironment.Build(system, work.Root, folders, Environment.GetEnvironmentVariables()))
            psi.Environment[name] = value;
        return psi;
    }
}
