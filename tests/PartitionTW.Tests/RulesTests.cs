using PartitionTW.Core;

namespace PartitionTW.Tests;
public class RulesTests
{
    private const ulong G = PartitionRules.GiB;
    private const ulong M = PartitionRules.MiB;
    private static readonly string DataGpt = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7";
    private static DiskInfo Disk(int number = 0) => new(number, 500 * G, PartitionStyle.Gpt, "SATA", false, false, false, false, false);
    private static PartitionInfo Part(int number = 1, ulong offset = G, ulong size = 100 * G, char? letter = 'C') =>
        new(0, number, offset, size, letter, "NTFS", "Data", 70 * G, DataGpt, 0, false, number == 1, false, false,
            false, false, false, false, false, false, 30 * G, 400 * G);
    private static StorageSnapshot Snap(DiskInfo? disk = null, params PartitionInfo[] parts) => new([disk ?? Disk()], parts.Length == 0 ? [Part()] : parts);
    private static OperationRequest Create(int source = 1, ulong bytes = 10 * G, ulong offset = 0) => new(Operation.Create, 0, source, bytes, offset, Letter: 'D');
    private static OperationRequest Expand(int source = 1, ulong bytes = 10 * G) => new(Operation.Expand, 0, source, bytes);

    [Fact] public void TargetSelectionKeepsOffsetAndUsesEnabledLeftNeighborAfterDeletion()
    {
        TargetChoice[] choices = [
            new(0, 1, G, G, 'C', "C", true, false),
            new(0, 2, 2 * G, G, null, "reserved", false, false),
            new(0, 3, 3 * G, G, 'R', "R", true, false),
            new(1, 1, G, G, 'S', "S", true, false)
        ];
        Assert.Equal('R', PartitionRules.PreferredTarget(choices, 0, 3 * G)?.Letter);
        Assert.Equal('C', PartitionRules.PreferredTarget(choices.Where(x => x.Letter != 'R').ToArray(), 0, 3 * G, deleted: true)?.Letter);
        Assert.Equal('S', PartitionRules.PreferredTarget(choices, 1, 2 * G, deleted: true)?.Letter);
        Assert.Equal('C', PartitionRules.PreferredTarget(choices, 0, G / 2, deleted: true)?.Letter);
    }

