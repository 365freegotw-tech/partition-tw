using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using PartitionTW.Core;

namespace PartitionTW.App;

public partial class ActionDialog : Window
{
    public const string StoreUrl = "https://apps.microsoft.com/detail/9mwcnh334443";
    public const string WebUrl = "https://keelungit.com/diskcheck-tw/";
    public ActionDialog(OperationRequest request, PartitionInfo? target)
    {
        InitializeComponent();
        var area = SystemParameters.WorkArea;
        Width = Math.Min(850, area.Width);
        Height = Math.Min(470, area.Height);
        Title = L.T("執行前確認");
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
            Operation.Format => L.T("請先備份重要資料，並覆核要格式化的槽，再按「格式化」。"),
            _ => L.T("執行前建議先備份重要資料。")
        };
        Summary.Text = target is null ? "" : L.F("{0} · {1:F1} GiB · 已用 {2:F1} GiB", name, target.Size / (double)PartitionRules.GiB, (target.Size - Math.Min(target.Size, target.FreeBytes)) / (double)PartitionRules.GiB);
        if (request.Kind == Operation.Expand)
            Summary.Text += "\n" + L.F("{0} 槽將增加 {1:F1} GiB，完成後為 {2:F1} GiB。", target?.Letter,
                request.Bytes / (decimal)PartitionRules.GiB, ((target?.Size ?? 0) + request.Bytes) / (decimal)PartitionRules.GiB);
        OtherSystem.Text = target?.OtherWindows == true ? destructive
            ? L.F("注意：{0} 裝有另一個 Windows 系統。執行後，該系統將無法再開機，系統內的程式和資料也會一併清除。", name)
            : L.T("這個槽裝有其他 Windows 系統。調整後第一次進入該系統時，可能會先跑磁碟檢查（例如 Win7 讀到新版 Windows 寫入的 NTFS 紀錄）；這是正常的，請讓它跑完，不要中斷電源。") : "";
        if (target?.OtherWindows == true && request.Kind == Operation.Delete)
            OtherSystem.Text += "\n" + L.T("開機選單可能仍留有該系統項目，可之後用 msconfig 或 bcdedit 移除。");
        DiskCheckCopy.Text = L.T("調整前建議先確認硬碟健康。可以免費下載 DiskCheck TW 掃描硬碟健康狀態，硬碟有異常時請先備份，不要調整分割區。");
        StoreButton.Content = L.T("微軟 Store"); WebButton.Content = L.T("官方網站");
        CancelButton.Content = L.T("取消");
        ActionButton.Content = MainWindow.Shield(L.T("繼續（管理員）"));
        Loaded += (_, _) => CancelButton.Focus();
    }

    private void ActionClicked(object sender, RoutedEventArgs e) => DialogResult = true;
    private void CancelClicked(object sender, RoutedEventArgs e) => DialogResult = false;
    private static void Open(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    private void StoreClicked(object sender, RoutedEventArgs e) => Open(StoreUrl);
    private void WebClicked(object sender, RoutedEventArgs e) => Open(WebUrl);
}
