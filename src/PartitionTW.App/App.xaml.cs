using System.Threading;
using System.Windows;

namespace PartitionTW.App;

public partial class App : Application
{
    private Mutex? instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length != 0) { Shutdown(2); return; }
        instance = new Mutex(false, @"Local\PartitionTW.App", out var created);
        if (!created)
        {
            MessageBox.Show(L.T("PartitionTW 已經在執行中，請先關閉另一個視窗。"), "PartitionTW");
            Shutdown(3);
            return;
        }
        new MainWindow().Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
