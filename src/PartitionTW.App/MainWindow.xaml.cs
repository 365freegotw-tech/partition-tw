using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using PartitionTW.Core;
using PartitionTW.Platform.Read;

namespace PartitionTW.App;

public partial class MainWindow : Window
{
    private readonly WorkerLauncher _launcher = new();
    private readonly DispatcherTimer _probeExpiry = new() { Interval = TimeSpan.FromMinutes(10) };
    private readonly List<string> _log = [];
    private StorageSnapshot? _basic;
    private StorageSnapshot? _snapshot;
    private StatusDocument? _pending;
    private DateTimeOffset _probeTime;
    private OperationRequest? _preview;
    private PartitionInfo? _rightToDelete;
    private (DiskAnchor Disk, PartitionAnchor Partition, bool System)? _repairTarget;
    private bool _running;
    private bool _reading;
    private CancellationTokenSource? _readCancellation;
    private string[] _statusLines = ["基本檢視（一般權限）。進行磁碟調整前，請先按「完整掃描（系統管理員）」。"];
    private bool Busy => _running || _reading;
    private bool HasProbe => _launcher.CachedProbe?.Snapshot is not null;
    private sealed record Target(int Disk, int Partition, ulong Offset, string Name);

    public MainWindow()
    {
        InitializeComponent();
        var area = SystemParameters.WorkArea;
        Width = Math.Min(1050, area.Width);
        Height = Math.Min(830, area.Height);
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
        _probeExpiry.Tick += (_, _) => { InvalidateScan(); UpdateView(); };
        Loaded += async (_, _) =>
        {
            LanguageChanged(this, null!);
            ReadPending();
            UpdateControls();
            await Refresh();
        };
    }

    private void SetStatus(params string[] lines)
    {
        _statusLines = lines;
        StatusText.Text = string.Join("\n", lines.Select(L.T));
    }

    private void Log(string message) => _log.Add($"{DateTimeOffset.Now:O} {message}");

    private static string StatusPath(string name) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PartitionTWStatus", name);

    private void ReadPending()
    {
        try
        {
            var path = StatusPath(StatusBeacon.FileName);
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length is <= 0 or > 4096) { _pending = null; return; }
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            _pending = StatusBeacon.Parse(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _pending = null; }
    }

    private void UpdateControls()
    {
        var kind = _pending?.Pending;
        PendingPanel.Visibility = kind is null ? Visibility.Collapsed : Visibility.Visible;
        PendingText.Text = kind switch
        {
            PendingSummary.Unknown => L.T("無法驗證續做紀錄，請先用完整掃描檢查。"),
            null => "",
            _ => L.F("上次的「{0}」停在步驟 {1}／{2}。請檢查後再選擇下一步。",
                L.T(kind == PendingSummary.Merge ? "合併未配置空間" : kind == PendingSummary.Recovery ? "重建復原分割區" : "建立新槽"),
                _pending!.Step, _pending.Of)
        };
        if (_pending?.FailureCode == MergeFailure.PausedOnBattery)
            PendingText.Text += " " + L.T("請接上電源後再繼續。");
        RestoreButton.Visibility = kind is PendingSummary.Create or PendingSummary.Recovery ||
            kind == PendingSummary.Merge && _pending?.Stage is "DeleteRecovery" or "RebuildRecovery" ? Visibility.Visible : Visibility.Collapsed;
        RestoreButton.Content = Shield(L.T(kind == PendingSummary.Create ? "把空間併回原槽" : "只重試啟用 Windows 復原環境"));
        RestoreButton.IsEnabled = AbandonButton.IsEnabled = !Busy && kind is not (null or PendingSummary.Unknown);
        var scanIssues = _pending?.FailureCode == MergeFailure.ScanIssues;
        ResumeButton.IsEnabled = AbandonButton.IsEnabled;
        ResumeButton.Content = Shield(L.T(scanIssues ? "重新檢查（管理員）" : "檢查並繼續（管理員）"));
        if (scanIssues)
            PendingText.Text = L.T("合併已完成。可重新檢查磁碟，或放棄這筆紀錄。");
        RefreshButton.IsEnabled = !Busy;
        LanguageBox.IsEnabled = !_running;
        ScanButton.IsEnabled = !Busy;
        CancelReadButton.Visibility = _reading ? Visibility.Visible : Visibility.Collapsed;
        ScanState.Text = HasProbe ? L.F("完整掃描完成（{0:t}）。", _probeTime.ToLocalTime()) :
            L.T("基本檢視（一般權限）。進行磁碟調整前，請先按「完整掃描（系統管理員）」。");
        ActionPanel.IsEnabled = PreviewButton.IsEnabled = TargetBox.IsEnabled = MergeButton.IsEnabled = !Busy && HasProbe && kind is null;
        DeleteRightButton.IsEnabled = !Busy && HasProbe && kind is null;
        RepairButton.IsEnabled = !Busy;
        UpdateExecute();
    }

