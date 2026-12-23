using PartitionTW.App;
using PartitionTW.Core;

namespace PartitionTW.Worker;

// Minimal High-IL progress window. The task runs on a background thread (which also holds the
// keep-awake request); the window cannot be closed while it runs, matching OperationRunner.CanClose.
internal sealed class ProgressWindow : Form
{
    private readonly Label status = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(12) };
    private readonly ProgressBar bar = new() { Dock = DockStyle.Bottom, Height = 18, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30 };
    private readonly Label hint = new() { Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(12, 0, 12, 0) };
    private bool running = true;

    private ProgressWindow()
    {
        Text = L.T(WorkerPlanner.Title);
        Font = new Font("Microsoft JhengHei UI", 11f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = true; TopMost = true;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 170);
        hint.Text = L.T("執行期間請勿關機、拔除電源或磁碟。");
        Controls.Add(status); Controls.Add(hint); Controls.Add(bar);
        FormClosing += (_, e) => { if (!OperationRunner.CanClose(running)) e.Cancel = true; };
    }

    public static RunResult Run(Func<Action<string>, Action<ulong, ulong>, RunResult> work, ISleepGuard sleep, Action<string> log)
    {
        using var window = new ProgressWindow();
        RunResult? result = null;
        Exception? failure = null;
        window.status.Text = L.T("準備中…");
        window.Shown += (_, _) =>
        {
            var thread = new Thread(() =>
            {
                try
                {
                    using (sleep.KeepAwake())
                        result = work(window.Report, window.Copy);
                }
                catch (Exception ex) { failure = ex; }
                finally
                {
                    try { window.BeginInvoke(() => { window.running = false; window.Close(); }); }
                    catch (InvalidOperationException) { }
                }
            }) { IsBackground = false, Name = "PartitionTW task" };
            thread.Start();
        };
        Application.Run(window);
        if (failure is not null)
        {
            log($"TASK failed: {failure}");
            return new(false, L.T("執行時發生未預期的錯誤，已停止。請匯出紀錄後聯絡支援。"), new([], []), Incomplete: true);
        }
        return result ?? new(false, L.T("執行時發生未預期的錯誤，已停止。請匯出紀錄後聯絡支援。"), new([], []), Incomplete: true);
    }

    private void Report(string message)
    {
        try { BeginInvoke(() => status.Text = L.T(message)); } catch (InvalidOperationException) { }
    }

    private void Copy(ulong done, ulong total)
    {
        try
        {
            BeginInvoke(() =>
            {
                bar.Style = ProgressBarStyle.Continuous;
                bar.Value = total == 0 ? 0 : (int)Math.Min(100, done * 100 / total);
            });
        }
        catch (InvalidOperationException) { }
    }
}
