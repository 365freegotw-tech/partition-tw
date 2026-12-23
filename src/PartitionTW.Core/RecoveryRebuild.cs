using System.Text.RegularExpressions;

namespace PartitionTW.Core;

public sealed record WinReInfo(bool Enabled, string Location, int? Disk, int? Partition)
{
    public static WinReInfo Parse(string output)
    {
        var state = Regex.Match(output, @"(?im)^\s*Windows\s*RE\s*(?:status|狀態|状态)\s*[:：]\s*(Enabled|Disabled|已啟用|已启用|啟用|启用|已停用|已禁用|停用|禁用)");
        if (!state.Success) throw new InvalidOperationException("無法判讀 Windows 復原環境狀態。");
        var enabled = state.Groups[1].Value is "Enabled" or "已啟用" or "已启用" or "啟用" or "启用";
        var path = Regex.Match(output, @"(?i)\\\\\?\\GLOBALROOT\\device\\harddisk(?<disk>\d+)\\partition(?<part>\d+)\\Recovery\\WindowsRE");
        return new(enabled, path.Value, path.Success ? int.Parse(path.Groups["disk"].Value) : null,
            path.Success ? int.Parse(path.Groups["part"].Value) : null);
    }
    public bool PointsTo(int disk, int partition) => Disk == disk && Partition == partition;
}

public interface IRecoveryProvider
{
    string WinReInfo();
    ulong WinReImageSize(string location); // Empty location means the staged image in the running Windows directory.
    // SHA-256 (hex) of winre.wim at the same locations as WinReImageSize.
    string WinReImageSha256(string location);
    bool StandardRecoveryOnly(int disk, int partition);
    void DisableWinRe();
    void StageWinReImage(int disk, int partition);
    // Forces the staged winre.wim and the system volume's file system metadata to physical disk (Win32
    // FlushFileBuffers). Called before the old recovery partition is deleted; throws when the flush fails.
    // Returns a short description for the log, such as "volume=C: file=flushed".
    string FlushStagedWinRe();
    void EnableWinRe();
    void DeleteRecovery(int disk, int partition, ulong offset, ulong size, string diskIdentity);
    int CreateRecovery(int disk, ulong offset, ulong size);
    void PrepareRecovery(int disk, int partition);
    void RegisterRecovery(int disk, int partition);
}

public sealed record RecoveryPlan(OperationRequest Request, int RecoveryPartition, ulong RecoveryOffset, ulong RecoverySize,
    ulong NewRecoveryOffset, ulong NewRecoverySize, ulong SourceOffset, ulong SourceSize, string DiskIdentity,
    int WindowsDisk, int WindowsPartition, ulong ImageBytes = 0, string? ImageSha256 = null);
public sealed record PendingRecovery(RecoveryPlan Plan, string Stage, int? CreatedPartition = null, string? Failure = null, string? FailureCode = null);
public interface IPendingRecoveryStore
{
    PendingRecovery? Load();
    void Save(PendingRecovery pending);
    void Clear();
}

public static class RecoveryRebuild
{
    public static bool TryGeometry(StorageSnapshot snapshot, OperationRequest request, char? systemDrive, out RecoveryPlan? plan, out string reason) =>
        TryGeometry(snapshot, request, systemDrive, out plan, out reason, out _);