    [Theory]
    [InlineData("c12a7328-f81f-11d2-ba4b-00a0c93ec93b")]
    [InlineData("e3c9e316-0b5c-4db8-817d-f92df00215ae")]
    [InlineData("de94bba4-06d1-4d40-a16a-bfd50179d6ac")]
    [InlineData("21686148-6449-6e6f-744e-656564454649")]
    public void ProtectedGptTypesCannotBeSelected(string type) => Assert.False(PartitionRules.Check(Snap(parts: [Part() with { GptType = type }]), Create(), 'C').Allowed);
    [Theory][InlineData(0x27)][InlineData(0xEF)][InlineData(0x42)][InlineData(0x12)]
    public void ProtectedMbrTypesCannotBeSelected(int type) => Assert.False(PartitionRules.Check(Snap(parts: [Part() with { GptType = "", MbrType = type }]), Create(), 'C').Allowed);
    [Theory][InlineData("IsSystem")][InlineData("IsHidden")][InlineData("IsReadOnly")][InlineData("IsOffline")][InlineData("NoDefaultDriveLetter")][InlineData("IsActive")][InlineData("IsOem")]
    public void ProtectedAttributesCannotBeSelected(string flag)
    {
        var p = Part() with { IsBoot = false, Letter = 'E' };
        p = flag switch { "IsSystem" => p with { IsSystem = true }, "IsHidden" => p with { IsHidden = true }, "IsReadOnly" => p with { IsReadOnly = true },
            "IsOffline" => p with { IsOffline = true }, "NoDefaultDriveLetter" => p with { NoDefaultDriveLetter = true }, "IsActive" => p with { IsActive = true }, _ => p with { IsOem = true } };
        Assert.False(PartitionRules.Check(Snap(parts: [p]), Create(), 'C').Allowed);
    }
    [Fact] public void SystemDriveLetterCanShrinkEvenIfBootFlagIsMissing()
    {
        var p = Part() with { IsBoot = false, IsSystem = true, IsActive = true };
        Assert.True(PartitionRules.Check(Snap(parts: [p]), Create(), 'C').Allowed);
        Assert.False(PartitionRules.Check(Snap(parts: [p]), Create(), 'D').Allowed);
    }
    [Fact] public void WindowsBootPartitionCanShrinkEvenWhenActive() => Assert.True(PartitionRules.Check(Snap(parts: [Part() with { IsActive = true, IsSystem = true }]), Create(), 'C').Allowed);
    [Fact] public void BitLockerBlocks() => Assert.Contains("BitLocker", PartitionRules.Check(Snap(parts: [Part() with { IsEncrypted = true }]), Create(), 'C').Reason);
    [Fact] public void DirtyBitBlocks() => Assert.Contains("dirty bit", PartitionRules.Check(Snap(parts: [Part() with { IsDirty = true }]), Create(), 'C').Reason);
    [Fact] public void UnknownDirtyBitShowsProbeReason() => Assert.Contains("Access denied", PartitionRules.Check(Snap(parts: [Part() with { DirtyError = "Access denied" }]), Create(), 'C').Reason);
    [Fact] public void NonNtfsBlocksResize() => Assert.False(PartitionRules.Check(Snap(parts: [Part() with { FileSystem = "exFAT" }]), Expand(), 'C').Allowed);
    [Fact] public void DynamicDiskBlocks() => Assert.Contains("動態", PartitionRules.Check(Snap(Disk() with { IsDynamic = true }), Create(), 'C').Reason);
    [Fact] public void StorageSpacesBlocks() => Assert.Contains("Storage Spaces", PartitionRules.Check(Snap(Disk() with { IsStorageSpaces = true }), Create(), 'C').Reason);
    [Fact] public void RaidBlocks() => Assert.Contains("RAID", PartitionRules.Check(Snap(Disk() with { IsRaid = true }), Create(), 'C').Reason);
    [Fact] public void OfflineDiskBlocks() => Assert.False(PartitionRules.Check(Snap(Disk() with { IsOffline = true }), Create(), 'C').Allowed);
    [Fact] public void ReadOnlyDiskBlocks() => Assert.False(PartitionRules.Check(Snap(Disk() with { IsReadOnly = true }), Create(), 'C').Allowed);
    [Fact] public void ShrinkReserveEnforced() => Assert.False(PartitionRules.Check(Snap(parts: [Part() with { FreeBytes = 25 * G }]), Create(bytes: 10 * G), 'C').Allowed);
    [Fact] public void FifteenPercentReserveEnforced() => Assert.False(PartitionRules.Check(Snap(parts: [Part(size: 300 * G) with { FreeBytes = 45 * G, SupportedMin = 100 * G }]), Create(bytes: 10 * G), 'C').Allowed);
    [Fact] public void SupportedMinimumEnforced() => Assert.False(PartitionRules.Check(Snap(parts: [Part() with { SupportedMin = 95 * G }]), Create(bytes: 10 * G), 'C').Allowed);
    [Fact] public void FourPrimaryMbrPartitionsBlockCreate()
    {
        var p = Enumerable.Range(1, 4).Select(i => Part(i, (ulong)i * 50 * G, 40 * G, (char)('C' + i))).ToArray();
        var result = PartitionRules.Check(Snap(Disk() with { Style = PartitionStyle.Mbr }, p), Create(source: 0, offset: 240 * G) with { Letter = 'Z' }, 'C');
        Assert.Contains("GPT", result.Reason);
    }
    [Fact] public void MbrLogicalPartitionDoesNotCountTowardFourPrimary()
    {
        var p = Enumerable.Range(1, 4).Select(i => Part(i, (ulong)i * 50 * G, 40 * G, (char)('C' + i)) with { GptType = "", MbrType = 0x07, IsPrimary = i != 4 }).ToArray();
        Assert.True(PartitionRules.Check(Snap(Disk() with { Style = PartitionStyle.Mbr }, p), Create(source: 0, offset: 240 * G) with { Letter = 'Z' }, 'C').Allowed);
    }
    [Fact] public void R4ExtendedContainerUsesRealOffsetsAndDoesNotBecomePrimaryOrFreeSpace()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PartitionTW.slnx"))) directory = directory.Parent;
        var s = StorageSnapshot.FromJson(File.ReadAllText(Path.Combine(directory!.FullName, "tests", "fixtures", "mbr-extended-r4.json")));
        var container = s.Partitions.Single(p => PartitionRules.IsExtended(p));
        var logical = s.Partitions.Single(p => p.Letter == 'L');
        Assert.Equal(3, PartitionRules.PrimaryPartitionCount(s, 4));
        var legacyCount = s with { Partitions = s.Partitions.Select(p => p.Letter == 'L' ? p with { IsPrimary = true } : p).ToArray() };
        Assert.Equal(3, PartitionRules.PrimaryPartitionCount(legacyCount, 4));
        Assert.False(PartitionRules.CanSelect(container, Operation.Create));
        Assert.DoesNotContain(PartitionRules.FreeSpaces(s, 4), free => free.Offset >= container.Offset && free.Offset < container.Offset + container.Size);
        var positions = PartitionRules.LayoutPositions(s, 4, 780);
        var outer = positions.Single(x => x.Segment.IsContainer);
        var inner = positions.Single(x => x.Segment.Name == "L");
        Assert.Equal(780d * 22052601856 / 107374182400, outer.X, 6);
        Assert.Equal(780d * 85320531968 / 107374182400, outer.Width, 6);
        Assert.Equal(780d * 22053650432 / 107374182400, inner.X, 6);
        Assert.Equal(780d * 10737418240 / 107374182400, inner.Width, 6);
        Assert.True(inner.InsideContainer);
        Assert.InRange(inner.X, outer.X, outer.X + outer.Width - inner.Width);
        Assert.Contains("延伸分割區", PartitionRules.Check(s, new(Operation.Create, 4, 0, G, container.Offset + 20 * G, Letter: 'Z'), 'C').Reason);
    }
    [Fact] public void ExistingFreeSpaceCanBePartiallyUsed() => Assert.True(PartitionRules.Check(Snap(), Create(source: 0, bytes: 5 * G, offset: 101 * G), 'C').Allowed);

    [Fact] public void TinyUnallocatedSpaceIsHiddenFromUiButStillExistsForPlanning()
    {
        var small = Snap(Disk() with { Size = 101 * G + 8 * PartitionRules.MiB }, Part());
        Assert.Contains(PartitionRules.FreeSpaces(small, 0), x => x.Size == 8 * PartitionRules.MiB);
        Assert.DoesNotContain(PartitionRules.VisibleTargets(small, Operation.Create, 'C'), x => x.IsFree && x.Size == 8 * PartitionRules.MiB);
        Assert.False(PartitionRules.IsVisibleFreeSpace(16 * PartitionRules.MiB - 1));
        Assert.True(PartitionRules.IsVisibleFreeSpace(16 * PartitionRules.MiB));
    }
    [Fact] public void DirectCreateAlignsOffsetWithinUnallocatedInterval()
    {
        var freeStart = 101 * G + 512;
        var snapshot = Snap(parts: [Part(size: 100 * G + 512)]);
        var check = PartitionRules.Check(snapshot, Create(source: 0, offset: freeStart), 'C');
        Assert.True(check.Allowed, check.Reason);
        Assert.Equal(0UL, check.TargetOffset % M);
        Assert.True(check.TargetOffset >= freeStart);
        Assert.True(check.TargetOffset + 10 * G <= Disk().Size);
    }
    [Fact] public void MultipleDisksHaveIndependentFreeSpace() => Assert.Contains(PartitionRules.FreeSpaces(new([Disk(), Disk(1)], [Part(), Part() with { DiskNumber = 1, Offset = 2 * G }]), 1), x => x.Offset == 102 * G);
    [Fact] public void LettersCanBeChosen() => Assert.Contains('F', PartitionRules.AvailableLetters(Snap(parts: [Part(), Part(2, 101 * G, 30 * G, 'D')])));
    [Fact] public void NonPartitionDriveLetterBlocks()
    {
        var s = Snap() with { UsedLetters = ['D'] };
        Assert.False(PartitionRules.Check(s, Create(), 'C').Allowed);
        Assert.Equal('E', PartitionRules.AvailableLetters(s)[0]);
    }
    [Fact] public void UsedLetterBlocks() => Assert.False(PartitionRules.Check(Snap(parts: [Part(), Part(2, 101 * G, 30 * G, 'D')]), Create(source: 0, offset: 131 * G), 'C').Allowed);
    [Fact] public void RightHandDataPartitionShowsInAppDeleteStep()
    {
        var reason = PartitionRules.Check(Snap(parts: [Part(), Part(2, 101 * G, 30 * G, 'D')]), Expand(), 'C').Reason;
        Assert.Contains("右側是 D 槽", reason);
        Assert.Contains("請先備份", reason);
        Assert.Contains("刪除分割區", reason);
        Assert.Contains("回來擴大", reason);
        Assert.DoesNotContain("磁碟管理", reason);
    }
    [Fact] public void DeleteAndFormatTargetListShowsSpecificSystemDriveAndBootPartitionReasons()
    {
        var efi = new PartitionInfo(0, 1, M, 100 * M, null, "FAT32", "SYSTEM", 80 * M,
            "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}", 0, true, false, true, false,
            false, false, false, false, false, true, 100 * M, 100 * M);
        var msr = new PartitionInfo(0, 2, 101 * M, 16 * M, null, "", "", 0,
            "{e3c9e316-0b5c-4db8-817d-f92df00215ae}", 0, false, false, true, false,
            false, false, false, false, false, true, 16 * M, 16 * M);
        var cDrive = Part(3, 117 * M, 788 * G / 10, 'C') with { IsBoot = true, IsPageFile = true };
        var recovery = new PartitionInfo(0, 4, 80 * G, 950 * M, null, "NTFS", "", 100 * M,
            "{de94bba4-06d1-4d40-a16a-bfd50179d6ac}", 0, false, false, true, false,
            false, false, false, false, false, true, 950 * M, 950 * M, IsPrimary: false);
        var sysReserved = new PartitionInfo(0, 5, 81 * G, 50 * M, null, "NTFS", "System Reserved", 20 * M,
            DataGpt, 0, true, false, true, false,
            false, false, true, false, false, false, 50 * M, 50 * M);
        var snapshot = Snap(parts: [efi, msr, cDrive, recovery, sysReserved]);

        var enMap = new Dictionary<string, string>
        {
            ["磁碟"] = "Disk",
            ["未配置"] = "Unallocated",
            ["無法操作"] = "Unavailable",
            ["受保護"] = "Protected",
            ["其他系統槽"] = "Other Windows drive",
            ["EFI 系統分割區"] = "EFI system partition",
            ["MSR 保留分割區"] = "MSR reserved partition",
            ["復原分割區"] = "Recovery partition",
            ["系統保留分割區"] = "System Reserved partition",
            ["開機必要，不能操作"] = "Required for boot; cannot be modified",
            ["目前系統槽，不能刪除或格式化（可切出新槽或合併）"] = "Current Windows drive; cannot be deleted or formatted (can be split or expanded)"
        };
        string En(string s) => enMap.TryGetValue(s, out var v) ? v : s;

        foreach (var mode in new[] { Operation.Delete, Operation.Format })
        {
            var targets = PartitionRules.Targets(snapshot, mode, 'C');
            Assert.All(targets, t => Assert.False(t.IsSelectable));

            Assert.Equal("磁碟 0 · EFI 系統分割區 · 100.0 MB · 開機必要，不能操作",
                PartitionRules.TargetDisplayText(snapshot, targets.Single(t => t.PartitionNumber == 1), mode, 'C'));
            Assert.Equal("Disk 0 · EFI system partition · 100.0 MB · Required for boot; cannot be modified",
                PartitionRules.TargetDisplayText(snapshot, targets.Single(t => t.PartitionNumber == 1), mode, 'C', En));
            Assert.Equal("磁碟 0 · MSR 保留分割區 · 16.0 MB · 開機必要，不能操作",
                PartitionRules.TargetDisplayText(snapshot, targets.Single(t => t.PartitionNumber == 2), mode, 'C'));
            Assert.Equal("Disk 0 · MSR reserved partition · 16.0 MB · Required for boot; cannot be modified",
                PartitionRules.TargetDisplayText(snapshot, targets.Single(t => t.PartitionNumber == 2), mode, 'C', En));
            Assert.Equal("磁碟 0 · C · 78.8 GiB · 目前系統槽，不能刪除或格式化（可切出新槽或合併）",
                PartitionRules.TargetDisplayText(snapshot, targets.Single(t => t.PartitionNumber == 3), mode, 'C'));
            Assert.Equal("Disk 0 · C · 78.8 GiB · Current Windows drive; cannot be deleted or formatted (can be split or expanded)",
                PartitionRules.TargetDisplayText(snapshot, targets.Single(t => t.PartitionNumber == 3), mode, 'C', En));
            Assert.Equal("磁碟 0 · 復原分割區 · 950.0 MB · 開機必要，不能操作",
                PartitionRules.TargetDisplayText(snapshot, targets.Single(t => t.PartitionNumber == 4), mode, 'C'));
            Assert.Equal("Disk 0 · Recovery partition · 950.0 MB · Required for boot; cannot be modified",
                PartitionRules.TargetDisplayText(snapshot, targets.Single(t => t.PartitionNumber == 4), mode, 'C', En));
            Assert.Equal("磁碟 0 · 系統保留分割區 · 50.0 MB · 開機必要，不能操作",
                PartitionRules.TargetDisplayText(snapshot, targets.Single(t => t.PartitionNumber == 5), mode, 'C'));
            Assert.Equal("Disk 0 · System Reserved partition · 50.0 MB · Required for boot; cannot be modified",
                PartitionRules.TargetDisplayText(snapshot, targets.Single(t => t.PartitionNumber == 5), mode, 'C', En));
        }

        foreach (var mode in new[] { Operation.Create, Operation.Expand })
        {
            var targets = PartitionRules.Targets(snapshot, mode, 'C');
            var cTarget = targets.Single(t => t.PartitionNumber == 3);
            Assert.True(cTarget.IsSelectable);
            Assert.Equal("磁碟 0 · C · 78.8 GiB", PartitionRules.TargetDisplayText(snapshot, cTarget, mode, 'C'));
        }
    }
    [Fact] public void ActionButtonTextAndVisibleFieldsReflectCurrentModeAndPreviewState()
    {
        var rDrive = Part(2, G, 160 * G, 'R') with { IsBoot = false };
        var createPreview = new OperationRequest(Operation.Create, 1, 2, 40 * G, Letter: 'S');
        Assert.Equal("壓縮 R 槽，切出 40.0 GiB", PartitionRules.ActionButtonText(Operation.Create, createPreview, rDrive));

        Assert.Equal("切出新槽", PartitionRules.ActionButtonText(Operation.Create));
        Assert.Equal("合併／擴大", PartitionRules.ActionButtonText(Operation.Expand));
        Assert.Equal("刪除分割區", PartitionRules.ActionButtonText(Operation.Delete));
        Assert.Equal("格式化資料槽", PartitionRules.ActionButtonText(Operation.Format));

        Assert.Equal((true, true), PartitionRules.VisibleFields(Operation.Create));
        Assert.Equal((true, false), PartitionRules.VisibleFields(Operation.Expand));
        Assert.Equal((false, false), PartitionRules.VisibleFields(Operation.Delete));
        Assert.Equal((false, false), PartitionRules.VisibleFields(Operation.Format));
    }
    [Fact] public void RecoveryBetweenSourceAndFreeOffersRebuild() => Assert.Contains("重建復原分割區", PartitionRules.Check(Snap(parts: [Part(), Part(2, 101 * G, G, null) with { GptType = "de94bba4-06d1-4d40-a16a-bfd50179d6ac" }]), Expand(), 'C').Reason);
    [Fact] public void RightAdjacentFreeAllowsExpand() => Assert.True(PartitionRules.Check(Snap(), Expand(), 'C').Allowed);
    [Fact] public void ExpansionSupportedMaximumEnforced() => Assert.False(PartitionRules.Check(Snap(parts: [Part() with { SupportedMax = 105 * G }]), Expand(), 'C').Allowed);
    [Fact] public void NonAdjacentFreeBlocks() => Assert.False(PartitionRules.Check(Snap(parts: [Part(), Part(2, 111 * G, 20 * G, 'D')]), Expand(bytes: 20 * G), 'C').Allowed);
    [Fact] public void PreviewShowsBeforeAndAfterWithoutChangingSnapshot()
    {
        var s = Snap(); var before = PartitionRules.Layout(s, 0); var after = PartitionRules.Layout(s, 0, Create());
        Assert.Equal(100 * G, before.Single(x => x.Name == "C").Size);
        Assert.Equal(90 * G, after.Single(x => x.Name == "C").Size);
        Assert.Contains(after, x => x.Name == "D" && x.Size == 10 * G);
        Assert.Equal(500 * G, after.Sum(x => (decimal)x.Size));
        Assert.Equal(100 * G, s.Partitions[0].Size);
    }
    [Fact] public void InvalidLabelBlocks() => Assert.False(PartitionRules.Check(Snap(), Create() with { Label = "x:y" }, 'C').Allowed);
    [Fact] public void NonMibSizeBlocks() => Assert.False(PartitionRules.Check(Snap(), Create(bytes: M + 1), 'C').Allowed);
    [Theory][InlineData(Operation.Delete)][InlineData(Operation.Format)]
    public void DestructiveActionsBlockEveryProtectedTarget(Operation kind)
    {
        var target = Part(2, 101 * G, 30 * G, 'D') with { IsBoot = false };
        var blocked = new[]
        {
            target with { Letter = 'C' }, target with { IsBoot = true }, target with { IsSystem = true },
            target with { IsPageFile = true }, target with { IsEncrypted = true }, target with { IsOem = true },
            target with { GptType = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b" },
            target with { GptType = "e3c9e316-0b5c-4db8-817d-f92df00215ae" },
            target with { GptType = "de94bba4-06d1-4d40-a16a-bfd50179d6ac" },
            target with { IsHidden = true }, target with { NoDefaultDriveLetter = true }
        };
        foreach (var p in blocked)
            Assert.False(PartitionRules.Check(Snap(parts: [p]), new(kind, 0, 2, 0), 'C').Allowed);
        foreach (var disk in new[] { Disk() with { IsDynamic = true }, Disk() with { IsStorageSpaces = true } })
            Assert.False(PartitionRules.Check(Snap(disk, target), new(kind, 0, 2, 0), 'C').Allowed);
        Assert.True(PartitionRules.Check(Snap(parts: [target]), new(kind, 0, 2, 0), 'C').Allowed);
    }
}
