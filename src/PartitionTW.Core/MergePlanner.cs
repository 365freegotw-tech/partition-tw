namespace PartitionTW.Core;

public enum MergeStepKind { DeleteRecovery, Move, RebuildRecovery, Expand }
public sealed record MergeStep(MergeStepKind Kind, int Partition, ulong SourceOffset, ulong DestinationOffset, ulong Size);
public sealed record MergePlan(int Disk, string DiskIdentity, int TargetPartition, ulong TargetOffset, ulong TargetSize,
    ulong AddedBytes, IReadOnlyList<FreeSpace> Selected, IReadOnlyList<MergeStep> Steps);
public sealed record MergePlanningResult(MergePlan? Plan, string Reason)
{
    public bool Allowed => Plan is not null;
}

public static class MergePlanner
{
    public static MergePlanningResult Plan(StorageSnapshot snapshot, int diskNumber, int targetNumber,
        IReadOnlyCollection<ulong> selectedFreeOffsets, char? systemDrive)
    {
        MergePlanningResult Deny(string reason) => new(null, reason);
        var disk = snapshot.Disks.SingleOrDefault(x => x.Number == diskNumber);
        var target = snapshot.Partitions.SingleOrDefault(x => x.DiskNumber == diskNumber && x.Number == targetNumber);
        if (disk is null || target is null) return Deny("找不到目標磁碟或分割區。");
        if (disk.Style != PartitionStyle.Gpt || disk.IsDynamic || disk.IsStorageSpaces || disk.IsRaid ||
            disk.IsOffline || disk.IsReadOnly || disk.ProbeError is not null || string.IsNullOrWhiteSpace(disk.Identity))
            return Deny("僅支援狀態正常、可寫入且識別碼已確認的 GPT 基本磁碟。");
        if (PartitionRules.IsProtected(target, systemDrive) || target.IsEncrypted || target.IsDirty ||
            target.DirtyError is not null || target.ProbeError is not null ||
            !target.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            return Deny("目標槽必須是狀態正常的 NTFS 槽，且不能啟用 BitLocker。");
        if (selectedFreeOffsets.Count == 0 || selectedFreeOffsets.Count != selectedFreeOffsets.Distinct().Count())
            return Deny("請勾選至少一塊未配置空間，且不要重複選取。");
        var frees = PartitionRules.FreeSpaces(snapshot, diskNumber)
            .Where(x => x.Offset >= target.Offset + target.Size && x.Size >= PartitionRules.MiB)
            .Select(x => x with { Size = x.Offset + x.Size == disk.Size ? x.Size - PartitionRules.MiB : x.Size })
            .Where(x => x.Size >= PartitionRules.MiB).ToArray();
        var chosen = frees.Where(x => selectedFreeOffsets.Contains(x.Offset)).OrderBy(x => x.Offset).ToArray();
        if (chosen.Length != selectedFreeOffsets.Count || chosen.Any(x => x.Offset % PartitionRules.MiB != 0 || x.Size % PartitionRules.MiB != 0))
            return Deny("所選空間已變更或未對齊 1 MiB，請重新讀取磁碟。");
        var lastEnd = chosen[^1].Offset + chosen[^1].Size;
        var intervening = frees.Where(x => x.Offset < lastEnd).ToArray();
        if (intervening.Length != chosen.Length || intervening.Where((x, i) => x.Offset != chosen[i].Offset).Any())
            return Deny("請一併勾選目標槽與最遠所選空間之間的所有未配置空間。");
        var between = snapshot.Partitions.Where(x => x.DiskNumber == diskNumber && x.Offset >= target.Offset + target.Size && x.Offset < lastEnd)
            .OrderBy(x => x.Offset).ToArray();
        if (between.Any(x => x.Offset % PartitionRules.MiB != 0 || x.Size % PartitionRules.MiB != 0))
            return Deny("中間分割區未對齊 1 MiB，不能安全搬移。");
        var recoveries = between.Where(PartitionRules.IsRecovery).ToArray();
        if (recoveries.Length > 1 || recoveries.Length == 1 && recoveries[0].Offset != target.Offset + target.Size)
            return Deny("只支援緊接在目標槽右側的單一標準 Windows 復原分割區。");
        foreach (var p in between.Where(x => !PartitionRules.IsRecovery(x)))
        {
            if (PartitionRules.IsEfi(p) || PartitionRules.IsMsr(p) || p.IsOem || p.IsSystem || PartitionRules.IsWindows(p, systemDrive) || p.IsPageFile ||
                p.IsEncrypted || p.IsDirty || p.DirtyError is not null || p.OtherWindows || p.ProbeError is not null ||
                PartitionRules.IsProtected(p, systemDrive) || !p.Letter.HasValue ||
                !p.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                return Deny(string.Format("{0} 槽不能搬移：系統、OEM、其他 Windows、BitLocker、分頁檔或磁碟狀態不符合條件。", p.Letter?.ToString() ?? $"#{p.Number}"));
        }
        if (recoveries.Length == 1 && (recoveries[0].IsOem || recoveries[0].IsEncrypted || recoveries[0].ProbeError is not null ||
            recoveries[0].Letter.HasValue || !recoveries[0].FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase)))
            return Deny("復原分割區不是可重建的標準 NTFS WinRE 分割區。");
        var totalFree = chosen.Aggregate(0UL, (sum, x) => checked(sum + x.Size));
        var recoverySize = recoveries.Length == 1 ? Math.Max(recoveries[0].Size, PartitionRules.GiB) : 0;
        var recoveryGrowth = recoveries.Length == 1 ? recoverySize - recoveries[0].Size : 0;
        if (totalFree <= recoveryGrowth) return Deny("未配置空間不足，無法保留至少 1 GiB 的復原分割區。");
        var added = totalFree - recoveryGrowth;
        var steps = new List<MergeStep>();
        if (recoveries.Length == 1)
            steps.Add(new(MergeStepKind.DeleteRecovery, recoveries[0].Number, recoveries[0].Offset, 0, recoveries[0].Size));
        foreach (var p in between.Where(x => !PartitionRules.IsRecovery(x)).Reverse())
        {
            var shift = chosen.Where(x => x.Offset >= p.Offset + p.Size).Aggregate(0UL, (sum, x) => checked(sum + x.Size));
            if (shift == 0) return Deny("中間分割區右側沒有足夠的未配置空間。");
            steps.Add(new(MergeStepKind.Move, p.Number, p.Offset, checked(p.Offset + shift), p.Size));
        }
        if (recoveries.Length == 1)
            steps.Add(new(MergeStepKind.RebuildRecovery, recoveries[0].Number, recoveries[0].Offset,
                checked(recoveries[0].Offset + added), recoverySize));
        steps.Add(new(MergeStepKind.Expand, target.Number, target.Offset, target.Offset, checked(target.Size + added)));
        return new(new(diskNumber, disk.Identity!, targetNumber, target.Offset, target.Size, added, chosen, steps), "");
    }
}
