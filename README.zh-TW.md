# PartitionTW 磁區調整

官方網站：[keelungit.com/partition-tw](https://keelungit.com/partition-tw/)（使用說明、下載、常見問題）

PartitionTW 是 keelungIT 的 Windows 磁區調整工具，提供繁體中文與英文介面。採 MIT 授權，Copyright © 2026 keelungIT。

目前版本：**v0.4.0**。

開啟程式就能查看基本磁碟配置，無需同意 UAC。要調整磁碟時，先按「完整掃描（系統管理員）」。執行時由獨立的管理員 Worker 重讀磁碟並顯示確認視窗，任務完成後就會結束。

Worker 把續做紀錄與暫存區塊保存在受保護的 `%ProgramData%\PartitionTWState`。主程式只讀另一個一般帳號可讀的狀態摘要。本版新增續做紀錄完整性驗證、壓縮後建槽與 GPT 搬移的續做檢查、逐區塊供電檢查及 WinRE 映像 SHA-256 驗證。符合條件的 0.3.2 續做紀錄仍可匯入，已移除 0.3.1 舊版移轉流程。[安全架構與驗證方式（英文）](docs/SECURITY-ARCHITECTURE.md)。

## 下載

從 [GitHub Releases](https://github.com/365freegotw-tech/partition-tw/releases) 下載 **win-x64 portable zip**，解壓後直接開啟 `PartitionTW.App.exe`，不需安裝。[官方網站](https://keelungit.com/partition-tw/)提供更多資訊。

## 功能

- 從符合條件的 NTFS 槽壓縮空間建立 NTFS 或 exFAT 新槽，也能在既有未配置空間建立。可選大小、標籤及可用槽名。
- 將符合條件的 NTFS 槽向右擴大至緊鄰的未配置空間。若中間只有目前 Windows 使用的單一標準復原分割區，可依引導暫停 WinRE、在未配置空間尾端重建復原分割區，再重新啟用 WinRE。目標槽的起始 Offset 不變。
- 想保留 D、把刪除 E 後的空間併入 C：刪除 E 後開啟「合併未配置空間」，選 C 並勾選 E 留下的空間。程式會把 D 搬到右邊，D 的大小與檔案不變；需要時重建標準 Windows 復原分割區，再擴大 C。也可勾選多塊未配置空間。若中斷，重新開啟後按「檢查並繼續（管理員）」。若從 0.3.2 升級後沒有看到提示，可先跑完整掃描。符合條件時，也可放棄未完成紀錄或只重試啟用 WinRE。
- 經明確確認後刪除或格式化符合條件的資料槽；受保護分割區與目前 Windows 系統槽不可刪除或格式化。
- 執行前預覽配置、勾選「我已備份」，並在確認視窗覆核要操作的槽與影響。每步寫入後都讀回狀態。
- 適用操作後執行唯讀磁碟檢查；需要修復時依語系顯示結果，必須由使用者另按「修復」。可匯出的本次紀錄包含磁碟檢查結果，Worker 的詳細紀錄則留在受保護的資料夾。

## 系統需求與限制

支援 Windows 10／11 x64。完整掃描與調整操作需由系統管理員同意或輸入憑證。不支援動態磁碟、Storage Spaces、RAID、BitLocker 已啟用或狀態不明、dirty bit 已設定的槽，以及非 NTFS 槽的大小調整。搬移流程目前只支援 GPT；MBR 仍可使用既有大小調整功能。復原分割區重建只適用於目前 Windows 的單一標準 WinRE；OEM 工具、多個復原分割區、找不到 winre.wim 或系統槽暫存空間不足都會擋下。不會轉換 MBR 為 GPT 或修改開機選單。EFI、MSR、系統保留、隱藏與 OEM 分割區仍受保護。復原分割區不能單獨刪除或格式化，只有引導重建流程可處理。筆電須接上電源。

刪除與格式化會永久清除所選分割區的資料。操作前請備份重要檔案。可先用免費的 [DiskCheck TW 微軟 Store 版](https://apps.microsoft.com/detail/9mwcnh334443) 或[官方網站](https://keelungit.com/diskcheck-tw/)檢查硬碟健康。若操作中斷，先確認 Windows 目前的磁碟配置再決定後續步驟。

## 原始碼與問題回報

原始碼：[github.com/365freegotw-tech/partition-tw](https://github.com/365freegotw-tech/partition-tw)。請到 [GitHub Issues](https://github.com/365freegotw-tech/partition-tw/issues) 回報問題。另有 [English README](README.md)。

自行建置需 .NET 10 SDK，執行 dotnet test tests/PartitionTW.Tests/PartitionTW.Tests.csproj -c Release 與 bash build/publish.sh；產出的 portable zip 已包含 .NET runtime。
