namespace PartitionTW.App;
internal static class L
{
    public static bool English { get; set; }
    private static readonly Dictionary<string,string> En = new()
    {
        ["{0} 槽將增加 {1:0.##########} GiB，完成後為 {2:0.##########} GiB。"]="Drive {0} will grow by {1:0.##########} GiB to {2:0.##########} GiB." ,
        ["請選擇要擴大的分割區，並輸入正整數 MiB 的大小。"]="Select the partition to expand and enter a positive whole MiB size." ,
        ["找不到磁碟或目標槽，請重新整理。"]="Disk or target drive not found. Refresh and try again." ,
        ["只支援基本 GPT／MBR 磁碟；不支援動態磁碟、Storage Spaces 或 RAID。"]="Only basic GPT/MBR disks are supported. Dynamic disks, Storage Spaces and RAID are unsupported." ,
        ["磁碟離線或唯讀，不能重建復原分割區。"]="The disk is offline or read-only. Recovery cannot be rebuilt." ,
        ["無法確認磁碟識別，請重新整理。"]="Disk identity is unknown. Refresh and try again." ,
        ["目標槽是受保護分割區，不能擴大。"]="The target is a protected partition and cannot be expanded." ,
        ["目標槽 BitLocker 已啟用或尚未解密。"]="BitLocker is enabled on the target or decryption is incomplete." ,
        ["目標槽必須是有磁碟代號的 NTFS 分割區。"]="The target must be an NTFS partition with a drive letter." ,
        ["Windows 復原分割區必須緊接在目標槽右側，且位於同一顆磁碟。"]="Windows Recovery must be immediately to the right of the target on the same disk." ,
        ["未取得檔案系統，請重新讀取磁碟"]="file system unavailable; reread the disk" ,
        ["復原分割區包含 OEM 配置，不能自動重建。"]="The recovery partition contains OEM configuration and cannot be rebuilt automatically." ,
        ["復原分割區已加密、需要修復、唯讀或離線，不能重建。"]="The recovery partition is encrypted, needs repair, is read-only or offline. Rebuild is unavailable." ,
        ["復原分割區有磁碟代號；請先確認其用途，不能自動重建。"]="Recovery has a drive letter. Check its purpose before proceeding; automatic rebuild is unavailable." ,
        ["復原分割區起點與大小必須對齊 1 MiB，且大小不能為零。"]="Recovery offset and size must be MiB aligned and the size must be nonzero." ,
        ["無法確認目前 Windows 系統槽；請確認 SystemDrive 與磁碟讀取結果。"]="The current Windows drive could not be identified. Check SystemDrive and the disk read results." ,
        ["可用上限：0 GiB；空間不足以保留至少 1 GiB 的復原分割區。"]="Maximum: 0 GiB. There is insufficient space to reserve at least 1 GiB for recovery." ,
        ["Windows 未回傳檔案系統"]="Windows did not return a file system" ,

        ["PartitionTW 磁區調整"]="PartitionTW Partition Manager", ["重新整理"]="Refresh", ["匯出紀錄"]="Export log", ["官方網站"]="Official website",
        ["重新讀取這顆磁碟"]="Retry this disk",
        ["Disk {0} 自動重讀失敗，請按重新讀取這顆磁碟。"]="Could not automatically reread Disk {0}. Select Retry this disk.",
        ["無法讀取，資料未變更"]="Could not read disk; data was not changed",
        ["讀取失敗"]="Read failed",
        ["正在啟動 Windows Storage 服務…"]="Starting Windows Storage service…",
        ["正在重新啟動 Windows Storage 服務…"]="Restarting Windows Storage service…",
        ["無法啟動 Windows Storage 常駐服務。"]="Could not start the persistent Windows Storage service.",
        ["Windows Storage 常駐程序已中斷。"]="The persistent Windows Storage process ended unexpectedly.",
        ["Windows Storage 常駐程序重啟後仍無法回應。"]="The persistent Windows Storage process did not respond after restarting.",
        ["未完成操作"]="Incomplete operation", ["繼續建立新槽"]="Continue creating the partition", ["把空間併回原槽"]="Restore space to the original partition",
        ["{0} 槽已壓縮出 {1:0.#} GiB 未配置空間，新槽尚未建立。資料未受影響。重新驗證磁碟狀態後，請選擇繼續建立或把空間併回原槽。"]="{0} has been shrunk by {1:0.#} GiB, leaving unallocated space. The new partition has not been created. Your data is unaffected. After checking the disk again, choose whether to continue or restore the space.",
        ["{0} 槽的壓縮結果尚待確認（預定 {1:0.#} GiB）。請先重新驗證，再選擇處理方式。"]="The shrink result for {0} is unconfirmed (planned: {1:0.#} GiB). Check the disk before choosing how to proceed.",
        ["{0} 槽已壓縮 {1:0.#} GiB，但新槽的完成狀態尚待確認。原槽資料未受影響。請重新驗證後選擇處理方式。"]="{0} has been shrunk by {1:0.#} GiB, but the new partition's status is unconfirmed. Data on the original partition is unaffected. Check the disk before choosing how to proceed.",
        ["有未完成操作；請先處理上方的選項。"]="An operation is incomplete. Use the options above.",
        ["系統會重新驗證原槽及未配置空間。請確認已備份，並核對選擇的動作。"]="The app will recheck the original partition and unallocated space. Confirm your backup and the selected action.",
        ["原槽未壓縮；未完成操作紀錄已清除。"]="The original partition was not shrunk; the incomplete record has been cleared.",
        ["空間已併回原槽。"]="The space has been restored to the original partition.",
        ["目標磁碟無法確認"]="Target disk could not be verified", ["讀回失敗"]="Readback failed",
        ["未完成操作紀錄無效。"]="The incomplete operation record is invalid.", ["找不到原分割區。"]="The original partition was not found.",
        ["來源分割區或磁碟狀態已變更，無法安全繼續。"]="The source partition or disk has changed. It is unsafe to continue.",
        ["原槽大小與未完成操作紀錄不符。"]="The original partition size does not match the incomplete record.",
        ["請接上電源後再繼續。"]="Connect AC power before continuing.",
        ["來源槽處於休眠狀態，無法繼續。"]="The source drive is hibernated. Continuing is blocked.",
        ["預期位置已有不同分割區。"]="A different partition occupies the expected location.",
        ["未配置空間已被佔用，不能併回原槽。"]="The unallocated space is occupied and cannot be restored.",
        ["原槽可擴大上限不足。"]="The original partition cannot be expanded to its previous size.",
        ["併回後讀回狀態不符。"]="Readback did not confirm the restored size.",
        ["預定的新槽代號已被使用。"]="The intended drive letter is in use.",
        ["新分割區讀回狀態不符。"]="The new partition readback does not match.",
        ["新槽狀態無法安全確認。"]="The new partition state could not be verified safely.",
        ["新槽已有不同的檔案系統，停止避免覆寫。"]="The new partition has a different file system. Stopped to avoid overwriting it.",
        ["新槽代號已被使用或變更。"]="The new partition drive letter is in use or has changed.",
        ["來源分割區位置或大小已變更。"]="The source partition offset or size has changed.",
        ["分割區配置已變更，請重新讀取。"]="Partition layout changed. Read this disk again.",
        ["新分割區身分無法確認，停止避免覆寫。"]="The new partition's identity cannot be verified. Stopped to avoid overwriting it.",
        ["目標磁碟識別與未完成操作紀錄不符。"]="The target disk identity does not match the incomplete record.",
        ["目標磁碟識別已變更。"]="The target disk identity has changed.",
        ["無法取得目標磁碟識別，不能安全記錄未完成操作。"]="The target disk identity is unavailable, so the incomplete operation cannot be recorded safely.",
        ["磁碟配置"]="Disk layout", ["選擇操作"]="Choose an action", ["切出新槽"]="Create partition", ["合併／擴大"]="Expand partition",
        ["取消讀取"]="Cancel reading", ["無法確認"]="Unknown", ["無法操作"]="Unavailable", ["延伸分割區"]="Extended partition",
        ["延伸分割區內的未配置空間暫不支援操作。"]="Unallocated space inside an extended partition is not supported yet.",
        ["讀取已取消；請重新整理後再操作。"]="Reading canceled. Refresh before continuing.",
        ["磁碟清單"]="Disk list", ["整體讀取逾時"]="Overall read timeout",
        ["磁碟代號狀態無法確認，不能建立新槽。"]="Drive letter status is unknown. A new partition cannot be created.",
        ["選擇來源分割區或未配置空間"]="Choose a partition or unallocated space", ["選擇要擴大的分割區"]="Choose a partition to expand",
        ["大小 (GiB)"]="Size (GiB)", ["新槽代號"]="Drive letter", ["檔案系統"]="File system", ["標籤"]="Label", ["新磁碟區"]="New volume",
        ["顯示調整前／調整後"]="Preview before and after", ["調整前"]="Before", ["調整後"]="After",
        ["我已備份"]="I have backed up my data",
        ["系統槽：請輸入槽名（例如 C）再次確認"]="System drive: type its letter (for example C) to confirm", ["執行"]="Execute",
        ["請先選擇操作並預覽。"]="Choose an action and preview first.", ["未配置"]="Unallocated", ["新槽"]="New partition", ["受保護"]="Protected",
        ["EFI 系統分割區"]="EFI system partition", ["MSR 保留分割區"]="MSR reserved partition", ["復原分割區"]="Recovery partition",
        ["系統保留分割區"]="System Reserved partition", ["系統保留"]="System Reserved",
        ["開機必要，不能操作"]="Required for boot; cannot be modified",
        ["目前系統槽，不能刪除或格式化（可切出新槽或合併）"]="Current Windows drive; cannot be deleted or formatted (can be split or expanded)",
        ["磁碟"]="Disk", ["GiB"]="GiB", ["MB"]="MB", ["提示"]="Notice", ["儲存紀錄"]="Save log",
        ["讀取磁碟配置中…"]="Reading disk layout…", ["讀取磁碟配置失敗。請匯出紀錄並確認 Windows Storage 服務。"]="Could not read the disk layout. Export the log and check Windows Storage.", ["可用上限"]="Maximum", ["系統／復原"]="System / recovery",
        ["請輸入正整數 MiB 的 GiB 大小。"]="Enter a GiB size in whole MiB units.",
        ["請先備份，核對調整前後配置，再確認執行。"]="Back up your data, review the layout, then confirm.",
        ["目前沒有紀錄。"]="There is no log yet.", ["新槽建立完成。"]="Partition created.", ["擴大完成。"]="Expansion complete.",
        ["請先確認已備份。"]="Confirm that you have backed up your data.", ["磁碟配置已變更。"]="The disk layout has changed.",
        ["系統槽名稱確認不符。"]="The system drive confirmation does not match.", ["筆電使用電池時不能執行，請接上電源。"]="Connect AC power before proceeding.",
        ["格式化後讀回狀態不符。"]="The formatted partition did not match the expected state.",
        ["擴大後讀回大小或位置不符。"]="The expanded partition has an unexpected size or offset.",
        ["壓縮後讀回大小或位置不符。"]="The shrunk partition has an unexpected size or offset.",
        ["壓縮後來源槽的安全狀態已變更。"]="The source drive's safety status changed after shrinking.",
        ["壓縮後未找到預期的未配置空間。"]="The expected unallocated space was not found after shrinking.",
        ["未配置空間已變更。"]="The unallocated space has changed.",
        ["建立新槽後來源起點 Offset 改變。"]="The source partition offset changed after creation.",
        ["新分割區讀回狀態不符，未進行格式化。"]="The new partition did not match the expected state; formatting was not started.",
        ["格式化後來源起點 Offset 改變。"]="The source partition offset changed after formatting.",
        ["標籤讀回不符。"]="The volume label did not match after the change.", ["磁碟代號讀回不符。"]="The drive letter did not match after the change.",
        ["刪除後讀回仍有該分割區，請重新整理。"]="The partition remains after deletion. Refresh the layout.",
        ["刪除後讀回狀態無法確認，請重新整理。"]="Could not verify the layout after deletion. Refresh the layout.",
        ["壓縮來源分割區"]="Shrinking source partition", ["建立新分割區"]="Creating partition", ["格式化新分割區"]="Formatting new partition",
        ["設定標籤"]="Setting label", ["指派磁碟代號"]="Assigning drive letter", ["擴大分割區"]="Expanding partition",
        ["找不到指定磁碟，請重新整理。"]="Disk not found. Refresh.", ["磁碟離線或唯讀，不能操作。"]="Disk is offline or read-only.",
        ["動態磁碟不支援。"]="Dynamic disks are unsupported.", ["Storage Spaces 不支援。"]="Storage Spaces are unsupported.",
        ["RAID 磁碟不支援。"]="RAID disks are unsupported.", ["磁碟分割格式不支援。"]="Partition style is unsupported.",
        ["大小須為正整數 MiB。"]="Size must be a positive whole number of MiB.", ["標籤不符合 Windows 命名規則。"]="Invalid Windows volume label.",
        ["請選擇可用的磁碟代號。"]="Choose an available drive letter.",
        ["MBR 磁碟已有 4 個主要分割區；轉成 GPT 需另行處理，本工具不提供轉換。"]="The MBR disk already has four primary partitions. GPT conversion requires another tool.",
        ["找不到指定分割區，請重新整理。"]="Partition not found. Refresh.",
        ["這是系統保留、隱藏、復原或 OEM 分割區，不能操作。"]="Protected system, hidden, recovery or OEM partition.",
        ["BitLocker 已啟用、正在加密，或狀態無法確認。"]="BitLocker is active, encrypting, or could not be checked.",
        ["卷的 dirty bit 已設定，請先在 Windows 修復。"]="The volume dirty bit is set. Repair it in Windows.",
        ["只支援調整 NTFS 分割區。"]="Only NTFS partitions can be resized.",
        ["來源分割區需要磁碟代號，才能確認卷狀態。"]="Source partition needs a drive letter for health checks.",
        ["找不到指定未配置空間，請重新整理。"]="Unallocated space not found. Refresh.",
        ["超過未配置空間大小。"]="Size exceeds unallocated space.",
        ["新分割區起點無法對齊 1 MiB。"]="The new partition offset cannot be aligned to 1 MiB.",
        ["請選擇要擴大的資料分割區。"]="Choose a data partition to expand.",
        ["右側有系統或復原分割區；未配置空間不相鄰，需要搬移分割區，本工具不支援。"]="A system or recovery partition is on the right. Moving partitions is unsupported.",
        ["右側沒有足夠相鄰未配置空間，或超過 Windows 支援的擴大上限。"]="Insufficient adjacent unallocated space or Windows expansion limit exceeded.",
        ["刪除分割區"]="Delete partition", ["格式化資料槽"]="Format data drive", ["選擇資料槽"]="Choose a data drive", ["其他系統槽"]="Other Windows drive", ["槽"]="drive",
        ["取消"]="Cancel", ["了解"]="Got it", ["微軟 Store"]="Microsoft Store", ["無"]="None", ["或"]="or", ["執行前確認"]="Confirm before proceeding",
        ["調整前建議先確認硬碟健康。可以免費下載 DiskCheck TW 掃描硬碟健康狀態，硬碟有異常時請先備份，不要調整分割區。"]="Check the drive's health before changing partitions. Download the free DiskCheck TW to scan it. If it reports a problem, back up your data and do not change the partitions.",
        ["重要：刪除 {0} 後，槽內所有檔案將永久清除，無法恢復或復原。"]="Important: Deleting {0} permanently erases every file on it. The files cannot be recovered.",
        ["請先將重要資料備份到其他硬碟或雲端，並確認選的是正確的槽，再按「刪除」。"]="Back up important data to another drive or the cloud. Check that you selected the correct drive before pressing Delete.",
        ["重要：格式化 {0} 會清除槽內所有檔案，完成後無法恢復或復原。"]="Important: Formatting {0} erases every file on it. The files cannot be recovered afterward.",
        ["請先備份重要資料，並確認槽名正確，再按「格式化」。"]="Back up important data and check the drive name before pressing Format.",
        ["注意：{0} 裝有另一個 Windows 系統。執行後，該系統將無法再開機，系統內的程式和資料也會一併清除。"]="Notice: {0} contains another Windows installation. After this action, that system will no longer boot, and its programs and data will be erased.",
        ["開機選單可能仍留有該系統項目，可之後用 msconfig 或 bcdedit 移除。"]="Its boot menu entry may remain. You can remove it later with msconfig or bcdedit.",
        ["注意：調整分割區大小時，請勿關機、拔電源或中斷程式，否則可能造成資料損毀。"]="Notice: Do not shut down, unplug power, or interrupt the app while resizing a partition. Doing so may damage data.",
        ["執行前建議先備份重要資料。"]="Back up important data before proceeding.",
        ["要把空間併入 {0}，必須先刪除 {1}。刪除後，{1} 內所有檔案將永久清除，無法恢復或復原。"]="To merge space into {0}, first delete {1}. Deleting it permanently erases every file on {1}; the files cannot be recovered.",
        ["請先備份 {0} 的資料，再決定是否刪除。"]="Back up the data on {0} before deciding whether to delete it.",
        ["請輸入「{0}」確認執行（輸入不符無法執行）。"]="Type “{0}” to confirm. A different entry cannot proceed.",
        ["刪除 {0} 槽"]="Delete drive {0}", ["格式化 {0} 槽"]="Format drive {0}",
        ["壓縮 {0} 槽，切出 {1:F1} GiB"]="Shrink drive {0} and create {1:F1} GiB", ["擴大 {0} 槽 {1:F1} GiB"]="Expand drive {0} by {1:F1} GiB", ["建立 {0:F1} GiB 新槽"]="Create a {0:F1} GiB drive",
        ["{0} · {1:F1} GiB · 已用 {2:F1} GiB"]="{0} · {1:F1} GiB · {2:F1} GiB used", ["頂層資料夾（前 10 個）：{0}"]="Top folders (first 10): {0}",
        ["這個槽裝有其他 Windows 系統。調整後第一次進入該系統時，可能會先跑磁碟檢查（例如 Win7 讀到新版 Windows 寫入的 NTFS 紀錄）；這是正常的，請讓它跑完，不要中斷電源。"]="This drive contains another Windows installation. On its first boot after resizing, it may run a disk check (for example, Windows 7 reading NTFS records written by a newer Windows version). This is normal. Let it finish without interrupting power.",
        ["這個槽處於休眠或快速啟動狀態。請先進入該系統完整關機或停用快速啟動，再回來調整。"]="This drive is hibernated or in Fast Startup state. Boot that system and shut it down completely, or disable Fast Startup, before returning.",
        ["無法確認這個槽是否處於休眠或快速啟動狀態，建議先確認該系統已完整關機。"]="The hibernation or Fast Startup state could not be checked. Make sure that system was shut down completely.",
        ["安排下次開機修復"]="Schedule repair at next boot", ["立即離線修復"]="Repair offline now",
        ["重要：將安排 {0} 槽於下次開機時修復。按下後才會排程。"]="Important: Schedule drive {0} for repair at the next boot. Scheduling begins only when you press the button.",
        ["重要：修復 {0} 槽會暫時卸載該槽。請先關閉使用該槽的程式。按下後才會執行。"]="Important: Repairing drive {0} will temporarily dismount it. Close programs using it before you press the button.",
        ["下次進入該系統時會自動修復；請在該系統處理。 "]="Repair will occur when you next boot that system. Handle it there.",
        ["沒有發現錯誤"]="no errors found", ["發現需要修復的項目"]="items need repair",
        ["需要再次掃描；發現需要修復的項目"]="another scan is needed; items need repair",
        ["需要局部修復；發現需要修復的項目"]="a spot fix is needed; items need repair",
        ["需要完整修復；發現需要修復的項目"]="a full repair is needed; items need repair",
        ["檢查結果無法辨識"]="check result could not be identified",
        ["目前系統槽、分頁檔或受保護分割區不能刪除或格式化。"]="The current Windows drive, pagefile drive, or protected partition cannot be deleted or formatted.",
        ["資料槽需要磁碟代號，才能確認內容。"]="The data drive needs a drive letter to verify its contents.",
        ["這個槽處於休眠或快速啟動狀態，請先進入該系統完整關機或停用快速啟動。"]="This drive is hibernated or in Fast Startup state. Boot that system and shut it down completely, or disable Fast Startup, before returning.",
        ["請先閱讀並確認其他 Windows 系統提示。"]="Read and confirm the notice about the other Windows installation before proceeding.",
        ["請勾選已備份並輸入正確的槽名或標籤。"]="Confirm your backup and enter the correct drive letter or label.",
        ["格式化完成。"]="Formatting complete.", ["刪除完成。"]="Deletion complete.",
        ["會暫時停用 Windows 復原環境、刪除並重建復原分割區，然後擴大目標槽。"]="Windows Recovery Environment will be temporarily disabled, its partition deleted and rebuilt, and the target drive expanded.",
        ["C 槽資料不受影響。WinRE 映像會先暫放在 C 槽，完成後移到新復原分割區；若中途失敗，可繼續或先重新啟用復原環境。請確認已備份。"]="Data on C is unaffected. The WinRE image is staged on C, then moved to the new recovery partition. If interrupted, you can continue or re-enable WinRE first. Confirm your backup.",
        ["重建復原分割區並擴大"]="Rebuild recovery and expand",
        ["復原分割區重建停在 {0}。WinRE 可能暫存在 C 槽；可繼續重建，或先重新啟用復原環境。"]="Recovery rebuild stopped at {0}. WinRE may be staged on C. Continue rebuilding or re-enable WinRE first.",
        ["繼續重建復原分割區"]="Continue recovery rebuild",
        ["重新啟用復原環境"]="Re-enable Windows Recovery",
        ["將暫時停用並重建 Windows 復原分割區，然後擴大目標槽。"]="Windows Recovery will be temporarily disabled and rebuilt before expanding the target drive.",
        ["系統會重新核對磁碟與 WinRE 狀態。請確認已備份並選擇動作。"]="The app will recheck the disk and WinRE state. Confirm your backup and chosen action.",
        ["復原分割區刪除白名單檢查未通過。"]="Recovery deletion allowlist check failed.",
        ["請先確認備份並處理未完成操作。"]="Confirm your backup and resolve the incomplete operation first.",
        ["目標磁碟識別或安全狀態已變更。"]="Target disk identity or safety state changed.",
        ["目標槽位置、大小或安全狀態已變更。"]="Target drive offset, size, or safety state changed.",
        ["原復原分割區身分已變更。"]="Original recovery partition identity changed.",
        ["新復原分割區身分無法確認。"]="The new recovery partition identity could not be verified.",
        ["未完成復原分割區紀錄無效。"]="The pending recovery rebuild record is invalid.",
        ["預定空間已有其他分割區，停止避免覆寫。"]="Another partition occupies the planned space. Stopped to avoid overwriting it.",
        ["無法重新啟用 Windows 復原環境。"]="Windows Recovery could not be re-enabled.",
        ["原復原環境已重新啟用。"]="The original Windows Recovery environment is enabled again.",
        ["Windows 復原環境已在 C 槽啟用；分割區重建尚未完成，可稍後繼續。"]="Windows Recovery is enabled on C. The partition rebuild is incomplete and can be continued later.",
        ["復原分割區重建與擴大完成。"]="Recovery partition rebuild and expansion complete.",
        ["目前 WinRE 指向其他分割區，不能繼續。"]="WinRE points to another partition. Continuing is blocked.",
        ["Windows 復原環境仍處於啟用狀態。"]="Windows Recovery is still enabled.",
        ["C 槽找不到暫放的 winre.wim；不可刪除復原分割區。"]="The staged winre.wim was not found on C. Recovery deletion is blocked.",
        ["C 槽暫放的 winre.wim 大小不符；不可刪除復原分割區。"]="The staged winre.wim size on C does not match. Recovery deletion is blocked.",
        ["原復原分割區含其他檔案，不能刪除。"]="The original recovery partition contains other files and cannot be deleted.",
        ["刪除後仍找到原復原分割區。"]="The original recovery partition remains after deletion.",
        ["Windows 可擴大上限不足。"]="The Windows expansion limit is too small.",
        ["目標右側未配置空間不符。"]="Unallocated space to the right of the target does not match.",
        ["擴大後讀回大小不符。"]="The expansion readback size does not match.",
        ["新復原分割區預定空間已變更。"]="The planned space for the new recovery partition changed.",
        ["新復原分割區讀回不符。"]="The new recovery partition readback does not match.",
        ["新復原分割區編號已變更。"]="The new recovery partition number changed.",
        ["新復原分割區格式或類型讀回不符。"]="The new recovery partition file system or type does not match.",
        ["WinRE 未啟用於新的復原分割區。"]="WinRE was not enabled on the new recovery partition.",
        ["最後磁碟配置讀回不符。"]="The final disk layout readback does not match.",
        ["無法判讀 Windows 復原環境狀態。"]="Windows Recovery state could not be parsed.",
        ["不符合單一標準復原分割區重建條件。"]="The layout does not meet the single standard recovery partition requirement.",
        ["磁碟或目標槽狀態不符合復原分割區重建條件。"]="The disk or target drive does not meet recovery rebuild conditions.",
        ["只支援單一 Windows 復原分割區；請先檢查多個復原或 OEM 配置。"]="Only one Windows recovery partition is supported. Check multiple recovery or OEM partitions.",
        ["右側不是可辨識的單一 NTFS Windows 復原分割區。"]="The partition to the right is not a recognized standard NTFS Windows Recovery partition.",
        ["復原分割區右側沒有可用的未配置空間。"]="No usable unallocated space exists to the right of the recovery partition.",
        ["未配置空間不足；需另外保留至少 1 GiB 建立復原分割區。"]="Insufficient unallocated space. At least 1 GiB must remain for the new recovery partition.",
        ["目前 Windows 的 WinRE 不在此復原分割區；不能修改其他 Windows 的復原分割區。"]="This partition does not hold the running Windows WinRE. Another Windows recovery partition cannot be modified.",
        ["已停用的 WinRE 無法確認屬於此復原分割區。"]="The disabled WinRE cannot be tied to this recovery partition.",
        ["復原分割區含有 OEM 工具或其他檔案；只支援標準 WinRE。"]="The recovery partition contains OEM tools or other files. Only standard WinRE is supported.",
        ["找不到 winre.wim；停止重建復原分割區。"]="winre.wim was not found. Recovery rebuild stopped.",
        ["winre.wim 超過新復原分割區可用容量。"]="winre.wim exceeds the usable capacity of the new recovery partition.",
        ["目前 Windows 系統槽可用空間不足，或 BitLocker 狀態不安全；無法暫放 winre.wim。"]="The running Windows drive lacks space or BitLocker is unsafe. winre.wim cannot be staged.",
        ["右側是 Windows 復原分割區；符合條件時可重建復原分割區並擴大。"]="A Windows recovery partition is on the right. When eligible, rebuild it and expand the drive.",
        ["右側有其他受保護分割區；未配置空間不相鄰，本工具不支援。"]="Another protected partition is on the right. Nonadjacent unallocated space is unsupported.",
        ["復原分割區重建服務無法使用。"]="Recovery rebuild service is unavailable.",
        ["無法確認目前 Windows 系統槽。"]="The running Windows drive could not be identified.",
        ["復原分割區重建暫停；請查看上方狀態並選擇繼續或重新啟用。"]="Recovery rebuild paused. Review the state above and choose Continue or Re-enable.",

    };
    public static string T(string zh)
    {
        if (!English) return zh;
        if (En.TryGetValue(zh, out var en)) return en;
        const string retry = " 請重新整理並確認目前磁碟狀態；若有新槽已建立，請勿重複執行。";
        if (zh.EndsWith(retry, StringComparison.Ordinal)) return T(zh[..^retry.Length]) + " Refresh and inspect the current layout before retrying. Do not repeat a completed creation.";
        if (zh.StartsWith("超過可壓縮上限；")) return "Shrink limit exceeded; leave sufficient free space on the source partition.";
        if (zh.StartsWith("右側是 "))
        {
            var right = zh["右側是 ".Length..].Split(" 槽。", 2)[0];
            var head = right == "另一個" ? "Another partition is on the right." : $"Drive {right} is on the right.";
            return $"{head} Back up the partition on the right first, delete it using “Delete partition” in this app, then return here to expand.";
        }
        if (zh.StartsWith("復原分割區重建停在 ")) return T("復原分割區重建暫停；請查看上方狀態並選擇繼續或重新啟用。");
        if (zh.StartsWith("執行停止：")) return "Operation stopped: " + zh[5..].Replace(" 請檢查目前磁碟狀態，勿重複執行已完成的步驟。", " Check the current disk layout; do not repeat completed steps.");
        if (zh.StartsWith("未完成操作仍保留：")) return "The incomplete operation remains: " + T(zh["未完成操作仍保留：".Length..]);
        if (zh.StartsWith("唯讀檢查無法完成：")) return "Read-only volume scan failed: " + zh[9..];
        if (zh.StartsWith("唯讀檢查 ") && zh.Contains(" 槽：", StringComparison.Ordinal))
        {
            var separator = zh.IndexOf(" 槽：", StringComparison.Ordinal);
            return $"Read-only check {zh[5..separator]}: {T(zh[(separator + 3)..])}";
        }
        if (zh.StartsWith("無法確認 ") && zh.Contains(" 槽 dirty bit：")) return "Could not check the volume dirty bit: " + zh[(zh.IndexOf('：') + 1)..];
        if (zh.StartsWith("唯讀檢查")) return "Read-only volume scan" + zh[4..];
        if (zh.StartsWith("正在讀取 ")) return "Reading " + zh[5..].Replace("分割區", "partition");
        if (zh.StartsWith("Windows Storage 暖機失敗：")) return "Windows Storage warmup failed: " + T(zh["Windows Storage 暖機失敗：".Length..]);
        if (zh.StartsWith("暖機超過 ") && zh.EndsWith(" 秒")) return "Warmup exceeded " + zh["暖機超過 ".Length..^" 秒".Length] + " seconds";
        if (zh.StartsWith("單項超過 ") && zh.EndsWith(" 秒")) return "Item exceeded " + zh["單項超過 ".Length..^" 秒".Length] + " seconds";
        return zh;
    }
    public static string F(string zh, params object?[] args) => string.Format(System.Globalization.CultureInfo.CurrentCulture, T(zh), args);

    public static string ScanMessage(PartitionTW.Core.ScanResult scan)
    {
        if (scan.Message.StartsWith("唯讀檢查無法完成：", StringComparison.Ordinal)) return scan.Message;
        var result = scan.Message switch
        {
            "NoErrorsFound" => "沒有發現錯誤",
            "ScanNeeded" => "需要再次掃描；發現需要修復的項目",
            "SpotFixNeeded" => "需要局部修復；發現需要修復的項目",
            "FullRepairNeeded" => "需要完整修復；發現需要修復的項目",
            "ErrorsFound" or "NeedsRepair" or "RepairNeeded" => "發現需要修復的項目",
            _ => "檢查結果無法辨識"
        };
        return $"唯讀檢查 {scan.Letter?.ToString() ?? $"#{scan.Partition}"} 槽：{result}";
    }
}