    private void UpdateView()
    {
        _snapshot = _launcher.CachedProbe?.Snapshot ?? _basic;
        RebuildTargets();
        RenderAllDisks();
        UpdateControls();
    }

    private void InvalidateScan()
    {
        _launcher.Invalidate();
        _probeExpiry.Stop();
    }

    private async Task Refresh(bool showReading = true, int? disk = null)
    {
        if (Busy) return;
        _reading = true;
        using var cancellation = new CancellationTokenSource();
        _readCancellation = cancellation;
        UpdateControls();
        if (showReading) SetStatus("讀取磁碟配置中…");
        var message = "";
        try
        {
            var fresh = await Task.Run(() => MediumDiskReader.Read(cancellation.Token, disk), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (disk is int number && _basic is { } previous)
                fresh = fresh with
                {
                    Disks = previous.Disks.Where(d => d.Number != number).Concat(fresh.Disks).OrderBy(d => d.Number).ToArray(),
                    Partitions = previous.Partitions.Where(p => p.DiskNumber != number).Concat(fresh.Partitions).ToArray()
                };
            if (_basic is null || !SameLayout(fresh, _basic)) InvalidateScan();
            _basic = fresh;
            if (fresh.Disks.Count == 0) message = "沒有讀到磁碟。可重新整理，或使用完整掃描。";
        }
        catch (OperationCanceledException) { message = "讀取已取消；請重新整理後再操作。"; }
        catch (Exception ex)
        {
            Log($"Disk inventory: {ex.Message}");
            InvalidateScan();
            _basic = null;
            message = "沒有讀到磁碟。可重新整理，或使用完整掃描。";
        }
        finally
        {
            _readCancellation = null;
            _reading = false;
            ReadPending();
            UpdateView();
        }
        if (showReading) SetStatus(message.Length > 0 ? message : HasProbe ? "請先選擇操作並預覽。" :
            "基本檢視（一般權限）。進行磁碟調整前，請先按「完整掃描（系統管理員）」。");
    }

    private static bool SameLayout(StorageSnapshot a, StorageSnapshot b) =>
        a.Disks.Select(d => (d.Number, d.Size, d.Style, d.GptDiskId, d.Model, d.ProbeError))
            .SequenceEqual(b.Disks.Select(d => (d.Number, d.Size, d.Style, d.GptDiskId, d.Model, d.ProbeError))) &&
        Geometry(a).SequenceEqual(Geometry(b)) &&
        (a.UsedLetters ?? []).Order().SequenceEqual((b.UsedLetters ?? []).Order());

    private static IEnumerable<(int Disk, int Part, ulong Offset, ulong Size, Guid? Id, ulong Attributes, int MbrType, char? Letter)> Geometry(StorageSnapshot s) => s.Partitions.OrderBy(p => p.DiskNumber).ThenBy(p => p.Offset).ThenBy(p => p.Number)
        .Select(p => (p.DiskNumber, p.Number, p.Offset, p.Size, p.PartitionGuid, p.GptAttributes, p.MbrType, p.Letter));

    private void CancelReadClicked(object sender, RoutedEventArgs e) => _readCancellation?.Cancel();

    private void RenderAllDisks()
    {
        DiskBars.Children.Clear(); if (_snapshot is null) return;
        foreach (var d in _snapshot.Disks)
        {
            var heading = new WrapPanel { Margin = new(0, 8, 0, 5) };
            heading.Children.Add(new TextBlock { Text = $"{L.T("磁碟")} {d.Number} · {d.Size / (double)PartitionRules.GiB:F1} GiB · {d.Style}{(string.IsNullOrWhiteSpace(d.Model) ? "" : " · " + d.Model)}{(d.ProbeError is null ? "" : " · " + L.T("無法確認"))}", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            var retry = new Button { Content = L.T("重新讀取這顆磁碟"), Padding = new(8, 3, 8, 3), Margin = new(10, 0, 0, 0), IsEnabled = PartitionRules.CanRetryDisk(d, Busy) };
            retry.Click += async (_, _) => await Refresh(disk: d.Number);
            heading.Children.Add(retry);
            DiskBars.Children.Add(heading);
            DrawBar(DiskBars, _snapshot, d.Number, null, false);
            foreach (var extended in _snapshot.Partitions.Where(p => p.DiskNumber == d.Number && PartitionRules.IsExtended(p)))
                DiskBars.Children.Add(new TextBlock { Text = $"{L.T("延伸分割區")} {extended.Size / (double)PartitionRules.GiB:F1} GiB · {L.T("延伸分割區內的未配置空間暫不支援操作。")}", Foreground = Brushes.DarkSlateGray, Margin = new(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap });
        }
    }
    private void RebuildTargets(Target? preferred = null, bool deleted = false)
    {
        preferred ??= (TargetBox.SelectedItem as ComboBoxItem)?.Tag as Target;
        var mode = ActionMode();
        var create = mode == Operation.Create;
        var (showSize, showNewVolumeFields) = PartitionRules.VisibleFields(mode);
        if (SizePanel is not null) SizePanel.Visibility = showSize ? Visibility.Visible : Visibility.Collapsed;
        if (LetterPanel is not null) LetterPanel.Visibility = FsPanel.Visibility = VolumePanel.Visibility = showNewVolumeFields ? Visibility.Visible : Visibility.Collapsed;
        LetterBox.IsEnabled = FsBox.IsEnabled = VolumeBox.IsEnabled = showNewVolumeFields;
        SizeBox.IsEnabled = showSize;
        TargetLabel.Text = L.T(create ? "選擇來源分割區或未配置空間" : ExpandRadio.IsChecked == true ? "選擇要擴大的分割區" : "選擇資料槽");
        TargetBox.Items.Clear();
        if (_snapshot is null || !HasProbe) { LimitText.Text = ""; InvalidatePreview(); return; }
        var targets = PartitionRules.VisibleTargets(_snapshot, mode, SystemDrive());
        foreach (var target in targets)
        {
            var item = new ComboBoxItem
            {
                Content = PartitionRules.TargetDisplayText(_snapshot, target, mode, SystemDrive(), L.T),
                Tag = new Target(target.DiskNumber, target.IsFree ? 0 : target.PartitionNumber, target.Offset, target.Name),
                IsEnabled = target.IsSelectable
            };
            TargetBox.Items.Add(item);
        }
        var choice = PartitionRules.PreferredTarget(targets, preferred?.Disk, preferred?.Offset, deleted);
        TargetBox.SelectedItem = TargetBox.Items.OfType<ComboBoxItem>().FirstOrDefault(x => x.Tag is Target t && t.Disk == choice?.DiskNumber && t.Offset == choice?.Offset);
        LetterBox.Items.Clear();
        foreach (var letter in PartitionRules.AvailableLetters(_snapshot)) LetterBox.Items.Add(letter);
        if (LetterBox.Items.Count > 0) LetterBox.SelectedIndex = 0;
        UpdateLimit(); InvalidatePreview();
    }
    private void UpdateLimit()
    {
        if (_snapshot is null || TargetBox.SelectedItem is not ComboBoxItem { Tag: Target t }) { LimitText.Text = ""; return; }
        var req = new OperationRequest(ActionMode(), t.Disk, t.Partition, ActionMode() is Operation.Delete or Operation.Format ? 0 : PartitionRules.MiB, t.Offset,
            FsBox.SelectedIndex == 1 ? FileSystemKind.ExFat : FileSystemKind.Ntfs, VolumeBox.Text ?? "", LetterBox.SelectedItem is char c ? c : null);
        var result = PartitionRules.Check(_snapshot, req, SystemDrive());
        if (req.Kind == Operation.Expand && !result.Allowed && result.Reason.StartsWith("右側是 Windows 復原分割區"))
        {
            var allowed = RecoveryRebuild.TryGeometry(_snapshot, req, SystemDrive(), out _, out var reason, out var max);
            LimitText.Text = allowed || max > 0 ? $"{L.T("可用上限")}: {max / (decimal)PartitionRules.GiB:F1} GiB" : L.T(reason);
        }
        else LimitText.Text = req.Kind is Operation.Delete or Operation.Format ? L.T(result.Reason) : result.Allowed || result.MaxBytes > 0 ? $"{L.T("可用上限")}: {result.MaxBytes / (double)PartitionRules.GiB:F1} GiB" : L.T(result.Reason);
    }
    internal static char? SystemDrive() => Path.GetPathRoot(Environment.SystemDirectory) is { Length: > 0 } root && char.IsAsciiLetter(root[0])
        ? char.ToUpperInvariant(root[0]) : null;
    private Operation ActionMode() => CreateRadio.IsChecked == true ? Operation.Create : ExpandRadio.IsChecked == true ? Operation.Expand : DeleteRadio.IsChecked == true ? Operation.Delete : Operation.Format;
    private void InvalidatePreview()
    {
        _preview = null;
        if (ExecuteButton is not null)
        {
            ExecuteButton.IsEnabled = false;
            ExecuteButton.Content = PartitionRules.ActionButtonText(ActionMode(), translate: L.T);
            ExecuteButton.Width = double.NaN;
        }
        BeforeBar?.Children.Clear();
        AfterBar?.Children.Clear();
        if (AdviceText is not null) AdviceText.Text = "";
        _rightToDelete = null;
        if (DeleteRightButton is not null) DeleteRightButton.Visibility = Visibility.Collapsed;
    }
    private void ModeChanged(object sender, RoutedEventArgs e) { if (TargetBox is not null) RebuildTargets(); }
    private void TargetChanged(object sender, SelectionChangedEventArgs e) { if (LimitText is not null) { UpdateLimit(); InvalidatePreview(); } }
    private void InputChanged(object sender, EventArgs e) { if (LimitText is not null) { UpdateLimit(); InvalidatePreview(); } }
    private void ConfirmChanged(object sender, RoutedEventArgs e) => UpdateExecute();
    private void UpdateExecute()
    {
        if (ExecuteButton is null) return;
        ExecuteButton.IsEnabled = !Busy && HasProbe && _pending?.Pending is null && _preview is not null && BackupBox.IsChecked == true;
    }
    private void PreviewClicked(object sender, RoutedEventArgs e)
    {
        InvalidatePreview(); if (Busy || !HasProbe || _pending?.Pending is not null || _snapshot is null || TargetBox.SelectedItem is not ComboBoxItem { Tag: Target t }) return;
        var mode = ActionMode();
        if (mode is Operation.Create or Operation.Expand && (!decimal.TryParse(SizeBox.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out var gib) || gib <= 0 || gib > 100000 || gib * PartitionRules.GiB % PartitionRules.MiB != 0))
        { AdviceText.Text = L.T("請輸入正整數 MiB 的 GiB 大小。"); return; }
        decimal.TryParse(SizeBox.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out var sizeGiB);
        var req = new OperationRequest(mode, t.Disk, t.Partition, mode is Operation.Delete or Operation.Format ? 0 : (ulong)(sizeGiB * PartitionRules.GiB), t.Offset,
            FsBox.SelectedIndex == 1 ? FileSystemKind.ExFat : FileSystemKind.Ntfs, VolumeBox.Text ?? "", LetterBox.SelectedItem is char c ? c : null);
        var result = PartitionRules.Check(_snapshot, req, SystemDrive());
        var recoveryReason = result.Reason;
        var rebuild = mode == Operation.Expand && !result.Allowed && result.Reason.StartsWith("右側是 Windows 復原分割區") &&
            RecoveryRebuild.TryGeometry(_snapshot, req, SystemDrive(), out _, out recoveryReason);
        AdviceText.Text = rebuild ? L.T("將暫時停用並重建 Windows 復原分割區，然後擴大目標槽。") : L.T(recoveryReason);
        if (mode == Operation.Expand && !result.Allowed && result.Reason.StartsWith("右側是 ")) ShowRightPartitionOptions(t);
        if (!result.Allowed && !rebuild) { SetStatus(recoveryReason); return; }
        _preview = mode == Operation.Create && t.Partition == 0 ? req with { Offset = result.TargetOffset } : req with { RebuildRecovery = rebuild };
        DrawBar(BeforeBar, _snapshot, t.Disk, null, false); DrawBar(AfterBar, _snapshot, t.Disk, _preview, true);
        var source = _snapshot.Partitions.SingleOrDefault(x => x.DiskNumber == t.Disk && x.Number == t.Partition);
        ExecuteButton.Content = rebuild ? L.T("重建復原分割區並擴大") : PartitionRules.ActionButtonText(mode, _preview, source, L.T);
        ExecuteButton.Content = Shield((string)ExecuteButton.Content);
        ExecuteButton.Width = double.NaN;
        SetStatus("請先備份，核對調整前後配置，再確認執行。"); UpdateExecute();
    }
    private static readonly Brush UnreadableStripeBrush = CreateUnreadableStripeBrush();
    private static Brush CreateUnreadableStripeBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(12, 12),
            MappingMode = BrushMappingMode.Absolute,
            SpreadMethod = GradientSpreadMethod.Repeat
        };
        var dark = Color.FromRgb(0x6E, 0x77, 0x81);
        var light = Color.FromRgb(0x95, 0x9E, 0xA8);
        brush.GradientStops.Add(new GradientStop(dark, 0.0));
        brush.GradientStops.Add(new GradientStop(dark, 0.5));
        brush.GradientStops.Add(new GradientStop(light, 0.5));
        brush.GradientStops.Add(new GradientStop(light, 1.0));
        brush.Freeze();
        return brush;
    }
    private static void DrawBar(Panel host, StorageSnapshot s, int diskNumber, OperationRequest? req, bool after)
    {
        var row = new Canvas { Width = 780, Height = 42 };
        foreach (var placement in PartitionRules.LayoutPositions(s, diskNumber, 780, after ? req : null, SystemDrive()))
        {
            var segment = placement.Segment;
            if (segment.Size == 0 || segment.IsFree && !PartitionRules.IsVisibleFreeSpace(segment.Size)) continue;
            var container = placement.InsideContainer;
            var width = placement.Width;
            var background = segment.IsContainer ? Brushes.Transparent : segment.IsUnreadable ? UnreadableStripeBrush : segment.IsFree ? Brushes.Gray : segment.IsProtected ? Brushes.SlateGray : Brushes.SteelBlue;
            var labelText = segment.IsUnreadable ? L.T(segment.Name) : $"{L.T(segment.Name)} {segment.Size / (double)PartitionRules.GiB:F1}G";
            var block = new Border { Width = width, Height = container ? 28 : 42, Background = background,
                BorderBrush = segment.IsContainer ? Brushes.DarkSlateBlue : Brushes.White, BorderThickness = segment.IsContainer ? new(2) : new(1),
                Child = segment.IsContainer ? null : new TextBlock { Text = labelText, Foreground = Brushes.White,
                    Margin = new(4, container ? 5 : 11, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis } };
            if (s.Partitions.FirstOrDefault(p => p.DiskNumber == diskNumber && p.Offset == segment.Offset && p.Size == segment.Size) is
                { Label.Length: > 0 } partition)
                block.ToolTip = partition.Label;
            Canvas.SetLeft(block, placement.X);
            Canvas.SetTop(block, container ? 7 : 0);
            Panel.SetZIndex(block, segment.IsContainer ? 2 : 1);
            row.Children.Add(block);
        }
        host.Children.Add(new Viewbox { Child = row, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left });
    }
    private void ShowRightPartitionOptions(Target t)
    {
        if (_snapshot is null) return;
        var left = _snapshot.Partitions.SingleOrDefault(p => p.DiskNumber == t.Disk && p.Number == t.Partition);
        if (left is null) return;
        var right = _snapshot.Partitions.SingleOrDefault(p => p.DiskNumber == t.Disk && p.Offset == left.Offset + left.Size);
        if (right is null || PartitionRules.IsProtectedForDestruction(right, SystemDrive()) || !right.Letter.HasValue) return;
        _rightToDelete = right;
        var leftName = $"{left.Letter} {L.T("槽")}";
        var rightName = $"{right.Letter} {L.T("槽")}";
        AdviceText.Text = L.F("要把空間併入 {0}，必須先刪除 {1}。刪除後，{1} 內所有檔案將永久清除，無法恢復或復原。", leftName, rightName) + "\n" + L.F("請先備份 {0} 的資料，再決定是否刪除。", rightName);
        DeleteRightButton.Content = Shield(L.F("刪除 {0} 槽", right.Letter));
        DeleteRightButton.Visibility = Visibility.Visible;
        DeleteRightButton.IsEnabled = !Busy;
    }
    private async void RefreshClicked(object sender, RoutedEventArgs e) => await Refresh();

    private async void ScanClicked(object sender, RoutedEventArgs e)
    {
        if (Busy) return;
        InvalidateScan();
        UpdateView();
        await RunWorker(WorkerTask.Probe);
    }

    private async void ExecuteClicked(object sender, RoutedEventArgs e)
    {
        if (_preview is { } request && BackupBox.IsChecked == true) await Perform(request);
    }

    private async void DeleteRightClicked(object sender, RoutedEventArgs e)
    {
        if (_rightToDelete is { } p) await Perform(new(Operation.Delete, p.DiskNumber, p.Number, 0));
    }

    private async Task Perform(OperationRequest request)
    {
        if (Busy || !HasProbe || _snapshot is null || _pending?.Pending is not null) { UpdateView(); return; }
        var disk = _snapshot.Disks.Single(d => d.Number == request.DiskNumber);
        var part = _snapshot.Partitions.SingleOrDefault(p => p.DiskNumber == disk.Number && p.Number == request.SourcePartition);
        if (request.Kind is Operation.Delete or Operation.Format)
        {
            if (new ActionDialog(request, part) { Owner = this }.ShowDialog() != true) return;
            if (!HasProbe) { UpdateView(); return; }
        }
        var kind = request.RebuildRecovery ? "recovery-rebuild" : request.Kind.ToString().ToLowerInvariant();
        var parameters = new OperationParams(kind, request.Bytes, request.SourcePartition == 0 ? request.Offset : 0,
            request.Kind is Operation.Create or Operation.Format ? request.FileSystem == FileSystemKind.ExFat ? "exFAT" : "NTFS" : null,
            request.Kind == Operation.Create ? request.Label : null, request.Kind == Operation.Create ? request.Letter?.ToString() : null);
        await RunWorker(WorkerTask.Execute, Disk(disk), part is null ? null : Partition(part), parameters);
    }

    private async void MergeClicked(object sender, RoutedEventArgs e)
    {
        if (Busy || !HasProbe || _snapshot is null || _pending?.Pending is not null) { UpdateView(); return; }
        var dialog = new MergeWindow(this, _snapshot);
        if (dialog.ShowDialog() != true || dialog.Selection is not { } selection) return;
        if (!HasProbe) { UpdateView(); return; }
        var disk = _snapshot.Disks.Single(d => d.Number == selection.Target.DiskNumber);
        await RunWorker(WorkerTask.Execute, Disk(disk), Partition(selection.Target), merge: selection.Intent);
    }

    private async void ResumeClicked(object sender, RoutedEventArgs e) => await RunWorker(WorkerTask.Resume, mode: "continue");
    private async void AbandonClicked(object sender, RoutedEventArgs e) => await RunWorker(WorkerTask.Abandon);
    private async void RestoreClicked(object sender, RoutedEventArgs e)
    {
        if (_pending?.Pending == PendingSummary.Create) await RunWorker(WorkerTask.Resume, mode: "restore-original");
        else await RunWorker(WorkerTask.RetryWinRe);
    }

    private async void RepairClicked(object sender, RoutedEventArgs e)
    {
        if (_repairTarget is { } target)
            await RunWorker(target.System ? WorkerTask.ScheduleChkdsk : WorkerTask.Repair, target.Disk, target.Partition);
    }

    private async Task RunWorker(WorkerTask task, DiskAnchor? disk = null, PartitionAnchor? target = null,
        OperationParams? parameters = null, MergeIntent? merge = null, string? mode = null)
    {
        if (Busy) return;
        _running = true;
        ReadPending();
        UpdateControls();
        RenderAllDisks();
        SetStatus("正在管理員視窗中執行…");
        WorkerResult? result = null;
        var fallback = "無法啟動管理員工作。請確認程式檔案完整，再重試。";
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            var (exit, reply) = await _launcher.Run(task, new WindowInteropHelper(this).Handle, disk, target, parameters, merge, mode);
            result = reply;
            Log($"{WorkerTasks.Name(task)}: exit={(int)exit}, result={reply?.MessageCode ?? "unavailable"}");
            fallback = ExitMessage(exit, task);
            if (task == WorkerTask.Probe && HasProbe)
            {
                _probeTime = DateTimeOffset.Now;
                _probeExpiry.Stop();
                _probeExpiry.Start();
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log($"{WorkerTasks.Name(task)}: {ex.Message}");
        }
        finally
        {
            _running = false;
            if (WorkerTasks.Writes(task))
            {
                InvalidateScan();
                BackupBox.IsChecked = false;
                await Refresh(showReading: false);
            }
            else ReadPending();
            if (result?.Pending is not null || result?.MessageCode is "probe-ok" or "done" or "no-pending")
                _pending = StatusBeacon.Document(result?.Pending, "", DateTimeOffset.Now);
            UpdateView();
        }

        var checks = result?.Checks ?? [];
        foreach (var scan in checks) Log($"Scan disk={scan.Disk} partition={scan.Partition}: {scan.Message}");
        SetStatus([result?.Message ?? fallback, .. checks.Select(L.ScanMessage)]);
        if (WorkerTasks.Writes(task)) ShowRepairOption(checks, result?.Snapshot);
    }

    private static string ExitMessage(WorkerExit exit, WorkerTask task) => exit switch
    {
        WorkerExit.Success when task == WorkerTask.Probe => "完整掃描未傳回磁碟資料，請重試。",
        WorkerExit.Success => "操作已完成。",
        WorkerExit.Cancelled => "已取消，磁碟沒有變更。",
        WorkerExit.BadArguments => "操作設定無效，請核對後重試。",
        WorkerExit.AlreadyRunning => "PartitionTW 已經在執行另一項磁碟工作，請等它完成。",
        WorkerExit.PendingSaved => "操作尚未完成，已保留續做紀錄。",
        WorkerExit.StateUnsafe => "暫存與續做資料夾無法使用，已停止磁碟操作。",
        _ => "操作已停止。請核對磁碟配置或匯出紀錄。"
    };

    private void ShowRepairOption(IReadOnlyList<ScanResult> checks, StorageSnapshot? snapshot)
    {
        _repairTarget = null;
        if (snapshot is not null && checks.FirstOrDefault(x => x.HasErrors && x.Letter.HasValue) is { } scan &&
            snapshot.Disks.SingleOrDefault(d => d.Number == scan.Disk) is { } disk &&
            snapshot.Partitions.SingleOrDefault(p => p.DiskNumber == disk.Number && p.Number == scan.Partition && p.Letter == scan.Letter) is { } part)
        {
            if (part.OtherWindows && part.Letter != SystemDrive())
                SetStatus([.. _statusLines, "下次進入該系統時會自動修復；請在該系統處理。 "]);
            else _repairTarget = (Disk(disk), Partition(part), part.Letter == SystemDrive());
        }
        RenderRepair();
    }

    private void RenderRepair()
    {
        RepairButton.Visibility = _repairTarget is null ? Visibility.Collapsed : Visibility.Visible;
        RepairButton.Content = Shield(L.T(_repairTarget?.System == true ? "安排下次開機修復" : "立即離線修復"));
    }

    private static DiskAnchor Disk(DiskInfo disk) => new(disk.Number, disk.GptDiskId, disk.Identity);
    private static PartitionAnchor Partition(PartitionInfo part) => new(part.Number, part.Offset, part.Size, part.PartitionGuid);

    internal static UIElement Shield(string label)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = System.Drawing.SystemIcons.Shield;
        var source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromWidthAndHeight(16, 16));
        content.Children.Add(new Image { Source = source, Width = 16, Height = 16, Margin = new(0, 0, 6, 0) });
        content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        System.Windows.Automation.AutomationProperties.SetName(content, label);
        return content;
    }

    private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_running) e.Cancel = true;
        else { _probeExpiry.Stop(); _readCancellation?.Cancel(); }
    }

    private void SiteClicked(object sender, RoutedEventArgs e) => OpenLink("https://keelungit.com/partition-tw/");
    private static void OpenLink(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    private void DiskCheckStoreClicked(object sender, RoutedEventArgs e) => OpenLink(ActionDialog.StoreUrl);
    private void DiskCheckWebClicked(object sender, RoutedEventArgs e) => OpenLink(ActionDialog.WebUrl);

    private const string PreferencesKey = @"Software\PartitionTW";

    private void ShowIntro()
    {
        var seen = false;
        try { seen = Registry.GetValue($@"HKEY_CURRENT_USER\{PreferencesKey}", "IntroSeen", 0) is 1; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        IntroPanel.Visibility = seen ? Visibility.Collapsed : Visibility.Visible;
        IntroText.Text = L.T("調整前建議先確認硬碟健康。可以免費下載 DiskCheck TW 掃描硬碟健康狀態，硬碟有異常時請先備份，不要調整分割區。");
        IntroStoreButton.Content = L.T("微軟 Store"); IntroWebButton.Content = L.T("官方網站"); IntroDismissButton.Content = L.T("了解");
    }

    private void IntroDismissClicked(object sender, RoutedEventArgs e)
    {
        try { Registry.SetValue($@"HKEY_CURRENT_USER\{PreferencesKey}", "IntroSeen", 1); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Log(ex.Message); }
        IntroPanel.Visibility = Visibility.Collapsed;
    }

    private void ExportClicked(object sender, RoutedEventArgs e)
    {
        var summary = "";
        try
        {
            using var file = File.Open(StatusPath(StatusBeacon.SummaryFileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            file.Seek(Math.Max(0, file.Length - 64 * 1024), SeekOrigin.Begin);
            using var reader = new StreamReader(file);
            if (file.Position > 0) reader.ReadLine();
            summary = reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (_log.Count == 0 && summary.Length == 0) { SetStatus("目前沒有紀錄。"); return; }
        var dialog = new SaveFileDialog { FileName = "PartitionTW-session.log", Filter = "Log (*.log)|*.log" };
        try
        {
            if (dialog.ShowDialog(this) == true)
                File.WriteAllText(dialog.FileName, summary + string.Join(Environment.NewLine, _log) + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SetStatus("無法儲存紀錄，請選擇可以寫入的資料夾。"); }
    }

    private void LanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        var hadPreview = _preview is not null || !string.IsNullOrEmpty(AdviceText.Text);
        L.English = LanguageBox.SelectedIndex == 1;
        Title = TitleText.Text = L.T("PartitionTW 磁區調整");
        RefreshButton.Content = L.T("重新整理"); ExportButton.Content = L.T("匯出紀錄"); SiteButton.Content = L.T("官方網站");
        ScanButton.Content = Shield(L.T("完整掃描（系統管理員）"));
        MergeButton.Content = L.T("合併未配置空間");
        PendingTitle.Text = L.T("未完成操作");
        AbandonButton.Content = Shield(L.T("放棄紀錄（管理員）"));
        CancelReadButton.Content = L.T("取消讀取");
        DisksLabel.Text = L.T("磁碟配置"); ActionLabel.Text = L.T("選擇操作");
        CreateRadio.Content = L.T("切出新槽"); ExpandRadio.Content = L.T("合併／擴大"); DeleteRadio.Content = L.T("刪除分割區"); FormatRadio.Content = L.T("格式化資料槽");
        SizeLabel.Text = L.T("大小 (GiB)"); LetterLabel.Text = L.T("新槽代號"); FsLabel.Text = L.T("檔案系統"); VolumeLabel.Text = L.T("標籤");
        if (VolumeBox.Text is "新磁碟區" or "New volume") VolumeBox.Text = L.T("新磁碟區");
        PreviewButton.Content = L.T("顯示調整前／調整後"); BeforeLabel.Text = L.T("調整前"); AfterLabel.Text = L.T("調整後");
        BackupBox.Content = L.T("我已備份");
        ShowIntro();
        RenderRepair();
        UpdateView();
        SetStatus(_statusLines);
        if (hadPreview && !Busy) PreviewClicked(sender, e);
    }
}
