using System.IO;
using System.Security.Principal;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PartitionTW.App;
using PartitionTW.Worker.Storage;
using PartitionTW.Core;

namespace PartitionTW.Worker;

// PartitionTW.Worker.exe --v 1 --task <task> --request <base64url JSON> --result-pipe <name> --parent <pid>
// Exit codes: 0 success, 1 safe stop (disk unchanged), 2 invalid arguments, 3 cancelled by the user,
// 4 unfinished-operation record kept, 5 another worker is running, 6 state folder unsafe, 7 internal error.
internal static class Program
{
    public const string Version = "0.4.0";

    [STAThread]
    private static int Main(string[] args)
    {
        if (!IsElevatedAdministrator()) return (int)WorkerExit.StateUnsafe;
        var command = WorkerProtocol.TryParse(args, out var error);
        if (command is null)
        {
            AppState.Log($"WORKER rejected command line: {error}");
            return (int)WorkerExit.BadArguments;
        }
        L.English = command.Request.Lang == "en";
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var instance = new Mutex(true, WorkerProtocol.MutexName, out var created);
        using var pipe = ResultPipe.Connect(command.ResultPipe, command.Parent, AppState.Log);
        void Finish(WorkerExit exit, string code, string message, RunResult? result = null, PendingSummary? pending = null) =>
            pipe?.Send(new(WorkerProtocol.Version, command.Request.Nonce, (int)exit, code, message, result?.Current,
                pending, result?.Checks), AppState.Log);
        if (!created)
        {
            Finish(WorkerExit.AlreadyRunning, "already-running", L.T("PartitionTW 已經在執行另一項磁碟工作，請等它完成。"));
            return (int)WorkerExit.AlreadyRunning;
        }
        try
        {
            AppState.Log($"WORKER start task={WorkerTasks.Name(command.Task)} nonce={command.Request.Nonce}");
            if (AppState.Prepare() is { } problem && Log(problem))
            {
                Finish(WorkerExit.StateUnsafe, "state-unsafe", L.T("暫存與續做資料夾無法使用，已停止磁碟操作。"));
                return (int)WorkerExit.StateUnsafe;
            }
            var (exit, code, message, result, pending) = new WorkerHost(command, Version).Run();
            AppState.Log($"WORKER end task={WorkerTasks.Name(command.Task)} exit={(int)exit} code={code}");
            if (WorkerTasks.Writes(command.Task))
            {
                try { WorkerHost.StatusArea.Append(StatusBeacon.SummaryFileName, StateText.Line($"{WorkerTasks.Name(command.Task)}: {code}")); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppState.Log($"STATUS summary: {ex.Message}"); }
            }
            Finish(exit, code, message, result, pending);
            return (int)exit;
        }
        catch (Exception ex)
        {
            AppState.Log($"WORKER internal error: {ex}");
            Finish(WorkerExit.InternalError, "internal-error", L.T("執行時發生未預期的錯誤，已停止。請匯出紀錄後聯絡支援。"));
            return (int)WorkerExit.InternalError;
        }
        finally
        {
            try { instance.ReleaseMutex(); } catch (ApplicationException) { }
        }
    }

    private static bool Log(string message) { AppState.Log($"STATE {message}"); return true; }

    // Runtime guard (§6.1): the state folder is touched only by an elevated administrator token.
    private static bool IsElevatedAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return false;
        const int tokenIntegrityLevel = 25, highIntegrity = 0x3000;
        GetTokenInformation(identity.AccessToken, tokenIntegrityLevel, IntPtr.Zero, 0, out var size);
        if (size <= 0) return false;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(identity.AccessToken, tokenIntegrityLevel, buffer, size, out _)) return false;
            var sid = new SecurityIdentifier(Marshal.ReadIntPtr(buffer)).Value;
            return int.TryParse(sid.AsSpan(sid.LastIndexOf('-') + 1), out var rid) && rid >= highIntegrity;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass, IntPtr data, int size, out int required);
}