    public static bool TryGeometry(StorageSnapshot snapshot, OperationRequest request, char? systemDrive,
        out RecoveryPlan? plan, out string reason, out ulong maxBytes)
    {
        plan = null;
        maxBytes = 0;
        reason = "請選擇要擴大的分割區，並輸入正整數 MiB 的大小。";
        if (request.Kind != Operation.Expand || request.SourcePartition == 0 || request.Bytes == 0 || request.Bytes % PartitionRules.MiB != 0) return false;
        var disk = snapshot.Disks.SingleOrDefault(x => x.Number == request.DiskNumber);
        var source = snapshot.Partitions.SingleOrDefault(x => x.DiskNumber == request.DiskNumber && x.Number == request.SourcePartition);
        if (disk is null || source is null) { reason = "找不到磁碟或目標槽，請重新整理。"; return false; }
        if (disk.ProbeError is not null) { reason = $"磁碟狀態無法確認：{disk.ProbeError}"; return false; }
        if (disk.Style is not (PartitionStyle.Gpt or PartitionStyle.Mbr) || disk.IsDynamic || disk.IsStorageSpaces || disk.IsRaid ||
            disk.BusType.Equals("Spaces", StringComparison.OrdinalIgnoreCase) || disk.BusType.Equals("RAID", StringComparison.OrdinalIgnoreCase))
        { reason = "只支援基本 GPT／MBR 磁碟；不支援動態磁碟、Storage Spaces 或 RAID。"; return false; }
        if (disk.IsOffline || disk.IsReadOnly) { reason = "磁碟離線或唯讀，不能重建復原分割區。"; return false; }
        if (string.IsNullOrWhiteSpace(disk.Identity)) { reason = "無法確認磁碟識別，請重新整理。"; return false; }
        if (source.ProbeError is not null) { reason = $"目標槽狀態無法確認：{source.ProbeError}"; return false; }
        if (PartitionRules.IsProtected(source, systemDrive)) { reason = "目標槽是受保護分割區，不能擴大。"; return false; }
        if (source.IsEncrypted) { reason = "目標槽 BitLocker 已啟用或尚未解密。"; return false; }
        if (source.IsDirty || source.DirtyError is not null) { reason = $"目標槽需要修復或 dirty bit 無法確認：{source.DirtyError}"; return false; }
        if (!source.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) || !source.Letter.HasValue)
        { reason = "目標槽必須是有磁碟代號的 NTFS 分割區。"; return false; }
        var allRecovery = snapshot.Partitions.Where(PartitionRules.IsRecovery).ToArray();
        if (allRecovery.Length != 1) { reason = "只支援單一 Windows 復原分割區；請先檢查多個復原或 OEM 配置。"; return false; }
        var recovery = allRecovery[0];
        if (recovery.DiskNumber != disk.Number || recovery.Offset != source.Offset + source.Size)
        { reason = "Windows 復原分割區必須緊接在目標槽右側，且位於同一顆磁碟。"; return false; }
        if (recovery.ProbeError is not null) { reason = $"復原分割區資訊無法確認：{recovery.ProbeError}"; return false; }
        if (!recovery.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
        { reason = $"復原分割區必須是 NTFS；Windows 回報：{(string.IsNullOrWhiteSpace(recovery.FileSystem) ? "未取得檔案系統，請重新讀取磁碟" : recovery.FileSystem)}。"; return false; }
        if (recovery.IsOem) { reason = "復原分割區包含 OEM 配置，不能自動重建。"; return false; }
        if (recovery.IsEncrypted || recovery.IsDirty || recovery.DirtyError is not null || recovery.IsReadOnly || recovery.IsOffline)
        { reason = "復原分割區已加密、需要修復、唯讀或離線，不能重建。"; return false; }
        if (recovery.Letter.HasValue) { reason = "復原分割區有磁碟代號；請先確認其用途，不能自動重建。"; return false; }
        // Hidden and NoDefaultDriveLetter are normal for WinRE, and some Windows providers omit the latter.
        if (recovery.Size == 0 || recovery.Offset % PartitionRules.MiB != 0 || recovery.Size % PartitionRules.MiB != 0)
        { reason = "復原分割區起點與大小必須對齊 1 MiB，且大小不能為零。"; return false; }
        var windows = snapshot.Partitions.SingleOrDefault(x => systemDrive.HasValue && x.Letter.HasValue &&
            char.ToUpperInvariant(x.Letter.Value) == char.ToUpperInvariant(systemDrive.Value));
        if (windows is null || PartitionRules.IsProtected(windows, systemDrive))
        { reason = "無法確認目前 Windows 系統槽；請確認 SystemDrive 與磁碟讀取結果。"; return false; }
        var free = PartitionRules.FreeSpaces(snapshot, disk.Number).SingleOrDefault(x => x.Offset == recovery.Offset + recovery.Size);
        if (free is null || free.Size < PartitionRules.MiB) { reason = "復原分割區右側沒有可用的未配置空間。"; return false; }
        var reserve = Math.Max(recovery.Size, PartitionRules.GiB);
        var intervalEnd = (free.Offset + free.Size) / PartitionRules.MiB * PartitionRules.MiB;
        if (intervalEnd == disk.Size / PartitionRules.MiB * PartitionRules.MiB) intervalEnd -= PartitionRules.MiB;
        if (intervalEnd < reserve || intervalEnd - reserve <= recovery.Offset)
        { reason = "可用上限：0.0 GiB；空間不足以保留至少 1 GiB 的復原分割區。"; return false; }
        var newOffset = intervalEnd - reserve;
        maxBytes = newOffset - recovery.Offset;
        if (request.Bytes > maxBytes)
        { reason = $"超過可用上限：{maxBytes / (decimal)PartitionRules.GiB:F1} GiB（{maxBytes / (double)PartitionRules.MiB:F1} MiB）；已扣除保留的復原分割區。請輸入此上限或更小的大小。"; return false; }
        plan = new(request with { RebuildRecovery = true }, recovery.Number, recovery.Offset, recovery.Size,
            newOffset, reserve, source.Offset, source.Size, disk.Identity!, windows.DiskNumber, windows.Number);
        reason = "";
        return true;
    }

