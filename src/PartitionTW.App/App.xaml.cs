using System.Threading;
using System.Windows;
using PartitionTW.App.Storage;
using PartitionTW.Core;
namespace PartitionTW.App;
public partial class App : Application
{
    private static Mutex? _instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var resume = e.Args.Length == 1 && e.Args[0] == "--resume";
        if (!resume && e.Args.Length != 0) { Shutdown(2); return; }
        // One elevated instance at a time, so the UI and --resume can never continue the same
        // operation concurrently. Creating a Global\ object requires administrator rights.
        _instance = new Mutex(true, @"Global\PartitionTW.Elevated", out var created);
        if (!created)
        {
            if (!resume) MessageBox.Show("PartitionTW 已經在執行中，請先關閉另一個視窗。", "PartitionTW");
            Shutdown(resume ? 1 : 3);
            return;
        }
        if (resume)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            void Log(string message)
            {
                AppState.Log(message);
                try { AppState.Root.Append("resume.log", StateText.Line(message)); } catch { /* best effort */ }
            }
            try
            {
                if (AppState.Prepare() is { } problem) throw new InvalidOperationException(problem);
                foreach (var notice in AppState.TakeNotices()) Log(notice);
                var pending = new PendingMergeStateStore(AppState.Root);
                var state = pending.Load() ?? throw new InvalidOperationException("沒有待續做的合併操作。");
                // Storage queries await asynchronous I/O. Run without WPF's synchronization
                // context so their synchronous wrappers cannot block the startup dispatcher.
                var result = Task.Run(() =>
                {
                    using var provider = new WindowsStorageProvider { ReadLog = Log };
                    return new MergeRunner(provider, provider, new WindowsMergeDevice(), pending,
                        AppState.Root, AppState.SystemDrive)
                        .Continue(state, Log);
                }).GetAwaiter().GetResult();
                Log(result.Message);
                Shutdown(result.Succeeded ? 0 : 1);
            }
            catch (Exception ex)
            {
                Log(ex.ToString());
                Shutdown(1);
            }
            return;
        }
        new MainWindow().Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _instance?.ReleaseMutex(); } catch (ApplicationException) { }
        _instance?.Dispose();
        base.OnExit(e);
    }
}
