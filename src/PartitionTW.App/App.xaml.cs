using System.IO;
using System.Windows;
using PartitionTW.App.Storage;
using PartitionTW.Core;
namespace PartitionTW.App;
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length == 1 && e.Args[0] == "--resume")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var log = Path.Combine(PendingMergeFile.DirectoryPath, "resume.log");
            try
            {
                var pending = new PendingMergeFile();
                var state = pending.Load() ?? throw new InvalidOperationException("沒有待續做的合併操作。");
                // Storage queries await asynchronous I/O. Run without WPF's synchronization
                // context so their synchronous wrappers cannot block the startup dispatcher.
                var result = Task.Run(() =>
                {
                    using var provider = new WindowsStorageProvider();
                    return new MergeRunner(provider, provider, new WindowsMergeDevice(), pending,
                        PendingMergeFile.DirectoryPath, Environment.GetEnvironmentVariable("SystemDrive")?.FirstOrDefault())
                        .Continue(state, step => File.AppendAllText(log, $"{DateTimeOffset.Now:O} {step}{Environment.NewLine}"));
                }).GetAwaiter().GetResult();
                File.AppendAllText(log, $"{DateTimeOffset.Now:O} {result.Message}{Environment.NewLine}");
                Shutdown(result.Succeeded ? 0 : 1);
            }
            catch (Exception ex)
            {
                Directory.CreateDirectory(PendingMergeFile.DirectoryPath);
                File.AppendAllText(log, $"{DateTimeOffset.Now:O} {ex}{Environment.NewLine}");
                Shutdown(1);
            }
            return;
        }
        if (e.Args.Length != 0) { Shutdown(2); return; }
        new MainWindow().Show();
    }
}
