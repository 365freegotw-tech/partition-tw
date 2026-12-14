using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PartitionTW.App.Storage;
using PartitionTW.Core;
using Microsoft.Win32;

namespace PartitionTW.App;
public partial class MainWindow : Window
{
    private readonly WindowsStorageProvider _provider = new();
    private readonly PendingCreateStateStore _pendingStore = new(AppState.Root);
    private readonly PendingRecoveryStateStore _recoveryStore = new(AppState.Root);
    private readonly PendingMergeStateStore _mergeStore = new(AppState.Root);
    private StorageSnapshot? _snapshot;
    private OperationRequest? _preview;
    private PartitionInfo? _rightToDelete;
    private (char Letter, bool System)? _repairTarget;
    private bool _running;
    private bool _reading;
    private CancellationTokenSource? _readCancellation;
    private readonly object _logLock = new();
    private string[] _statusLines = ["請先選擇操作並預覽。"];
    private string? _readError;
    private string? _stateError = AppState.Prepare();
    private sealed record Target(int Disk, int Partition, ulong Offset, string Name);
    public MainWindow()
    {
        InitializeComponent();
        _provider.ReadLog = Log;
        var area = SystemParameters.WorkArea;
        Width = Math.Min(1050, area.Width);
        Height = Math.Min(830, area.Height);
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
        Loaded += async (_, _) =>
        {
            var notices = AppState.TakeNotices().ToList();
            foreach (var notice in notices) Log(notice);
            if (_stateError is not null) Log($"STATE {_stateError}");
            if (AppState.LegacyUserStateExists())
            {
                Log("LEGACY per-user resume file ignored");
                notices.Add("舊版留下的未完成操作紀錄存放在一般帳號可修改的位置，基於安全不會自動續做。請重新整理並確認磁碟狀態後再操作。");
            }
            ShowIntro(); ShowPending();
            if (_stateError is null && Load(_mergeStore.Load) is null) await Refresh();
            if (_stateError is null && notices.Count > 0) SetStatus([.. _statusLines, .. notices]);
        };
    }
    private void SetStatus(params string[] lines)
    {
        _readError = null;
        _statusLines = lines;
        RenderStatus();
    }
    private void RenderStatus() => StatusText.Text = _readError is null
        ? string.Join("\n", _statusLines.Select(L.T))
        : $"{L.T("讀取磁碟配置失敗。請匯出紀錄並確認 Windows Storage 服務。")} {_readError}";
    private void Log(string message) { lock (_logLock) AppState.Log(message); }
    // Resume records come only from the administrator-only state directory. If its security
    // check fails, every disk operation stays disabled and the reason is shown.
    private T? Load<T>(Func<T?> load) where T : class
    {
        if (_stateError is not null) return null;
        try { return load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            _stateError = ex is StateSecurityException ? ex.Message : "暫存與續做資料夾無法使用，已停止磁碟操作。";
            Log($"STATE {ex.Message}");
            return null;
        }
    }
    private PendingCreate? ShowPending()
    {
        var pending = Load(_pendingStore.Load);
        var recovery = Load(_recoveryStore.Load);
        var merge = Load(_mergeStore.Load);
        PendingPanel.Visibility = pending is null && recovery is null && merge is null ? Visibility.Collapsed : Visibility.Visible;
        RestoreButton.Visibility = merge is null ? Visibility.Visible : Visibility.Collapsed;
        if (merge is not null)
        {
            PendingText.Text = $"合併停在步驟 {merge.StepIndex + 1}/{merge.Plan.Steps.Count}。{merge.Failure} 請先確認已備份，再按繼續。";
            ResumeButton.Content = "繼續合併";
            SetStatus("有未完成的合併操作，請先續做。");
        }
        if (recovery is not null)
        {
            PendingText.Text = L.F("復原分割區重建停在 {0}。WinRE 可能暫存在 C 槽；可繼續重建，或先重新啟用復原環境。", recovery.Stage) +
                (recovery.Failure is null ? "" : "\n" + L.T(recovery.Failure));
            ResumeButton.Content = L.T("繼續重建復原分割區");
            RestoreButton.Content = L.T("重新啟用復原環境");
            SetStatus("有未完成操作；請先處理上方的選項。");
        }
        if (pending is not null)
        {
            var letter = pending.SourceLetter?.ToString() ?? $"#{pending.Request.SourcePartition}";
            PendingText.Text = L.F(pending.Stage switch
            {
                "ShrinkStarted" => "{0} 槽的壓縮結果尚待確認（預定 {1:F1} GiB）。請先重新驗證，再選擇處理方式。",
                "Shrunk" => "{0} 槽已壓縮出 {1:F1} GiB 未配置空間，新槽尚未建立。資料未受影響。重新驗證磁碟狀態後，請選擇繼續建立或把空間併回原槽。",
                _ => "{0} 槽已壓縮 {1:F1} GiB，但新槽的完成狀態尚待確認。原槽資料未受影響。請重新驗證後選擇處理方式。"
            },
                letter, pending.Request.Bytes / (double)PartitionRules.GiB);
            SetStatus("有未完成操作；請先處理上方的選項。");
        }
        if (_stateError is not null) SetStatus(_stateError);
        PreviewButton.IsEnabled = TargetBox.IsEnabled = _stateError is null && pending is null && recovery is null && merge is null && _snapshot is not null && !_reading && !_running;
        MergeButton.IsEnabled = _stateError is null && merge is null && pending is null && recovery is null && _snapshot is not null && !_running && !_reading;
        UpdateExecute();
        return pending;
    }
    private async Task Refresh()
    {
        if (_running || _reading) return;
        _reading = true;
        _readCancellation = new CancellationTokenSource();
        InvalidatePreview();
        RefreshButton.IsEnabled = PreviewButton.IsEnabled = TargetBox.IsEnabled = false;
        CancelReadButton.Visibility = Visibility.Visible;
        SetStatus("讀取磁碟配置中…");
        try
        {
            var snapshot = await _provider.ReadAsync(step => Dispatcher.BeginInvoke(() => { if (_reading) SetStatus(step); }), _readCancellation.Token);
            _snapshot = snapshot;
            foreach (var p in _snapshot.Partitions.Where(x => !string.IsNullOrWhiteSpace(x.DirtyError)))
                Log($"DIRTY PROBE disk={p.DiskNumber} partition={p.Number} letter={p.Letter}: {p.DirtyError}");
            _preview = null;
            BackupBox.IsChecked = false;
            _reading = false;
            RebuildTargets(); RenderAllDisks(); SetStatus("請先選擇操作並預覽。");
        }
        catch (OperationCanceledException)
        {
            _snapshot = null; TargetBox.Items.Clear(); LetterBox.Items.Clear(); DiskBars.Children.Clear();
            SetStatus("讀取已取消；請重新整理後再操作。"); Log("READ canceled by user");
        }
        catch (Exception ex)
        {
            _snapshot = null; InvalidatePreview(); TargetBox.Items.Clear(); LetterBox.Items.Clear(); DiskBars.Children.Clear();
            _readError = ex.Message; RenderStatus(); Log($"Read failed: {ex.Message}");
        }
        finally
        {
            _reading = false;
            _readCancellation?.Dispose(); _readCancellation = null;
            RefreshButton.IsEnabled = true;
            PreviewButton.IsEnabled = TargetBox.IsEnabled = _snapshot is not null && _stateError is null;
            CancelReadButton.Visibility = Visibility.Collapsed;
            RenderAllDisks();
            ShowPending();
        }
    }
    private void CancelReadClicked(object sender, RoutedEventArgs e) => _readCancellation?.Cancel();
    private void RenderAllDisks()
    {
        DiskBars.Children.Clear(); if (_snapshot is null) return;
        foreach (var d in _snapshot.Disks)
        {
            var heading = new WrapPanel { Margin = new(0, 8, 0, 5) };
            heading.Children.Add(new TextBlock { Text = $"{L.T("磁碟")} {d.Number} · {d.Size / (double)PartitionRules.GiB:F1} GiB · {d.Style}{(d.ProbeError is null ? "" : " · " + L.T("無法確認") + "：" + d.ProbeError)}", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            var retry = new Button { Content = L.T("重新讀取這顆磁碟"), Padding = new(8, 3, 8, 3), Margin = new(10, 0, 0, 0), Tag = d.Number, IsEnabled = PartitionRules.CanRetryDisk(d, _running) };
            retry.Click += async (_, _) => await RefreshDisk((int)retry.Tag);
            heading.Children.Add(retry);
            DiskBars.Children.Add(heading);
            DrawBar(DiskBars, _snapshot, d.Number, null, false);
            foreach (var extended in _snapshot.Partitions.Where(p => p.DiskNumber == d.Number && PartitionRules.IsExtended(p)))
                DiskBars.Children.Add(new TextBlock { Text = $"{L.T("延伸分割區")} {extended.Size / (double)PartitionRules.GiB:F1} GiB · {L.T("延伸分割區內的未配置空間暫不支援操作。")}", Foreground = Brushes.DarkSlateGray, Margin = new(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap });
        }
    }
    private static StorageSnapshot ReplaceDisk(StorageSnapshot previous, StorageSnapshot fresh, int disk, bool refreshLetters = true) => new(
        previous.Disks.Where(x => x.Number != disk).Concat(fresh.Disks.Where(x => x.Number == disk)).OrderBy(x => x.Number).ToArray(),
        [.. previous.Partitions.Where(x => x.DiskNumber != disk), .. fresh.Partitions.Where(x => x.DiskNumber == disk)],
        refreshLetters ? fresh.UsedLetters : previous.UsedLetters,
        refreshLetters ? fresh.UsedLettersKnown : previous.UsedLettersKnown);
    private async Task<string?> RefreshAfterWrite(int disk)
    {
        try
        {
            var fresh = await _provider.ReadDiskAsync(disk);
            _snapshot = ReplaceDisk(_snapshot!, fresh, disk);
            if (fresh.Disks.SingleOrDefault(x => x.Number == disk) is not { ProbeError: null })
                return L.F("Disk {0} 自動重讀失敗，請按重新讀取這顆磁碟。", disk);
            return null;
        }
        catch (Exception ex)
        {
            Log($"READ DISK {disk} after write failed {ex.Message}");
            _snapshot = _snapshot! with { Disks = _snapshot.Disks.Select(x => x.Number == disk ? x with { ProbeError = ex.Message } : x).ToArray() };
            return L.F("Disk {0} 自動重讀失敗，請按重新讀取這顆磁碟。", disk);
        }
    }
    private async Task RefreshDisk(int disk)
    {
        if (_snapshot is null || _reading || _running) return;
        _reading = true;
        InvalidatePreview();
        try
        {
            SetStatus($"正在讀取 Disk {disk}…");
            var target = await _provider.ReadDiskAsync(disk, step => Dispatcher.BeginInvoke(() => SetStatus(step)));
            _snapshot = ReplaceDisk(_snapshot, target, disk);
            RebuildTargets();
            SetStatus($"Disk {disk} 已重新讀取。");
        }
        catch (Exception ex) { Log($"READ DISK {disk} failed {ex.Message}"); SetStatus($"Disk {disk} 讀取失敗：{ex.Message}"); }
        finally { _reading = false; RenderAllDisks(); ShowPending(); }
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
        if (_snapshot is null) { InvalidatePreview(); return; }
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
    private static char? SystemDrive() => AppState.SystemDrive;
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
        if (RepairButton is not null) RepairButton.Visibility = Visibility.Collapsed;
        _repairTarget = null;
        if (!_running && !_reading && _readError is null && StatusText is not null)
            SetStatus("請先選擇操作並預覽。");
    }
    private void ModeChanged(object sender, RoutedEventArgs e) { if (TargetBox is not null) RebuildTargets(); }
    private void TargetChanged(object sender, SelectionChangedEventArgs e) { if (LimitText is not null) { UpdateLimit(); InvalidatePreview(); } }
    private void InputChanged(object sender, EventArgs e) { if (LimitText is not null) { UpdateLimit(); InvalidatePreview(); } }
    private void ConfirmChanged(object sender, RoutedEventArgs e) => UpdateExecute();
    private void UpdateExecute()
    {
        if (ExecuteButton is null) return;
        ExecuteButton.IsEnabled = !_running && _stateError is null && _preview is not null && BackupBox.IsChecked == true &&
            Load(_pendingStore.Load) is null && Load(_recoveryStore.Load) is null && Load(_mergeStore.Load) is null;
    }
    private void PreviewClicked(object sender, RoutedEventArgs e)
    {
        InvalidatePreview(); if (_snapshot is null || TargetBox.SelectedItem is not ComboBoxItem { Tag: Target t }) return;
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
            Canvas.SetLeft(block, placement.X);
            Canvas.SetTop(block, container ? 7 : 0);
            Panel.SetZIndex(block, segment.IsContainer ? 2 : 1);
            row.Children.Add(block);
        }
        host.Children.Add(row);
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
        DeleteRightButton.Content = L.F("刪除 {0} 槽", right.Letter);
        DeleteRightButton.Visibility = Visibility.Visible;
    }
    private async void RefreshClicked(object sender, RoutedEventArgs e) => await Refresh();
    private async void ExecuteClicked(object sender, RoutedEventArgs e)
    {
        if (_preview is null || _snapshot is null || _running) return;
        await Perform(_preview);
    }
    private async void DeleteRightClicked(object sender, RoutedEventArgs e)
    {
        if (_rightToDelete is null || _running) return;
        await Perform(new(Operation.Delete, _rightToDelete.DiskNumber, _rightToDelete.Number, 0));
    }
    private async void ResumeClicked(object sender, RoutedEventArgs e)
    {
        if (Load(_mergeStore.Load) is not null) await ResumeMerge();
        else if (Load(_recoveryStore.Load) is not null) await RecoverRecovery(false);
        else await RecoverPending(false);
    }
    private async Task ResumeMerge()
    {
        var pending = Load(_mergeStore.Load);
        if (pending is null || _running) return;
        if (new PromptWindow(this, "將核對磁碟識別與已完成區塊後續做。請確認已備份。", "繼續合併").ShowDialog() != true) return;
        _running = true; ShowPending();
        try
        {
            var result = await Task.Run(() => new MergeRunner(_provider, _provider, new WindowsMergeDevice(), _mergeStore,
                AppState.Root, SystemDrive()).Continue(pending, step => Dispatcher.Invoke(() => { SetStatus(step); Log(step); })));
            SetStatus(result.Message);
            if (result.Succeeded) _snapshot = result.Current;
        }
        catch (Exception ex) { SetStatus(ex.Message); Log($"MERGE RESUME ERROR {ex.Message}"); }
        finally { _running = false; ShowPending(); RenderAllDisks(); if (Load(_mergeStore.Load) is null) await Refresh(); }
    }
    private async void MergeClicked(object sender, RoutedEventArgs e)
    {
        if (_snapshot is null || _running || _reading || Load(_mergeStore.Load) is not null) return;
        new MergeWindow(this, _snapshot, _provider).ShowDialog();
        await RefreshDiskIfAvailable();
    }
    private async Task RefreshDiskIfAvailable()
    {
        if (Load(_mergeStore.Load) is null) await Refresh();
        else ShowPending();
    }
    private async void RestoreClicked(object sender, RoutedEventArgs e)
    {
        if (Load(_recoveryStore.Load) is not null) await RecoverRecovery(true);
        else await RecoverPending(true);
    }
    private async Task RecoverRecovery(bool enableOnly)
    {
        var pending = Load(_recoveryStore.Load);
        if (pending is null || _running || _reading) return;
        var action = L.T(enableOnly ? "重新啟用復原環境" : "繼續重建復原分割區");
        if (new PromptWindow(this, L.T("系統會重新核對磁碟與 WinRE 狀態。請確認已備份並選擇動作。"), action).ShowDialog() != true) return;
        _running = true;
        ResumeButton.IsEnabled = RestoreButton.IsEnabled = RefreshButton.IsEnabled = PreviewButton.IsEnabled = ExecuteButton.IsEnabled = false;
        RenderAllDisks();
        Log($"RECOVERY RESUME stage={pending.Stage} enableOnly={enableOnly}");
        try
        {
            var result = await Task.Run(() => new RecoveryRebuildRunner(_provider, _provider, _recoveryStore, SystemDrive(), _provider)
                .Continue(pending, enableOnly, step => Dispatcher.Invoke(() => { SetStatus(step); Log(step); })));
            Log($"RECOVERY END success={result.Succeeded} incomplete={result.Incomplete} {result.Message}");
            if (result.Current.Disks.Count > 0)
                _snapshot = _snapshot is null ? result.Current : ReplaceDisk(_snapshot, result.Current, pending.Plan.Request.DiskNumber, refreshLetters: false);
            var refreshError = result.Succeeded ? await RefreshAfterWrite(pending.Plan.Request.DiskNumber) : null;
            if (_snapshot is not null) { RenderAllDisks(); RebuildTargets(new(pending.Plan.Request.DiskNumber, pending.Plan.Request.SourcePartition, pending.Plan.SourceOffset, "")); }
            var checks = result.Checks ?? [];
            foreach (var scan in checks) Log($"SCAN disk={scan.Disk} partition={scan.Partition} issues={scan.HasErrors} {scan.Message}");
            SetStatus([result.Message, .. checks.Select(L.ScanMessage), .. (refreshError is null ? [] : new[] { refreshError })]);
            ShowRepairOption(checks);
        }
        catch (Exception ex) { Log($"RECOVERY ERROR {ex.Message}"); SetStatus(ex.Message); }
        finally
        {
            _running = false;
            ResumeButton.IsEnabled = RestoreButton.IsEnabled = RefreshButton.IsEnabled = true;
            RenderAllDisks(); ShowPending();
        }
    }
    private async Task RecoverPending(bool restore)
    {
        var pending = Load(_pendingStore.Load);
        if (pending is null || _running || _reading) return;
        var action = L.T(restore ? "把空間併回原槽" : "繼續建立新槽");
        var prompt = new PromptWindow(this, L.T("系統會重新驗證原槽及未配置空間。請確認已備份，並核對選擇的動作。"), action);
        if (prompt.ShowDialog() != true) return;
        _running = true;
        ResumeButton.IsEnabled = RestoreButton.IsEnabled = RefreshButton.IsEnabled = false;
        PreviewButton.IsEnabled = ExecuteButton.IsEnabled = false;
        RenderAllDisks();
        Log($"RECOVER START restore={restore} disk={pending.Request.DiskNumber} source={pending.Request.SourcePartition}");
        try
        {
            var result = await Task.Run(() => new OperationRunner(_provider, SystemDrive(), _provider, _pendingStore)
                .Recover(pending, restore, step => Dispatcher.Invoke(() => { SetStatus(step); Log(step); })));
            Log($"RECOVER END success={result.Succeeded} incomplete={result.Incomplete} {result.Message}");
            if (result.Current.Disks.Count > 0)
            {
                _snapshot = _snapshot is null ? result.Current : ReplaceDisk(_snapshot, result.Current, pending.Request.DiskNumber, refreshLetters: false);
            }
            var refreshError = result.Succeeded ? await RefreshAfterWrite(pending.Request.DiskNumber) : null;
            if (_snapshot is not null) { RenderAllDisks(); RebuildTargets(new(pending.Request.DiskNumber, pending.Request.SourcePartition, pending.SourceOffset, "")); }
            var checks = result.Checks ?? [];
            foreach (var scan in checks) Log($"SCAN disk={scan.Disk} partition={scan.Partition} issues={scan.HasErrors} {scan.Message}");
            SetStatus([result.Message, .. checks.Select(L.ScanMessage), .. (refreshError is null ? [] : new[] { refreshError })]);
            ShowRepairOption(checks);
        }
        catch (Exception ex) { Log($"RECOVER ERROR {ex.Message}"); SetStatus(ex.Message); }
        finally
        {
            _running = false;
            ResumeButton.IsEnabled = RestoreButton.IsEnabled = RefreshButton.IsEnabled = true;
            RenderAllDisks();
            ShowPending();
        }
    }
    private async Task Perform(OperationRequest request)
    {
        if (_snapshot is null || _running || _stateError is not null || Load(_pendingStore.Load) is not null || Load(_recoveryStore.Load) is not null) return;
        var preview = _snapshot;
        if (request.RebuildRecovery)
        {
            if (!RecoveryRebuild.TryGeometry(preview, request, SystemDrive(), out var plan, out var geometryReason)) { SetStatus(geometryReason); return; }
            try
            {
                SetStatus("正在檢查 Windows 復原環境與 winre.wim…");
                var preflight = await Task.Run(() => RecoveryRebuild.Preflight(preview, plan!, _provider, SystemDrive(), out _));
                if (preflight.Length > 0) { SetStatus(preflight); return; }
            }
            catch (Exception ex) { SetStatus(ex.Message); return; }
        }
        var target = preview.Partitions.SingleOrDefault(x => x.DiskNumber == request.DiskNumber && x.Number == request.SourcePartition);
        var probe = target?.Letter is char letter && !PartitionRules.IsWindows(target, SystemDrive()) ? _provider.Probe(letter) : new VolumeProbe(false, HibernationState.None, []);
        var dialog = new ActionDialog(request, target, probe) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Confirmation is null) return;
        _running = true; ExecuteButton.IsEnabled = false; RefreshButton.IsEnabled = false; PreviewButton.IsEnabled = false;
        DeleteRightButton.IsEnabled = false; RepairButton.Visibility = Visibility.Collapsed; _repairTarget = null;
        RenderAllDisks();
        Log($"START {request.Kind} disk={request.DiskNumber} source={request.SourcePartition} offset={request.Offset} bytes={request.Bytes} letter={request.Letter}");
        try
        {
            var confirmation = dialog.Confirmation;
            var result = await Task.Run(() => new OperationRunner(_provider, SystemDrive(), _provider, _pendingStore, _recoveryStore).Execute(preview, request,
                confirmation, step => Dispatcher.Invoke(() => { SetStatus(step); Log(step); })));
            Log($"END success={result.Succeeded} {result.Message}");
            _snapshot = result.Current;
            var refreshError = result.Succeeded ? await RefreshAfterWrite(request.DiskNumber) : null;
            RenderAllDisks(); RebuildTargets(target is null ? new(request.DiskNumber, request.SourcePartition, request.Offset, "") : new(target.DiskNumber, target.Number, target.Offset, ""), request.Kind == Operation.Delete);
            var checks = result.Checks ?? [];
            foreach (var scan in checks) Log($"SCAN disk={scan.Disk} partition={scan.Partition} issues={scan.HasErrors} {scan.Message}");
            SetStatus([result.Message, .. checks.Select(L.ScanMessage), .. (refreshError is null ? [] : new[] { refreshError })]);
            ShowPending();
            ShowRepairOption(checks);
        }
        catch (Exception ex) { Log($"ERROR {ex.Message}"); SetStatus(ex.Message); }
        finally { _running = false; RefreshButton.IsEnabled = true; PreviewButton.IsEnabled = _stateError is null; DeleteRightButton.IsEnabled = true; RenderAllDisks(); ShowPending(); }
    }
    private void ShowRepairOption(IReadOnlyList<ScanResult> checks)
    {
        var problem = checks.FirstOrDefault(x => x.HasErrors && x.Letter.HasValue);
        if (problem is null) return;
        var other = _provider.Probe(problem.Letter!.Value).OtherWindows;
        if (other) SetStatus([.. _statusLines, "下次進入該系統時會自動修復；請在該系統處理。 "]);
        else
        {
            var system = problem.Letter == SystemDrive();
            _repairTarget = (problem.Letter.Value, system);
            RepairButton.Content = L.T(system ? "安排下次開機修復" : "立即離線修復");
            RepairButton.Visibility = Visibility.Visible;
        }
    }
    private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!OperationRunner.CanClose(_running)) e.Cancel = true;
        else { _readCancellation?.Cancel(); _provider.Dispose(); }
    }
    private void SiteClicked(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("https://keelungit.com/partition-tw/") { UseShellExecute = true });
    private static void OpenDiskCheck(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    private void DiskCheckStoreClicked(object sender, RoutedEventArgs e) => OpenDiskCheck(ActionDialog.StoreUrl);
    private void DiskCheckWebClicked(object sender, RoutedEventArgs e) => OpenDiskCheck(ActionDialog.WebUrl);
    private void ShowIntro()
    {
        bool seen;
        try { seen = AppState.Root.Read("intro-seen") is not null; } catch (Exception) { seen = false; }
        IntroPanel.Visibility = seen ? Visibility.Collapsed : Visibility.Visible;
        IntroText.Text = L.T("調整前建議先確認硬碟健康。可以免費下載 DiskCheck TW 掃描硬碟健康狀態，硬碟有異常時請先備份，不要調整分割區。");
        IntroStoreButton.Content = L.T("微軟 Store"); IntroWebButton.Content = L.T("官方網站"); IntroDismissButton.Content = L.T("了解");
    }
    private void IntroDismissClicked(object sender, RoutedEventArgs e)
    {
        try { AppState.Root.Write("intro-seen", StateText.Line("seen")); } catch (Exception ex) { Log($"STATE intro {ex.Message}"); }
        IntroPanel.Visibility = Visibility.Collapsed;
    }
    private async void RepairClicked(object sender, RoutedEventArgs e)
    {
        if (_repairTarget is not { } target || _running) return;
        var message = target.System ? L.F("重要：將安排 {0} 槽於下次開機時修復。按下後才會排程。", target.Letter) :
            L.F("重要：修復 {0} 槽會暫時卸載該槽。請先關閉使用該槽的程式。按下後才會執行。", target.Letter);
        if (new PromptWindow(this, message, L.T(target.System ? "安排下次開機修復" : "立即離線修復")).ShowDialog() != true) return;
        _running = true; RepairButton.IsEnabled = false;
        RenderAllDisks();
        try
        {
            var result = await Task.Run(() => _provider.Repair(target.Letter, target.System));
            SetStatus(result); Log($"REPAIR {target.Letter}: {result}"); RepairButton.Visibility = Visibility.Collapsed; _repairTarget = null;
        }
        catch (Exception ex) { SetStatus(ex.Message); Log($"REPAIR failed {target.Letter}: {ex.Message}"); }
        finally { _running = false; RepairButton.IsEnabled = true; RenderAllDisks(); }
    }
    private void ExportClicked(object sender, RoutedEventArgs e)
    {
        byte[]? log;
        try { log = AppState.Root.Read("operations.log"); } catch (Exception ex) { SetStatus(ex.Message); return; }
        if (log is null) { SetStatus("目前沒有紀錄。"); return; }
        var dialog = new SaveFileDialog { FileName = "PartitionTW-operations.log", Filter = "Log (*.log)|*.log" };
        // Written only to the destination the user picked in the save dialog.
        if (dialog.ShowDialog() == true) File.WriteAllBytes(dialog.FileName, log);
    }
    private void LanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RefreshButton is null || TargetBox is null || AdviceText is null || StatusText is null) return;
        var hadPreview = _preview is not null;
        var hadAdvice = !string.IsNullOrEmpty(AdviceText.Text);
        var repairTarget = _repairTarget;
        var status = _statusLines;
        var readError = _readError;
        L.English = LanguageBox.SelectedIndex == 1;
        Title = TitleText.Text = L.T("PartitionTW 磁區調整");
        RefreshButton.Content = L.T("重新整理"); ExportButton.Content = L.T("匯出紀錄"); SiteButton.Content = L.T("官方網站");
        PendingTitle.Text = L.T("未完成操作"); ResumeButton.Content = L.T("繼續建立新槽"); RestoreButton.Content = L.T("把空間併回原槽");
        CancelReadButton.Content = L.T("取消讀取");
        DisksLabel.Text = L.T("磁碟配置"); ActionLabel.Text = L.T("選擇操作");
        CreateRadio.Content = L.T("切出新槽"); ExpandRadio.Content = L.T("合併／擴大"); DeleteRadio.Content = L.T("刪除分割區"); FormatRadio.Content = L.T("格式化資料槽");
        SizeLabel.Text = L.T("大小 (GiB)"); LetterLabel.Text = L.T("新槽代號"); FsLabel.Text = L.T("檔案系統"); VolumeLabel.Text = L.T("標籤");
        if (VolumeBox.Text is "新磁碟區" or "New volume") VolumeBox.Text = L.T("新磁碟區");
        PreviewButton.Content = L.T("顯示調整前／調整後"); BeforeLabel.Text = L.T("調整前"); AfterLabel.Text = L.T("調整後");
        BackupBox.Content = L.T("我已備份");
        ExecuteButton.Content = PartitionRules.ActionButtonText(ActionMode(), translate: L.T);
        ShowIntro();
        if (_snapshot is not null && !_running)
        {
            RenderAllDisks(); RebuildTargets();
            if (hadPreview || hadAdvice) PreviewClicked(sender, e);
            if (repairTarget is { } repair)
            {
                _repairTarget = repair;
                RepairButton.Content = L.T(repair.System ? "安排下次開機修復" : "立即離線修復");
                RepairButton.Visibility = Visibility.Visible;
            }
        }
        else TargetLabel.Text = L.T(CreateRadio.IsChecked == true ? "選擇來源分割區或未配置空間" : ExpandRadio.IsChecked == true ? "選擇要擴大的分割區" : "選擇資料槽");
        _statusLines = status; _readError = readError;
        RenderStatus();
        ShowPending();
    }
}
