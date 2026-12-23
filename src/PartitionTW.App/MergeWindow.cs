using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PartitionTW.Core;

namespace PartitionTW.App;

public sealed class MergeWindow : Window
{
    private readonly StorageSnapshot snapshot;
    private readonly char? systemDrive = MainWindow.SystemDrive();
    private readonly ComboBox targets = new() { MinWidth = 440 };
    private readonly StackPanel spaces = new();
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, FontSize = 17, Margin = new(0, 14, 0, 8) };
    private readonly CheckBox backedUp = new() { Content = L.T("我已備份"), FontSize = 16 };
    private readonly Button execute = new() { Content = MainWindow.Shield(L.T("開始合併")), IsEnabled = false, Padding = new(16, 8, 16, 8) };
    public (PartitionInfo Target, MergeIntent Intent)? Selection { get; private set; }

    public MergeWindow(Window owner, StorageSnapshot snapshot)
    {
        Owner = owner; this.snapshot = snapshot;
        Title = L.T("合併未配置空間"); Width = 700; Height = 630; MinWidth = 560; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; Background = Brushes.White; FontSize = 15;
        var root = new Grid { Margin = new(22) };
        root.RowDefinitions.Add(new() { Height = GridLength.Auto }); root.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto }); Content = root;
        root.Children.Add(new TextBlock { Text = L.T("合併未配置空間"), FontSize = 24, FontWeight = FontWeights.SemiBold });
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new(0, 16, 0, 0) };
        Grid.SetRow(scroll, 1); root.Children.Add(scroll);
        var body = new StackPanel(); scroll.Content = body;
        body.Children.Add(new TextBlock { Text = L.T("要擴大的槽"), FontSize = 16 });
        body.Children.Add(targets);
        body.Children.Add(new TextBlock { Text = L.T("要併入的未配置空間（可勾選多塊）"), FontSize = 16, Margin = new(0, 16, 0, 4) });
        body.Children.Add(spaces); body.Children.Add(summary);
        body.Children.Add(backedUp);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 15, 0, 0) };
        Grid.SetRow(buttons, 2); root.Children.Add(buttons);
        var cancel = new Button { Content = L.T("取消"), IsCancel = true, IsDefault = true, Padding = new(16, 8, 16, 8), Margin = new(0, 0, 10, 0) };
        buttons.Children.Add(cancel); buttons.Children.Add(execute);
        targets.SelectionChanged += (_, _) => RebuildSpaces();
        backedUp.Checked += (_, _) => UpdatePlan(); backedUp.Unchecked += (_, _) => UpdatePlan();
        execute.Click += ExecuteClicked;
        Loaded += (_, _) => cancel.Focus();
        foreach (var p in snapshot.Partitions.Where(x => x.Letter.HasValue && x.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.DiskNumber).ThenBy(x => x.Offset))
            targets.Items.Add(new ComboBoxItem { Content = L.F("磁碟 {0} · {1} 槽 · {2:F1} GiB", p.DiskNumber, p.Letter, p.Size / (double)PartitionRules.GiB), Tag = p });
        if (targets.Items.Count > 0) targets.SelectedIndex = 0;
    }

    private void RebuildSpaces()
    {
        spaces.Children.Clear();
        if (targets.SelectedItem is not ComboBoxItem { Tag: PartitionInfo target }) { UpdatePlan(); return; }
        foreach (var free in PartitionRules.FreeSpaces(snapshot, target.DiskNumber).Where(x => x.Offset >= target.Offset + target.Size && PartitionRules.IsVisibleFreeSpace(x.Size)))
        {
            var box = new CheckBox { Content = L.F("磁碟 {0} · {1:F1} GiB 處 · {2:F1} GiB", free.DiskNumber, free.Offset / (double)PartitionRules.GiB, free.Size / (double)PartitionRules.GiB), Tag = free.Offset, FontSize = 15, Margin = new(0, 3, 0, 3) };
            box.Checked += (_, _) => UpdatePlan(); box.Unchecked += (_, _) => UpdatePlan();
            spaces.Children.Add(box);
        }
        UpdatePlan();
    }

    private ulong[] SelectedOffsets() =>
        spaces.Children.OfType<CheckBox>().Where(x => x.IsChecked == true).Select(x => (ulong)x.Tag).ToArray();

    private void UpdatePlan()
    {
        execute.IsEnabled = false;
        if (targets.SelectedItem is not ComboBoxItem { Tag: PartitionInfo target }) return;
        var result = MergePlanner.Plan(snapshot, target.DiskNumber, target.Number, SelectedOffsets(), systemDrive);
        if (!result.Allowed) { summary.Text = L.T(result.Reason); return; }
        var plan = result.Plan!;
        var copyBytes = plan.Steps.Where(x => x.Kind == MergeStepKind.Move).Sum(x => (decimal)x.Size);
        var minutes = Math.Max(1, (int)Math.Ceiling((double)copyBytes / (60d * 80 * 1024 * 1024)));
        summary.Text = L.F("預計為 {0} 槽增加 {1:F1} GiB。預估至少 {2} 分鐘，請保持供電。",
            target.Letter, plan.AddedBytes / (double)PartitionRules.GiB, minutes) + "\n" +
            string.Join("\n", plan.Steps.Select(step => step.Kind switch
            {
                MergeStepKind.Move => L.F("搬移 #{0} {1}：起點 {2} MiB → {3} MiB（{4}）", step.Partition,
                    snapshot.Partitions.Single(p => p.DiskNumber == plan.Disk && p.Number == step.Partition).Letter,
                    step.SourceOffset / PartitionRules.MiB, step.DestinationOffset / PartitionRules.MiB, PartitionRules.FormatSize(step.Size)),
                MergeStepKind.RebuildRecovery => L.T("會停用並重建 Windows 復原環境（WinRE）。"),
                _ => ""
            }).Where(line => line.Length > 0));
        execute.IsEnabled = backedUp.IsChecked == true;
    }

    private void ExecuteClicked(object sender, RoutedEventArgs e)
    {
        if (!execute.IsEnabled || targets.SelectedItem is not ComboBoxItem { Tag: PartitionInfo target }) return;
        Selection = (target, new(target.Number, SelectedOffsets()));
        DialogResult = true;
    }
}
