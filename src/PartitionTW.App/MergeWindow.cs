using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PartitionTW.App.Storage;
using PartitionTW.Core;

namespace PartitionTW.App;

public sealed class MergeWindow : Window
{
    private readonly StorageSnapshot snapshot;
    private readonly WindowsStorageProvider storage;
    private readonly PendingMergeStateStore store = new(AppState.Root);
    private readonly char? systemDrive = AppState.SystemDrive;
    private readonly ComboBox targets = new() { MinWidth = 440 };
    private readonly StackPanel spaces = new();
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, FontSize = 17, Margin = new(0, 14, 0, 8) };
    private readonly TextBlock status = new() { FontSize = 16, TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
    private readonly CheckBox backedUp = new() { Content = "我已備份", FontSize = 16 };
    private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 100, Height = 18, Margin = new(0, 12, 0, 0) };
    private readonly TextBlock remaining = new() { FontSize = 16, TextWrapping = TextWrapping.Wrap, Margin = new(0, 5, 0, 0) };
    private readonly Button execute = new() { Content = "開始合併", IsEnabled = false, Padding = new(16, 8, 16, 8) };
    private MergePlan? plan;
    private bool running;

    public MergeWindow(Window owner, StorageSnapshot snapshot, WindowsStorageProvider storage)
    {
        Owner = owner; this.snapshot = snapshot; this.storage = storage;
        Title = "合併未配置空間"; Width = 700; Height = 630; MinWidth = 560; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; Background = Brushes.White; FontSize = 15;
        var root = new Grid { Margin = new(22) };
        root.RowDefinitions.Add(new() { Height = GridLength.Auto }); root.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto }); Content = root;
        root.Children.Add(new TextBlock { Text = "合併未配置空間", FontSize = 24, FontWeight = FontWeights.SemiBold });
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new(0, 16, 0, 0) };
        Grid.SetRow(scroll, 1); root.Children.Add(scroll);
        var body = new StackPanel(); scroll.Content = body;
        body.Children.Add(new TextBlock { Text = "要擴大的槽", FontSize = 16 });
        body.Children.Add(targets);
        body.Children.Add(new TextBlock { Text = "要併入的未配置空間（可勾選多塊）", FontSize = 16, Margin = new(0, 16, 0, 4) });
        body.Children.Add(spaces); body.Children.Add(summary);
        body.Children.Add(backedUp); body.Children.Add(progress); body.Children.Add(remaining); body.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 15, 0, 0) };
        Grid.SetRow(buttons, 2); root.Children.Add(buttons);
        var cancel = new Button { Content = "取消", IsCancel = true, IsDefault = true, Padding = new(16, 8, 16, 8), Margin = new(0, 0, 10, 0) };
        cancel.Click += (_, _) => Close(); buttons.Children.Add(cancel); buttons.Children.Add(execute);
        targets.SelectionChanged += (_, _) => RebuildSpaces();
        backedUp.Checked += (_, _) => UpdatePlan(); backedUp.Unchecked += (_, _) => UpdatePlan();
        execute.Click += ExecuteClicked;
        Closing += (_, e) => { if (running) e.Cancel = true; };
        Loaded += (_, _) => cancel.Focus();
        foreach (var p in snapshot.Partitions.Where(x => x.Letter.HasValue && x.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.DiskNumber).ThenBy(x => x.Offset))
            targets.Items.Add(new ComboBoxItem { Content = $"磁碟 {p.DiskNumber} · {p.Letter} 槽 · {p.Size / (double)PartitionRules.GiB:F1} GiB", Tag = p });
        if (targets.Items.Count > 0) targets.SelectedIndex = 0;
    }

    private void RebuildSpaces()
    {
        spaces.Children.Clear();
        if (targets.SelectedItem is not ComboBoxItem { Tag: PartitionInfo target }) { UpdatePlan(); return; }
        foreach (var free in PartitionRules.FreeSpaces(snapshot, target.DiskNumber).Where(x => x.Offset >= target.Offset + target.Size && PartitionRules.IsVisibleFreeSpace(x.Size)))
        {
            var box = new CheckBox { Content = $"磁碟 {free.DiskNumber} · {free.Offset / (double)PartitionRules.GiB:F1} GiB 處 · {free.Size / (double)PartitionRules.GiB:F1} GiB", Tag = free.Offset, FontSize = 15, Margin = new(0, 3, 0, 3) };
            box.Checked += (_, _) => UpdatePlan(); box.Unchecked += (_, _) => UpdatePlan();
            spaces.Children.Add(box);
        }
        UpdatePlan();
    }

    private void UpdatePlan()
    {
        plan = null; execute.IsEnabled = false;
        if (targets.SelectedItem is not ComboBoxItem { Tag: PartitionInfo target }) return;
        var selected = spaces.Children.OfType<CheckBox>().Where(x => x.IsChecked == true).Select(x => (ulong)x.Tag).ToArray();
        var result = MergePlanner.Plan(snapshot, target.DiskNumber, target.Number, selected, systemDrive);
        if (!result.Allowed) { summary.Text = result.Reason; return; }
        plan = result.Plan!;
        var moves = plan.Steps.Where(x => x.Kind == MergeStepKind.Move).Select(x => snapshot.Partitions.Single(p => p.DiskNumber == target.DiskNumber && p.Number == x.Partition));
        var moveText = string.Join("、", moves.Select(x => $"{x.Letter} 槽"));
        var copyBytes = plan.Steps.Where(x => x.Kind == MergeStepKind.Move).Sum(x => (decimal)x.Size);
        var minutes = Math.Max(1, (int)Math.Ceiling((double)copyBytes / (60d * 80 * 1024 * 1024)));
        summary.Text = $"{(moveText.Length > 0 ? moveText + "會移到後面，大小與資料不變；" : "")}{target.Letter} 槽增加 {plan.AddedBytes / (double)PartitionRules.GiB:F1} GiB。" +
            (plan.Steps.Any(x => x.Kind == MergeStepKind.RebuildRecovery) ? "Windows 復原分割區會在新位置重建。" : "") +
            $"預估至少 {minutes} 分鐘；執行期間請保持供電。";
        bool noPending;
        try { noPending = store.Load() is null; }
        catch (Exception ex) { noPending = false; summary.Text = ex.Message; }
        execute.IsEnabled = !running && backedUp.IsChecked == true && noPending;
    }

    private async void ExecuteClicked(object sender, RoutedEventArgs e)
    {
        if (plan is null || running || targets.SelectedItem is not ComboBoxItem { Tag: PartitionInfo target }) return;
        if (new PromptWindow(this, summary.Text, "開始合併").ShowDialog() != true) return;
        running = true; execute.IsEnabled = false; targets.IsEnabled = false;
        var timer = Stopwatch.StartNew();
        var total = plan.Steps.Where(x => x.Kind == MergeStepKind.Move).Sum(x => (decimal)x.Size);
        var completedSteps = 0m;
        var activeStep = -1;
        try
        {
            var result = await Task.Run(() => new MergeRunner(storage, storage, new WindowsMergeDevice { DiagnosticLog = storage.ReadLog }, store, AppState.Root, systemDrive)
                .Start(snapshot, plan, new Confirmation(true),
                    text => Dispatcher.Invoke(() =>
                    {
                        status.Text = text;
                        storage.ReadLog?.Invoke(text);
                        if (text.StartsWith("步驟 ") && int.TryParse(text.Split('/')[0].Split(' ')[1], out var stepNumber) && stepNumber != activeStep)
                        {
                            activeStep = stepNumber;
                            completedSteps = plan.Steps.Take(stepNumber - 1).Where(x => x.Kind == MergeStepKind.Move).Sum(x => (decimal)x.Size);
                        }
                    }),
                    (done, _) => Dispatcher.Invoke(() =>
                    {
                        var fraction = total == 0 ? 100 : Math.Min(100, (double)((completedSteps + done) / total * 100));
                        progress.Value = fraction;
                        var seconds = fraction > 0 ? timer.Elapsed.TotalSeconds * (100 - fraction) / fraction : 0;
                        remaining.Text = fraction > 0 ? $"搬移進度 {fraction:F1}% · 約剩 {TimeSpan.FromSeconds(seconds):hh\\:mm\\:ss}" : "準備搬移中";
                    })));
            status.Text = L.T(result.Message);
            if (result.Succeeded) { progress.Value = 100; remaining.Text = "完成"; MessageBox.Show(this, "合併完成。請核對槽位與檔案。", "PartitionTW"); running = false; Close(); }
        }
        catch (Exception ex) { status.Text = ex.Message; }
        finally { running = false; targets.IsEnabled = true; UpdatePlan(); }
    }
}
