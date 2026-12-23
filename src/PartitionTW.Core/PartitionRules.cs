using System.Globalization;

namespace PartitionTW.Core;

public static class PartitionRules
{
    public const ulong MinVisibleFreeSpace = 16 * MiB;
    public static bool IsVisibleFreeSpace(ulong size) => size >= MinVisibleFreeSpace;
    public static bool IsExtended(PartitionInfo p) => p.MbrType is 0x05 or 0x0F or 0x85;
    private static string GptGuid(PartitionInfo p) => (p.GptType ?? "").Trim('{', '}');
    public static bool IsEfi(PartitionInfo p) =>
        GptGuid(p).Equals("c12a7328-f81f-11d2-ba4b-00a0c93ec93b", StringComparison.OrdinalIgnoreCase) || p.MbrType == 0xEF;
    public static bool IsMsr(PartitionInfo p) =>
        GptGuid(p).Equals("e3c9e316-0b5c-4db8-817d-f92df00215ae", StringComparison.OrdinalIgnoreCase);
    public static bool IsRecovery(PartitionInfo p) =>
        GptGuid(p).Equals("de94bba4-06d1-4d40-a16a-bfd50179d6ac", StringComparison.OrdinalIgnoreCase) || p.MbrType == 0x27;
    public static bool IsSystemReserved(PartitionInfo p, char? systemDrive = null) =>
        !IsEfi(p) && !IsMsr(p) && !IsRecovery(p) && !IsWindows(p, systemDrive) &&
        (p.IsSystem || (p.IsActive && !p.Letter.HasValue) ||
         GptGuid(p).Equals("21686148-6449-6e6f-744e-656564454649", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(p.Label, "System Reserved", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(p.Label, "系統保留", StringComparison.OrdinalIgnoreCase));
    public static bool IsBootRequiredPartition(PartitionInfo p, char? systemDrive = null) =>
        IsEfi(p) || IsMsr(p) || IsRecovery(p) || IsSystemReserved(p, systemDrive);
    private const string BasicDataGuid = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7";
    // A letterless GPT Basic Data partition that is protected only because it is hidden or has no default
    // drive letter (for example the volume a merge temporarily fences while it is moved). It stays
    // protected; this only decides that the disk bar must not call it a system or recovery partition.
    public static bool IsHiddenDataPartition(PartitionInfo p, char? systemDrive = null) =>
        !p.Letter.HasValue && GptGuid(p).Equals(BasicDataGuid, StringComparison.OrdinalIgnoreCase) && (p.IsHidden || p.NoDefaultDriveLetter) &&
        !p.IsSystem && !p.IsBoot && !p.IsOem && !p.IsActive && !IsExtended(p) && !IsSystemReserved(p, systemDrive) &&
        (p.GptAttributes & 1UL) == 0 && string.IsNullOrWhiteSpace(p.ProbeError);
    public static string ProtectedSegmentName(PartitionInfo p, char? systemDrive = null) =>
        IsHiddenDataPartition(p, systemDrive) ? "隱藏資料槽" : "系統／復原";
    public static string PartitionTypeName(PartitionInfo p, char? systemDrive = null) =>
        IsEfi(p) ? "EFI 系統分割區" :
        IsMsr(p) ? "MSR 保留分割區" :
        IsRecovery(p) ? "復原分割區" :
        IsExtended(p) ? "延伸分割區" :
        IsSystemReserved(p, systemDrive) ? "系統保留分割區" :
        p.Letter?.ToString() ?? $"#{p.Number}";
    public static string FormatSize(ulong bytes) => bytes >= GiB
        ? $"{bytes / (double)GiB:F1} GiB"
        : $"{(bytes == 0 ? 0 : Math.Max(1, Math.Round(bytes / (double)MiB, MidpointRounding.AwayFromZero))):F1} MB";
    public static (bool Size, bool NewVolumeFields) VisibleFields(Operation kind) =>
        (kind is Operation.Create or Operation.Expand, kind == Operation.Create);
    public static string DefaultActionText(Operation kind) => kind switch
    {
        Operation.Create => "切出新槽",
        Operation.Expand => "合併／擴大",
        Operation.Delete => "刪除分割區",
        Operation.Format => "格式化資料槽",
        _ => "執行"
    };
    public static string ActionButtonText(Operation mode, OperationRequest? preview = null, PartitionInfo? source = null, Func<string, string>? translate = null)
    {
        var t = translate ?? (static x => x);
        if (preview is null) return t(DefaultActionText(mode));
        var gib = preview.Bytes / (double)GiB;
        return preview.Kind switch
        {
            Operation.Delete => string.Format(CultureInfo.CurrentCulture, t("刪除 {0} 槽"), source?.Letter),
            Operation.Format => string.Format(CultureInfo.CurrentCulture, t("格式化 {0} 槽"), source?.Letter),
            Operation.Expand => string.Format(CultureInfo.CurrentCulture, t("擴大 {0} 槽 {1:F1} GiB"), source?.Letter, gib),
            _ => source is null
                ? string.Format(CultureInfo.CurrentCulture, t("建立 {0:F1} GiB 新槽"), gib)
                : string.Format(CultureInfo.CurrentCulture, t("壓縮 {0} 槽，切出 {1:F1} GiB"), source.Letter, gib)
        };
    }
    public static string TargetDisplayText(StorageSnapshot s, TargetChoice target, Operation kind, char? systemDrive = null, Func<string, string>? translate = null)
    {
        var t = translate ?? (static x => x);
        var sizeText = FormatSize(target.Size);
        if (target.IsFree)
        {
            var diskError = s.Disks.Single(x => x.Number == target.DiskNumber).ProbeError;
            var reason = diskError is not null ? t(diskError) : (!s.UsedLettersKnown ? t("磁碟代號狀態無法確認，不能建立新槽。") : null);
            return $"{t("磁碟")} {target.DiskNumber} · {t("未配置")} · {sizeText}{(reason is null ? "" : " · " + t("無法操作") + "：" + reason)}";
        }
        var part = s.Partitions.Single(x => x.DiskNumber == target.DiskNumber && x.Number == target.PartitionNumber);
        var other = target.IsSelectable && part.OtherWindows && target.Letter != systemDrive;
        var suffix = "";
        if (!target.IsSelectable)
        {
            var diskError = s.Disks.Single(x => x.Number == target.DiskNumber).ProbeError;
            if (!string.IsNullOrWhiteSpace(diskError) || !string.IsNullOrWhiteSpace(part.ProbeError))
                suffix = " · " + t("無法操作") + "：" + t((diskError ?? part.ProbeError)!);
            else if (IsBootRequiredPartition(part, systemDrive))
                suffix = " · " + t("開機必要，不能操作");
            else if (IsWindows(part, systemDrive) && kind is Operation.Delete or Operation.Format && !part.IsDirty && !part.IsEncrypted && string.IsNullOrWhiteSpace(part.DirtyError))
                suffix = " · " + t("目前系統槽，不能刪除或格式化（可切出新槽或合併）");
            else if (!string.IsNullOrWhiteSpace(part.DirtyError))
                suffix = " · " + t("無法操作") + "：" + t(part.DirtyError!);
            else if (part.IsDirty)
                suffix = " · " + t("無法操作") + "：" + t("卷的 dirty bit 已設定，請先在 Windows 修復。");
            else if (part.IsEncrypted && !IsProtected(part, systemDrive))
                suffix = " · " + t("無法操作") + "：" + t("BitLocker 已啟用、正在加密，或狀態無法確認。");
            else if (kind == Operation.Create && !s.UsedLettersKnown)
                suffix = " · " + t("無法操作") + "：" + t("磁碟代號狀態無法確認，不能建立新槽。");
            else
                suffix = " · " + t("受保護");
        }
        else if (other)
        {
            suffix = " · " + t("其他系統槽");
        }
        return $"{t("磁碟")} {target.DiskNumber} · {t(target.Name)} · {sizeText}{suffix}";
    }
    public static int PrimaryPartitionCount(StorageSnapshot s, int diskNumber) => s.Partitions.Count(p => p.DiskNumber == diskNumber && p.IsPrimary && !IsExtended(p) &&
        !s.Partitions.Any(container => container.DiskNumber == diskNumber && IsExtended(container) && p.Offset >= container.Offset && p.Offset + p.Size <= container.Offset + container.Size));
    public const ulong MiB = 1024UL * 1024;
    public const ulong GiB = 1024UL * MiB;
    private static readonly HashSet<string> BlockedGpt = new(StringComparer.OrdinalIgnoreCase)
    {
        "c12a7328-f81f-11d2-ba4b-00a0c93ec93b", // EFI
        "e3c9e316-0b5c-4db8-817d-f92df00215ae", // MSR
        "de94bba4-06d1-4d40-a16a-bfd50179d6ac", // recovery
        "21686148-6449-6e6f-744e-656564454649", // BIOS boot
        "5808c8aa-7e8f-42e0-85d2-e1e90434cfb3", // LDM metadata
        "af9b60a0-1431-4f62-bc68-3311714a69ad"  // LDM data
    };
    private static readonly HashSet<int> BlockedMbr = [0x27, 0xEF, 0x42, 0x12, 0xDE, 0xEE];
    public static bool IsWindows(PartitionInfo p, char? systemDrive) => p.IsBoot ||
        (p.Letter.HasValue && systemDrive.HasValue && char.ToUpperInvariant(p.Letter.Value) == char.ToUpperInvariant(systemDrive.Value));
    public static bool IsProtectedForDestruction(PartitionInfo p, char? systemDrive) =>
        IsWindows(p, systemDrive) || p.IsSystem || p.IsBoot || p.IsPageFile || IsProtected(p, systemDrive) || p.IsEncrypted || p.IsDirty || !string.IsNullOrWhiteSpace(p.DirtyError);
    public static bool IsProtected(PartitionInfo p, char? systemDrive = null)
    {
        var gpt = (p.GptType ?? "").Trim('{', '}');
        return (p.IsSystem && !IsWindows(p, systemDrive)) || p.IsHidden || p.IsReadOnly || p.IsOffline ||
            p.NoDefaultDriveLetter || p.IsOem || (p.IsActive && !IsWindows(p, systemDrive)) || BlockedGpt.Contains(gpt) ||
            BlockedMbr.Contains(p.MbrType) ||
            (gpt.Length > 0 && !gpt.Equals("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7", StringComparison.OrdinalIgnoreCase)) ||
            (p.MbrType != 0 && p.MbrType != 0x07) || IsExtended(p) || !string.IsNullOrWhiteSpace(p.ProbeError);
    }

    public static bool CanRetryDisk(DiskInfo disk, bool running = false) => !running;

    public static bool CanSelect(PartitionInfo p, Operation kind, char? systemDrive = null) =>
        !p.IsDirty && !p.IsEncrypted && string.IsNullOrWhiteSpace(p.DirtyError) &&
        (kind is Operation.Delete or Operation.Format ? !IsProtectedForDestruction(p, systemDrive) : !IsProtected(p, systemDrive));

    public static IReadOnlyList<TargetChoice> Targets(StorageSnapshot s, Operation kind, char? systemDrive = null)
    {
        var result = new List<TargetChoice>();
        foreach (var d in s.Disks)
        {
            if (!string.IsNullOrWhiteSpace(d.ProbeError)) continue;
            foreach (var p in s.Partitions.Where(x => x.DiskNumber == d.Number).OrderBy(x => x.Offset))
            {
                var selectable = (kind != Operation.Create || s.UsedLettersKnown) && CanSelect(p, kind, systemDrive);
                result.Add(new(d.Number, p.Number, p.Offset, p.Size, p.Letter, PartitionTypeName(p, systemDrive), selectable, false));
            }
            if (kind == Operation.Create)
                foreach (var free in FreeSpaces(s, d.Number).Where(x => x.Offset >= MiB && x.Size >= MiB))
                    result.Add(new(d.Number, 0, free.Offset, free.Size, null, "未配置", s.UsedLettersKnown, true));
        }
        return result;
    }

    public static IReadOnlyList<TargetChoice> VisibleTargets(StorageSnapshot s, Operation kind, char? systemDrive = null) =>
        Targets(s, kind, systemDrive).Where(x => !x.IsFree || IsVisibleFreeSpace(x.Size)).ToArray();

    public static TargetChoice? PreferredTarget(IReadOnlyList<TargetChoice> targets, int? disk, ulong? offset, bool deleted = false)
    {
        var available = targets.Where(x => x.IsSelectable).ToArray();
        if (disk is null || offset is null) return available.FirstOrDefault();
        var same = available.FirstOrDefault(x => x.DiskNumber == disk && x.Offset == offset);
        if (same is not null) return same;
        var left = deleted ? targets.Where(x => x.DiskNumber == disk && x.Offset < offset).MaxBy(x => x.Offset) : null;
        return left is { IsSelectable: true } ? left : available.FirstOrDefault();
    }

    public static IReadOnlyList<FreeSpace> FreeSpaces(StorageSnapshot s, int diskNumber)
    {
        var disk = s.Disks.Single(x => x.Number == diskNumber);
        if (!string.IsNullOrWhiteSpace(disk.ProbeError)) return [];
        var result = new List<FreeSpace>();
        ulong cursor = 0;
        foreach (var p in s.Partitions.Where(x => x.DiskNumber == diskNumber).OrderBy(x => x.Offset))
        {
            if (p.Offset > cursor) result.Add(new(diskNumber, cursor, p.Offset - cursor));
            cursor = Math.Max(cursor, checked(p.Offset + p.Size));
        }
        if (disk.Size > cursor) result.Add(new(diskNumber, cursor, disk.Size - cursor));
        return result;
    }

    public static IReadOnlyList<LayoutSegment> Layout(StorageSnapshot s, int diskNumber, OperationRequest? after = null, char? systemDrive = null)
    {
        var disk = s.Disks.Single(x => x.Number == diskNumber);
        if (!string.IsNullOrWhiteSpace(disk.ProbeError))
            return [new(0, disk.Size, "無法讀取，資料未變更", true, false, false, true)];
        var parts = s.Partitions.Where(x => x.DiskNumber == diskNumber).OrderBy(x => x.Offset)
            .Select(x => new LayoutSegment(x.Offset, x.Size, IsExtended(x) ? "延伸分割區" : x.Letter?.ToString() ?? (IsProtected(x, systemDrive) ? ProtectedSegmentName(x, systemDrive) : $"#{x.Number}"), IsProtected(x, systemDrive), false, IsExtended(x))).ToList();
        if (after is not null)
        {
            var source = s.Partitions.SingleOrDefault(x => x.DiskNumber == diskNumber && x.Number == after.SourcePartition);
            if (after.RebuildRecovery && RecoveryRebuild.TryGeometry(s, after, systemDrive, out var rebuild, out _))
            {
                parts.RemoveAll(x => x.Offset == rebuild!.RecoveryOffset);
                parts.Add(new(rebuild!.NewRecoveryOffset, rebuild.NewRecoverySize, "系統／復原", true, false));
            }
            if (source is not null)
            {
                var index = parts.FindIndex(x => x.Offset == source.Offset);
                if (after.Kind == Operation.Delete) parts.RemoveAt(index);
                else if (after.Kind is Operation.Create or Operation.Expand)
                    parts[index] = parts[index] with { Size = after.Kind == Operation.Create ? source.Size - after.Bytes : source.Size + after.Bytes };
            }
            if (after.Kind == Operation.Create)
                parts.Add(new(source is null ? after.Offset : source.Offset + source.Size - after.Bytes, after.Bytes, after.Letter?.ToString() ?? "新槽", false, false));
        }
        var result = new List<LayoutSegment>();
        ulong cursor = 0;
        foreach (var p in parts.OrderBy(x => x.Offset))
        {
            if (p.Offset > cursor) result.Add(new(cursor, p.Offset - cursor, "未配置", false, true));
            result.Add(p);
            cursor = Math.Max(cursor, checked(p.Offset + p.Size));
        }
        if (disk.Size > cursor) result.Add(new(cursor, disk.Size - cursor, "未配置", false, true));
        return result;
    }

    public static IReadOnlyList<LayoutPlacement> LayoutPositions(StorageSnapshot s, int diskNumber, double width, OperationRequest? after = null, char? systemDrive = null)
    {
        var disk = s.Disks.Single(x => x.Number == diskNumber);
        if (disk.Size == 0) return [];
        var segments = Layout(s, diskNumber, after, systemDrive);
        return segments.Select(p => new LayoutPlacement(p, width * p.Offset / disk.Size, width * p.Size / disk.Size,
            segments.Any(container => container.IsContainer && !p.IsContainer && p.Offset >= container.Offset && p.Offset + p.Size <= container.Offset + container.Size))).ToArray();
    }

    public static IReadOnlyList<char> AvailableLetters(StorageSnapshot s)
    {
        if (!s.UsedLettersKnown) return [];
        var used = s.Partitions.Where(p => p.Letter.HasValue).Select(p => char.ToUpperInvariant(p.Letter!.Value))
            .Concat((s.UsedLetters ?? []).Select(char.ToUpperInvariant)).ToHashSet();
        return Enumerable.Range('D', 'Z' - 'D' + 1).Select(x => (char)x).Where(x => !used.Contains(x)).ToArray();
    }

    public static Validation Check(StorageSnapshot s, OperationRequest r, char? systemDrive)
    {
        var disk = s.Disks.SingleOrDefault(x => x.Number == r.DiskNumber);
        if (disk is null) return new(false, "找不到指定磁碟，請重新整理。");
        if (!string.IsNullOrWhiteSpace(disk.ProbeError)) return new(false, $"磁碟狀態無法確認：{disk.ProbeError}");
        if (disk.IsOffline || disk.IsReadOnly) return new(false, "磁碟離線或唯讀，不能操作。");
        if (disk.IsDynamic) return new(false, "動態磁碟不支援。");
        if (disk.IsStorageSpaces || disk.BusType.Equals("Spaces", StringComparison.OrdinalIgnoreCase)) return new(false, "Storage Spaces 不支援。");
        if (disk.IsRaid || disk.BusType.Equals("RAID", StringComparison.OrdinalIgnoreCase)) return new(false, "RAID 磁碟不支援。");
        if (disk.Style is not (PartitionStyle.Gpt or PartitionStyle.Mbr)) return new(false, "磁碟分割格式不支援。");
        if (r.Kind is Operation.Delete or Operation.Format)
        {
            var target = s.Partitions.SingleOrDefault(x => x.DiskNumber == r.DiskNumber && x.Number == r.SourcePartition);
            if (target is null) return new(false, "找不到指定分割區，請重新整理。");
            if (!string.IsNullOrWhiteSpace(target.ProbeError)) return new(false, $"分割區狀態無法確認：{target.ProbeError}");
            if (IsWindows(target, systemDrive)) return new(false, "目前系統槽，不能刪除或格式化（可切出新槽或合併）");
            if (IsBootRequiredPartition(target, systemDrive)) return new(false, "開機必要，不能操作");
            if (IsProtectedForDestruction(target, systemDrive)) return new(false, "目前系統槽、分頁檔或受保護分割區不能刪除或格式化。");
            if (!target.Letter.HasValue) return new(false, "資料槽需要磁碟代號，才能確認內容。");
            return new(true, "");
        }
        if (r.Bytes == 0 || r.Bytes % MiB != 0) return new(false, "大小須為正整數 MiB。");
        if (r.Kind == Operation.Create)
        {
            if (!s.UsedLettersKnown) return new(false, "磁碟代號狀態無法確認，不能建立新槽。");
            if (r.Label.Length > 32 || r.Label.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0)
                return new(false, "標籤不符合 Windows 命名規則。");
            if (!r.Letter.HasValue || !AvailableLetters(s).Contains(char.ToUpperInvariant(r.Letter.Value)))
                return new(false, "請選擇可用的磁碟代號。");
            if (disk.Style == PartitionStyle.Mbr && PrimaryPartitionCount(s, disk.Number) >= 4)
                return new(false, "MBR 磁碟已有 4 個主要分割區；轉成 GPT 需另行處理，本工具不提供轉換。");
        }
        PartitionInfo? p = null;
        if (r.SourcePartition != 0)
        {
            p = s.Partitions.SingleOrDefault(x => x.DiskNumber == r.DiskNumber && x.Number == r.SourcePartition);
            if (p is null) return new(false, "找不到指定分割區，請重新整理。");
            if (!string.IsNullOrWhiteSpace(p.ProbeError)) return new(false, $"分割區狀態無法確認：{p.ProbeError}");
            if (IsProtected(p, systemDrive)) return new(false, "這是系統保留、隱藏、復原或 OEM 分割區，不能操作。");
            if (p.IsEncrypted) return new(false, "BitLocker 已啟用、正在加密，或狀態無法確認。");
            if (!string.IsNullOrWhiteSpace(p.DirtyError)) return new(false, $"無法確認 {p.Letter} 槽 dirty bit：{p.DirtyError}");
            if (p.IsDirty) return new(false, "卷的 dirty bit 已設定，請先在 Windows 修復。");
            if (!p.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase)) return new(false, "只支援調整 NTFS 分割區。");
            if (!p.Letter.HasValue) return new(false, "來源分割區需要磁碟代號，才能確認卷狀態。");
        }
        if (r.Kind == Operation.Create)
        {
            if (p is null)
            {
                if (disk.Style == PartitionStyle.Mbr && s.Partitions.Any(x => x.DiskNumber == disk.Number && IsExtended(x) && r.Offset >= x.Offset && r.Offset < x.Offset + x.Size))
                    return new(false, "延伸分割區內的未配置空間暫不支援操作。");
                var free = FreeSpaces(s, disk.Number).SingleOrDefault(x => x.Offset <= r.Offset && r.Offset - x.Offset < x.Size);
                if (free is null || free.Offset < MiB) return new(false, "找不到指定未配置空間，請重新整理。");
                var offset = checked((r.Offset + MiB - 1) / MiB * MiB);
                var max = offset < free.Offset + free.Size ? (free.Size - (offset - free.Offset)) / MiB * MiB : 0;
                return r.Bytes <= max ? new(true, "", max, offset) : new(false, "超過未配置空間大小。", max);
            }
            var reserve = Math.Max(20 * GiB, (ulong)Math.Ceiling((p.Size - p.FreeBytes) * 0.15));
            var byFree = p.FreeBytes > reserve ? p.FreeBytes - reserve : 0;
            var byApi = p.Size > p.SupportedMin ? p.Size - p.SupportedMin : 0;
            var maxShrink = Math.Min(byFree, byApi) / MiB * MiB;
            if (r.Bytes > maxShrink) return new(false, $"超過可壓縮上限；原槽至少須保留 {reserve / (double)GiB:F1} GiB 可用空間。", maxShrink);
            var targetOffset = checked(p.Offset + p.Size - r.Bytes);
            if (targetOffset % MiB != 0) return new(false, "新分割區起點無法對齊 1 MiB。");
            return new(true, "", maxShrink, targetOffset);
        }
        if (p is null) return new(false, "請選擇要擴大的資料分割區。");
        var end = checked(p.Offset + p.Size);
        var next = s.Partitions.Where(x => x.DiskNumber == disk.Number && x.Offset >= end).OrderBy(x => x.Offset).FirstOrDefault();
        if (next is not null && next.Offset == end)
            return new(false, IsRecovery(next) ?
                "右側是 Windows 復原分割區；符合條件時可重建復原分割區並擴大。" :
                IsWindows(next, systemDrive) || IsProtected(next, systemDrive) ?
                "右側有其他受保護分割區；未配置空間不相鄰，本工具不支援。" :
                $"右側是 {next.Letter?.ToString() ?? "另一個"} 槽。請先備份右側資料槽，再用本程式的「刪除分割區」刪除，然後回來擴大。");
        var adjacent = FreeSpaces(s, disk.Number).SingleOrDefault(x => x.Offset == end)?.Size ?? 0;
        var supported = p.SupportedMax > p.Size ? p.SupportedMax - p.Size : 0;
        var maxExpand = Math.Min(adjacent, supported) / MiB * MiB;
        if (r.Bytes > maxExpand) return new(false, "右側沒有足夠相鄰未配置空間，或超過 Windows 支援的擴大上限。", maxExpand);
        return new(true, "", maxExpand, end);
    }
}