    public static string Preflight(StorageSnapshot snapshot, RecoveryPlan plan, IRecoveryProvider provider, char? systemDrive, out ulong imageSize) =>
        Preflight(snapshot, plan, provider, systemDrive, out imageSize, out _);

    public static string Preflight(StorageSnapshot snapshot, RecoveryPlan plan, IRecoveryProvider provider, char? systemDrive, out ulong imageSize, out string? imageSha256)
    {
        imageSize = 0;
        imageSha256 = null;
        var info = WinReInfo.Parse(provider.WinReInfo());
        if (info.Enabled && !info.PointsTo(plan.Request.DiskNumber, plan.RecoveryPartition))
            return "目前 Windows 的 WinRE 不在此復原分割區；不能修改其他 Windows 的復原分割區。";
        if (!info.Enabled && (info.Location.Length > 0 && !info.PointsTo(plan.Request.DiskNumber, plan.RecoveryPartition) ||
            info.Location.Length == 0 && (plan.Request.DiskNumber != plan.WindowsDisk || plan.Request.SourcePartition != plan.WindowsPartition)))
            return "已停用的 WinRE 無法確認屬於此復原分割區。";
        if (!provider.StandardRecoveryOnly(plan.Request.DiskNumber, plan.RecoveryPartition))
            return "復原分割區含有 OEM 工具或其他檔案；只支援標準 WinRE。";
        imageSize = provider.WinReImageSize(info.Enabled ? info.Location : "");
        if (imageSize == 0) return "找不到 winre.wim；停止重建復原分割區。";
        if (imageSize + 128 * PartitionRules.MiB > plan.NewRecoverySize)
            return "winre.wim 超過新復原分割區可用容量。";
        var system = snapshot.Partitions.SingleOrDefault(x => PartitionRules.IsWindows(x, systemDrive) && x.Letter == systemDrive);
        if (system is null || system.IsEncrypted || system.FreeBytes < imageSize + 100 * PartitionRules.MiB)
            return "目前 Windows 系統槽可用空間不足，或 BitLocker 狀態不安全；無法暫放 winre.wim。";
        imageSha256 = WinReImage.Normalize(provider.WinReImageSha256(info.Enabled ? info.Location : ""));
        if (imageSha256 is null) return "無法計算 winre.wim 的雜湊，已停止。";
        return "";
    }
}
