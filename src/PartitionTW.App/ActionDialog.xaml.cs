using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using PartitionTW.Core;

namespace PartitionTW.App;

public partial class ActionDialog : Window
{
    public const string StoreUrl = "https://apps.microsoft.com/detail/9mwcnh334443";
    public const string WebUrl = "https://keelungit.com/diskcheck-tw/";
    private readonly OperationRequest _request;
    private readonly PartitionInfo? _target;
    private readonly VolumeProbe _probe;
    private readonly char? _systemDrive;
    public Confirmation? Confirmation { get; private set; }

    public ActionDialog(OperationRequest request, PartitionInfo? target, VolumeProbe probe, char? systemDrive)
    {
        InitializeComponent();
        var area = SystemParameters.WorkArea;
        Width = Math.Min(850, area.Width);
        Height = Math.Min(470, area.Height);
        Title = L.T("執行前確認");
        _request = request; _target = target; _probe = probe; _systemDrive = systemDrive;
        var name = target is null ? L.T("未配置") : $"{target.Letter} {L.T("槽")}{(string.IsNullOrWhiteSpace(target.Label) ? "" : $"（{target.Label}）")}";
        var destructive = request.Kind is Operation.Delete or Operation.Format;
        Headline.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(destructive ? "#8B1E2D" : "#9A3D00"));
        Headline.Text = request.RebuildRecovery ? L.T("會暫時停用 Windows 復原環境、刪除並重建復原分割區，然後擴大目標槽。") : request.Kind switch
        {
            Operation.Delete => L.F("重要：刪除 {0} 後，槽內所有檔案將永久清除，無法恢復或復原。", name),
            Operation.Format => L.F("重要：格式化 {0} 會清除槽內所有檔案，完成後無法恢復或復原。", name),
            _ => L.T("注意：調整分割區大小時，請勿關機、拔電源或中斷程式，否則可能造成資料損毀。")
        };
        MainCopy.Text = request.RebuildRecovery ? L.T("C 槽資料不受影響。WinRE 映像會先暫放在 C 槽，完成後移到新復原分割區；若中途失敗，可繼續或先重新啟用復原環境。請確認已備份。") : request.Kind switch
        {
            Operation.Delete => L.T("請先將重要資料備份到其他硬碟或雲端，並確認選的是正確的槽，再按「刪除」。"),
            Operation.Format => L.T("請先備份重要資料，並確認槽名正確，再按「格式化」。"),
            _ => L.T("執行前建議先備份重要資料。")
        };
        Summary.Text = target is null ? "" : L.F("{0} · {1:F1} GiB · 已用 {2:F1} GiB", name, target.Size / (double)PartitionRules.GiB, (target.Size - target.FreeBytes) / (double)PartitionRules.GiB);
        if (request.RebuildRecovery)
            Summary.Text += "\n" + L.F("{0} 槽將增加 {1:0.##########} GiB，完成後為 {2:0.##########} GiB。", target?.Letter,
                request.Bytes / (decimal)PartitionRules.GiB, ((target?.Size ?? 0) + request.Bytes) / (decimal)PartitionRules.GiB);
        Folders.Text = destructive ? L.F("頂層資料夾（前 10 個）：{0}", probe.TopFolders.Count == 0 ? L.T("無") : string.Join("、", probe.TopFolders)) : "";
        OtherSystem.Text = probe.OtherWindows ? destructive
            ? L.F("注意：{0} 裝有另一個 Windows 系統。執行後，該系統將無法再開機，系統內的程式和資料也會一併清除。", name)
            : L.T("這個槽裝有其他 Windows 系統。調整後第一次進入該系統時，可能會先跑磁碟檢查（例如 Win7 讀到新版 Windows 寫入的 NTFS 紀錄）；這是正常的，請讓它跑完，不要中斷電源。") : "";
        if (probe.OtherWindows && request.Kind == Operation.Delete)
            OtherSystem.Text += "\n" + L.T("開機選單可能仍留有該系統項目，可之後用 msconfig 或 bcdedit 移除。");
        Hibernation.Text = probe.Hibernation switch
        {
            HibernationState.Active => L.T("這個槽處於休眠或快速啟動狀態。請先進入該系統完整關機或停用快速啟動，再回來調整。"),
            HibernationState.Unknown => L.T("無法確認這個槽是否處於休眠或快速啟動狀態，建議先確認該系統已完整關機。"),
            _ => ""
        };
        DiskCheckCopy.Text = L.T("調整前建議先確認硬碟健康。可以免費下載 DiskCheck TW 掃描硬碟健康狀態，硬碟有異常時請先備份，不要調整分割區。");
        StoreButton.Content = L.T("微軟 Store"); WebButton.Content = L.T("官方網站"); BackedUp.Content = L.T("我已備份");
        TypeInstruction.Text = destructive ? L.F("請輸入「{0}」確認執行（輸入不符無法執行）。", target is null ? "" : string.IsNullOrWhiteSpace(target.Label) ? target.Letter?.ToString() : $"{target.Letter} {L.T("或")} {target.Label}") :
            target is not null && PartitionRules.IsWindows(target, systemDrive) ? L.F("請輸入「{0}」確認執行（輸入不符無法執行）。", target.Letter) : "";
        TypedTarget.Visibility = string.IsNullOrEmpty(TypeInstruction.Text) ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.Content = L.T("取消");
        ActionButton.Content = request.RebuildRecovery ? L.T("重建復原分割區並擴大") : request.Kind switch
        {
            Operation.Delete => L.F("刪除 {0} 槽", target?.Letter),
            Operation.Format => L.F("格式化 {0} 槽", target?.Letter),
            Operation.Expand => L.F("擴大 {0} 槽 {1:F1} GiB", target?.Letter, request.Bytes / (double)PartitionRules.GiB),
            _ => target is null ? L.F("建立 {0:F1} GiB 新槽", request.Bytes / (double)PartitionRules.GiB) : L.F("壓縮 {0} 槽，切出 {1:F1} GiB", target.Letter, request.Bytes / (double)PartitionRules.GiB)
        };
        Loaded += (_, _) => CancelButton.Focus();
    }
    private void InputChanged(object sender, RoutedEventArgs e)
    {
        if (ActionButton is null) return;
        var typed = TypedTarget.Text.Trim();
        var confirmed = _target is not null && (_request.Kind is Operation.Delete or Operation.Format)
            ? ConfirmationRules.MatchesTarget(new(BackedUp.IsChecked == true, "", typed), _target)
            : string.IsNullOrEmpty(TypeInstruction.Text) || string.Equals(typed, _target?.Letter?.ToString(), StringComparison.OrdinalIgnoreCase);
        ActionButton.IsEnabled = BackedUp.IsChecked == true && confirmed && _probe.Hibernation != HibernationState.Active;
    }
    private void ActionClicked(object sender, RoutedEventArgs e)
    {
        if (!ActionButton.IsEnabled) return;
        Confirmation = new(true, TypedTarget.Text, TypedTarget.Text, _probe.OtherWindows);
        DialogResult = true;
    }
    private void CancelClicked(object sender, RoutedEventArgs e) => DialogResult = false;
    private static void Open(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    private void StoreClicked(object sender, RoutedEventArgs e) => Open(StoreUrl);
    private void WebClicked(object sender, RoutedEventArgs e) => Open(WebUrl);
}
