using PartitionTW.Core;

namespace PartitionTW.Tests;

public partial class RecoveryRebuildTests
{
    private const ulong G = PartitionRules.GiB;
    private const string Data = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7";
    private const string Recovery = "de94bba4-06d1-4d40-a16a-bfd50179d6ac";
    private static PartitionInfo C() => new(0, 1, G, 100 * G, 'C', "NTFS", "Windows", 50 * G, Data, 0,
        false, true, false, false, false, false, false, false, false, false, 40 * G, 100 * G);
    private static PartitionInfo R() => new(0, 2, 101 * G, G, null, "NTFS", "Recovery", 200 * PartitionRules.MiB, Recovery, 0,
        false, false, true, false, false, true, false, false, false, false, G, G);
    private static StorageSnapshot Initial(PartitionStyle style = PartitionStyle.Gpt) => new(
        [new(0, 202 * G, style, "SATA", false, false, false, false, false, Identity: "disk-0")],
        [C(), style == PartitionStyle.Gpt ? R() : R() with { GptType = "", MbrType = 0x27 }]);
    private static OperationRequest Request(ulong bytes = 10 * G) => new(Operation.Expand, 0, 1, bytes, RebuildRecovery: true);
    [Fact]
    public void LiveHiddenUnletteredRecoveryFixtureCanRebuild()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PartitionTW.slnx"))) root = root.Parent;
        var state = StorageSnapshot.FromJson(File.ReadAllBytes(Path.Combine(root!.FullName, "tests", "fixtures", "hidden-recovery-bridge-read.json")));
        var recovery = Assert.Single(state.Partitions, PartitionRules.IsRecovery);
        Assert.True(recovery.IsHidden);
        Assert.Null(recovery.Letter);
        Assert.False(recovery.NoDefaultDriveLetter); // Windows returned null; bridge normalizes it to false.
        Assert.Equal("NTFS", recovery.FileSystem);
        var request = new OperationRequest(Operation.Expand, 0, 3, 10 * G);
        Assert.True(RecoveryRebuild.TryGeometry(state, request, 'C', out var plan, out var reason, out var max), reason);
        Assert.Equal(63426265088UL, plan!.RecoveryOffset);
        Assert.Equal(290455552UL, plan.SourceOffset);
        Assert.True(max > request.Bytes);
        Assert.Equal(0UL, plan.NewRecoveryOffset % PartitionRules.MiB);
        Assert.True(RecoveryRebuild.TryGeometry(state, request, 'c', out _, out _));
    }

    [Fact]
    public void CapacityReservesRecoveryBeforeRetainedEAndReportsExactMaximum()
    {
        var state = Initial() with { Partitions = [C(), R() with { Size = 950 * PartitionRules.MiB },
            C() with { Number = 4, Offset = 101 * G + 950 * PartitionRules.MiB + 8 * G, Size = 5 * G, Letter = 'E', IsBoot = false }] };
        Assert.False(RecoveryRebuild.TryGeometry(state, Request(8 * G), 'C', out _, out var reason, out var max));
        Assert.Equal(8 * G - 74 * PartitionRules.MiB, max);
        Assert.Contains("可用上限", reason);
        Assert.Contains("8118.0 MiB", reason);
        Assert.True(RecoveryRebuild.TryGeometry(state, Request(max), 'C', out var plan, out reason), reason);
        Assert.Equal(state.Partitions.Last().Offset, plan!.NewRecoveryOffset + plan.NewRecoverySize);
        Assert.False(RecoveryRebuild.TryGeometry(state, Request(max + PartitionRules.MiB), 'C', out _, out reason));
        Assert.Contains("可用上限", reason);
    }

    public static IEnumerable<object[]> GeometryBlocks()
    {
        var state = Initial();
        StorageSnapshot Source(PartitionInfo p) => state with { Partitions = [p, R()] };
        StorageSnapshot RecoveryPart(PartitionInfo p) => state with { Partitions = [C(), p] };
        StorageSnapshot Disk(DiskInfo d) => state with { Disks = [d] };
        var d = state.Disks[0];
        yield return [state, Request() with { Kind = Operation.Create }, 'C', "正整數 MiB"];
        yield return [state, Request(0), 'C', "正整數 MiB"];
        yield return [state, Request(1), 'C', "正整數 MiB"];
        yield return [state, Request() with { SourcePartition = 0 }, 'C', "正整數 MiB"];
        yield return [state, Request() with { DiskNumber = 3 }, 'C', "找不到"];
        yield return [Disk(d with { ProbeError = "disk probe failed" }), Request(), 'C', "disk probe failed"];
        foreach (var bad in new[] { d with { Style = PartitionStyle.Other }, d with { IsDynamic = true },
            d with { IsStorageSpaces = true }, d with { IsRaid = true }, d with { BusType = "RAID" }, d with { BusType = "Spaces" } })
            yield return [Disk(bad), Request(), 'C', "只支援基本"];
        foreach (var bad in new[] { d with { IsOffline = true }, d with { IsReadOnly = true } })
            yield return [Disk(bad), Request(), 'C', "離線或唯讀"];
        yield return [Disk(d with { Identity = null }), Request(), 'C', "磁碟識別"];
        yield return [Source(C() with { ProbeError = "volume failed" }), Request(), 'C', "volume failed"];
        yield return [Source(C() with { IsHidden = true }), Request(), 'C', "受保護"];
        yield return [Source(C() with { IsEncrypted = true }), Request(), 'C', "BitLocker"];
        yield return [Source(C() with { IsDirty = true }), Request(), 'C', "dirty bit"];
        yield return [Source(C() with { DirtyError = "dirty failed" }), Request(), 'C', "dirty failed"];
        yield return [Source(C() with { FileSystem = "exFAT" }), Request(), 'C', "NTFS"];
        yield return [Source(C() with { Letter = null }), Request(), 'C', "磁碟代號"];
        yield return [state with { Partitions = [C()] }, Request(), 'C', "單一"];
        yield return [state with { Partitions = [C(), R(), R() with { Number = 8 }] }, Request(), 'C', "單一"];
        yield return [RecoveryPart(R() with { DiskNumber = 1 }), Request(), 'C', "同一顆磁碟"];
        yield return [RecoveryPart(R() with { Offset = 102 * G }), Request(), 'C', "緊接"];
        yield return [RecoveryPart(R() with { ProbeError = "Get-Volume unavailable" }), Request(), 'C', "Get-Volume unavailable"];
        foreach (var fs in new[] { "", "RAW", "FAT32" })
            yield return [RecoveryPart(R() with { FileSystem = fs }), Request(), 'C', "NTFS"];
        yield return [RecoveryPart(R() with { IsOem = true }), Request(), 'C', "OEM"];
        foreach (var bad in new[] { R() with { IsEncrypted = true }, R() with { IsDirty = true },
            R() with { IsReadOnly = true }, R() with { IsOffline = true }, R() with { DirtyError = "unknown" } })
            yield return [RecoveryPart(bad), Request(), 'C', "不能重建"];
        yield return [RecoveryPart(R() with { Letter = 'R' }), Request(), 'C', "磁碟代號"];
        yield return [RecoveryPart(R() with { Size = G - 1 }), Request(), 'C', "對齊"];
        yield return [RecoveryPart(R() with { Size = 0 }), Request(), 'C', "零"];
        yield return [state with { Partitions = [C() with { Size = 100 * G + 1 }, R() with { Offset = 101 * G + 1 }] }, Request(), 'C', "對齊"];
        yield return [state, Request(), 'X', "Windows 系統槽"];
        yield return [state with { Partitions = [C(), R(), C() with { Number = 4, Offset = 102 * G, Letter = 'E', IsBoot = false }] }, Request(), 'C', "沒有可用"];
        yield return [Disk(d with { Size = 102 * G + PartitionRules.MiB }), Request(), 'C', "可用上限"];
        yield return [state, Request(101 * G), 'C', "可用上限"];
    }

    [Theory, MemberData(nameof(GeometryBlocks))]
    public void GeometryBlocksWithSpecificReason(StorageSnapshot state, OperationRequest request, char drive, string expected)
    {
        Assert.False(RecoveryRebuild.TryGeometry(state, request, drive, out var plan, out var reason));
        Assert.Null(plan);
        Assert.Contains(expected, reason);
    }

    private sealed class Store : IPendingRecoveryStore
    {
        public PendingRecovery? Value;
        public List<string> Stages = [];
        public PendingRecovery? Load() => Value;
        public void Save(PendingRecovery pending) { Value = pending; Stages.Add(pending.Stage); }
        public void Clear() => Value = null;
    }
    private sealed class Fake(StorageSnapshot initial) : IStorageProvider, IRecoveryProvider, IVolumeProbe
    {
        public StorageSnapshot State = initial;
        public List<string> Steps = [];
        public string? FailAt;
        public bool FailAfterMutation;
        public bool Standard = true;
        public bool Staged;
        public bool DisableLeavesImageOnRecovery;
        public bool Enabled = true;
        public int LocationPart = 2;
        public int? Registered;
        public ulong ImageSize = G / 2;
        public bool Ac = true;
        public bool BadScan;
        public VolumeProbe ProbeState = new(false, HibernationState.None, []);
        // Steps plus reads of the staged image hash, in call order.
        public List<string> Order = [];
        private void Step(string name, Action change)
        {
            Steps.Add(name);
            Order.Add(name);
            if (FailAt == name && !FailAfterMutation) throw new InvalidOperationException("simulated " + name);
            change();
            if (FailAt == name) throw new InvalidOperationException("simulated " + name);
        }
        public StorageSnapshot Read() => State;
        public StorageSnapshot ReadDisk(int disk, int partition = -1, ulong offset = 0) => State;
        public bool IsLetterAvailable(char letter) => true;
        public bool IsOnAcPower() => Ac;
        public void Resize(int disk, int partition, ulong size) => Step("Resize", () => State = State with { Partitions = State.Partitions.Select(p => p.Number == partition ? p with { Size = size } : p).ToArray() });
        public int Create(int disk, ulong offset, ulong size) => throw new NotSupportedException();
        public void Format(int disk, int partition, FileSystemKind fs) => throw new NotSupportedException();
        public void SetLabel(int disk, int partition, string label) => throw new NotSupportedException();
        public void SetLetter(int disk, int partition, char letter) => throw new NotSupportedException();
        public void Delete(int disk, int partition) => throw new NotSupportedException();
        public ScanResult Scan(int disk, int partition) { Steps.Add("Scan"); if (BadScan) throw new InvalidOperationException("scan unavailable"); return new(disk, partition, 'C', false, "NoErrorsFound"); }
        public string Repair(char letter, bool systemDrive) => throw new NotSupportedException();
        public VolumeProbe Probe(char letter) => ProbeState;
        public string WinReInfo() => $"Windows RE status: {(Enabled ? "Enabled" : "Disabled")}\nWindows RE location: {(Enabled ? $@"\\?\GLOBALROOT\device\harddisk0\partition{LocationPart}\Recovery\WindowsRE" : "")}";
        public ulong WinReImageSize(string location) => location.Length == 0 ? Staged ? ImageSize : 0 : ImageSize;
        public string ImageHash = new('b', 64);
        public string? StagedHash, CopyHash;
        public List<string> HashReads = [];
        public string WinReImageSha256(string location)
        {
            HashReads.Add(location);
            if (location.Length == 0) Order.Add("StagedHash");
            if (location.Length == 0) return Staged ? StagedHash ?? ImageHash : throw new IOException("winre.wim is missing");
            return Registered is { } part && location.Contains($"partition{part}\\", StringComparison.Ordinal) ? CopyHash ?? ImageHash : ImageHash;
        }
        public bool StandardRecoveryOnly(int disk, int partition) => Standard;
        public void DisableWinRe() => Step("Disable", () => { Enabled = false; Staged = !DisableLeavesImageOnRecovery; });
        public void StageWinReImage(int disk, int partition)
        {
            if (!Staged) Step("StageImage", () => Staged = true);
        }
        public string FlushStagedWinRe() { Step("Flush", () => { }); return "volume=C: file=flushed"; }
        public void EnableWinRe() => Step("Enable", () => { Enabled = true; LocationPart = Registered ?? (State.Partitions.Any(p => p.Number == 2 && p.Offset == 101 * G) ? 2 : 1); });
        public void DeleteRecovery(int disk, int partition, ulong offset, ulong size, string diskIdentity) => Step("DeleteRecovery", () => State = State with { Partitions = State.Partitions.Where(p => p.Offset != offset).Select(p => p with { SupportedMax = 201 * G }).ToArray() });
        public int CreateRecovery(int disk, ulong offset, ulong size)
        {
            var number = 3;
            Step("CreateRecovery", () => State = State with { Partitions = [.. State.Partitions, C() with { Number = number, Offset = offset, Size = size, Letter = null, IsBoot = false, FileSystem = "", Label = "", GptType = State.Disks[0].Style == PartitionStyle.Gpt ? Data : "", MbrType = State.Disks[0].Style == PartitionStyle.Mbr ? 0x07 : 0 }] });
            return number;
        }
        public void PrepareRecovery(int disk, int partition) => Step("Prepare", () => State = State with { Partitions = State.Partitions.Select(p => p.Number == partition ? p with { FileSystem = "NTFS", Label = "Recovery", GptType = State.Disks[0].Style == PartitionStyle.Gpt ? Recovery : "", MbrType = State.Disks[0].Style == PartitionStyle.Mbr ? 0x27 : 0 } : p).ToArray() });
        public void RegisterRecovery(int disk, int partition) => Step("Register", () => Registered = partition);
    }

    [Theory]
    [InlineData("Windows RE status: Enabled\nWindows RE location: \\\\?\\GLOBALROOT\\device\\harddisk0\\partition4\\Recovery\\WindowsRE", true, 0, 4)]
    [InlineData("Windows RE 狀態: 已啟用\nWindows RE 位置: \\\\?\\GLOBALROOT\\device\\harddisk1\\partition7\\Recovery\\WindowsRE", true, 1, 7)]
    [InlineData("Windows RE 状态：已禁用\nWindows RE 位置：", false, -1, -1)]
    public void ParsesEnglishAndChineseReagentcInfo(string output, bool enabled, int disk, int partition)
    {
        var info = WinReInfo.Parse(output);
        Assert.Equal(enabled, info.Enabled);
        Assert.Equal(disk < 0 ? null : disk, info.Disk);
        Assert.Equal(partition < 0 ? null : partition, info.Partition);
    }
    [Theory][InlineData(PartitionStyle.Gpt)][InlineData(PartitionStyle.Mbr)]
    public void RebuildsRecoveryAndPreservesCOffset(PartitionStyle style)
    {
        var state = Initial(style); var fake = new Fake(state); var store = new Store(); var log = new List<string>();
        var result = new OperationRunner(fake, 'C', recoveryStore: store).Execute(state, Request(99 * G), new(true), log.Add);
        Assert.True(result.Succeeded, result.Message);
        Assert.Null(store.Value);
        Assert.Equal(G, fake.State.Partitions.Single(p => p.Letter == 'C').Offset);
        Assert.Equal(199 * G, fake.State.Partitions.Single(p => p.Letter == 'C').Size);
        Assert.Equal(["Disable", "Flush", "DeleteRecovery", "Resize", "CreateRecovery", "Prepare", "Register", "Enable", "Scan"], fake.Steps);
        Assert.Contains("Disabled", store.Stages);
        Assert.Contains("Deleted", store.Stages);
        Assert.Contains("Expanded", store.Stages);
        Assert.Contains("Prepared", store.Stages);
        Assert.Contains("Registered", store.Stages);
        Assert.Contains("Enabling", store.Stages);
        Assert.True(WinReInfo.Parse(fake.WinReInfo()).PointsTo(0, 3));
    }
    [Theory, InlineData(false), InlineData(true)]
    public void DisableThatLeavesImageOnRecoveryIsExplicitlyStagedAndCanResume(bool failStaging)
    {
        var state = Initial();
        var fake = new Fake(state) { DisableLeavesImageOnRecovery = true, FailAt = failStaging ? "StageImage" : null };
        var store = new Store();
        var result = new OperationRunner(fake, 'C', recoveryStore: store).Execute(state, Request(), new(true));
        if (failStaging)
        {
            Assert.True(result.Incomplete);
            Assert.Equal("Staging", store.Value!.Stage);
            Assert.DoesNotContain("DeleteRecovery", fake.Steps);
            Assert.True(fake.Enabled);
            fake.FailAt = null;
            result = new RecoveryRebuildRunner(fake, fake, store, 'C').Continue(store.Value!, false);
        }
        Assert.True(result.Succeeded, result.Message);
        Assert.True(fake.Staged);
        Assert.True(fake.Steps.IndexOf("StageImage") < fake.Steps.IndexOf("DeleteRecovery"));
        Assert.Null(store.Value);
    }

    [Fact] public void AbortAfterDisableRestoresEvenWhenFailureCannotBeSaved()
    {
        var state = Initial(); var fake = new Fake(state) { FailAt = "DeleteRecovery" };
        var store = new FailingStore(); var log = new List<string>();
        var result = new OperationRunner(fake, 'C', recoveryStore: store).Execute(state, Request(), new(true), log.Add);
        Assert.False(result.Succeeded);
        Assert.True(fake.Enabled);
        Assert.Contains("WinRE: Enabled", result.Message);
        Assert.Contains(log, line => line.Contains("Windows RE status: Enabled"));
        Assert.Equal(C().Offset, fake.State.Partitions.Single(p => p.Letter == 'C').Offset);
    }
    private sealed class FailingStore : IPendingRecoveryStore
    {
        public PendingRecovery? Load() => null;
        public void Save(PendingRecovery pending) { if (pending.Failure is not null) throw new IOException("failure record unavailable"); }
        public void Clear() { }
    }

    [Fact] public void PreviewPlacesNewRecoveryAtEndAndPendingRoundTrips()
    {
        var state = Initial();
        Assert.True(RecoveryRebuild.TryGeometry(state, Request(99 * G), 'C', out var plan, out var reason), reason);
        var after = PartitionRules.Layout(state, 0, Request(99 * G), 'C');
        Assert.Equal(G, after.Single(p => p.Name == "C").Offset);
        Assert.Equal(199 * G, after.Single(p => p.Name == "C").Size);
        Assert.Equal(plan!.NewRecoveryOffset, after.Single(p => p.Name == "系統／復原").Offset);
        Assert.Equal(state.Disks[0].Size, after.Sum(p => (decimal)p.Size));
        var pending = new PendingRecovery(plan with { ImageBytes = G / 2 }, "Created", 3);
        Assert.Equal(pending, StorageJson.Deserialize<PendingRecovery>(System.Text.Json.JsonSerializer.Serialize(pending, StorageJson.Options)));
    }
    [Theory][InlineData("Disable")][InlineData("DeleteRecovery")][InlineData("Resize")][InlineData("CreateRecovery")][InlineData("Prepare")][InlineData("Register")][InlineData("Enable")]
    public void EveryFailedStepCanResume(string failAt)
    {
        var state = Initial(); var fake = new Fake(state) { FailAt = failAt }; var store = new Store();
        var runner = new OperationRunner(fake, 'C', recoveryStore: store);
        var failed = runner.Execute(state, Request(), new(true));
        Assert.False(failed.Succeeded);
        Assert.True(failed.Incomplete);
        Assert.NotNull(store.Value);
        Assert.Contains(failAt, fake.Steps);
        Assert.Equal(failAt == "Enable" || failAt == "Disable" ? failAt : "Enable", fake.Steps.Last());
        Assert.Contains(failAt == "Enable" ? "WinRE: Disabled" : "WinRE: Enabled", failed.Message);
        fake.FailAt = null;
        var resumed = new RecoveryRebuildRunner(fake, fake, store, 'C').Continue(store.Value!, false);
        Assert.True(resumed.Succeeded, resumed.Message);
        Assert.Null(store.Value);
        Assert.True(fake.Enabled);
        Assert.Equal(110 * G, fake.State.Partitions.Single(p => p.Letter == 'C').Size);
    }
    [Theory][InlineData("DeleteRecovery")][InlineData("Resize")][InlineData("CreateRecovery")][InlineData("Prepare")][InlineData("Enable")]
    public void CrashAfterMutationCanResumeWithoutRepeatingDestructiveWork(string failAt)
    {
        var state = Initial(); var fake = new Fake(state) { FailAt = failAt, FailAfterMutation = true }; var store = new Store();
        var failed = new OperationRunner(fake, 'C', recoveryStore: store).Execute(state, Request(), new(true));
        Assert.True(failed.Incomplete);
        fake.FailAt = null;
        var result = new RecoveryRebuildRunner(fake, fake, store, 'C').Continue(store.Value!, false);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(1, fake.Steps.Count(x => x == failAt));
    }
    [Fact] public void EnableOnlyBeforeDeletionRestoresOriginalAndClearsPending()
    {
        var state = Initial(); var fake = new Fake(state) { FailAt = "DeleteRecovery" }; var store = new Store();
        Assert.True(new OperationRunner(fake, 'C', recoveryStore: store).Execute(state, Request(), new(true)).Incomplete);
        fake.FailAt = null;
        var result = new RecoveryRebuildRunner(fake, fake, store, 'C').Continue(store.Value!, true);
        Assert.True(result.Succeeded, result.Message);
        Assert.Null(store.Value);
        Assert.Equal(2, fake.LocationPart);
    }
    [Fact] public void EnableOnlyAfterDeletionLeavesResumableStateOnC()
    {
        var state = Initial(); var fake = new Fake(state) { FailAt = "Resize" }; var store = new Store();
        Assert.True(new OperationRunner(fake, 'C', recoveryStore: store).Execute(state, Request(), new(true)).Incomplete);
        fake.FailAt = null;
        var fallback = new RecoveryRebuildRunner(fake, fake, store, 'C').Continue(store.Value!, true);
        Assert.False(fallback.Succeeded);
        Assert.True(fake.Enabled);
        Assert.Equal(1, fake.LocationPart);
        Assert.NotNull(store.Value);
        var resumed = new RecoveryRebuildRunner(fake, fake, store, 'C').Continue(store.Value!, false);
        Assert.True(resumed.Succeeded, resumed.Message);
    }
    [Fact] public void OtherWindowsWinReAndOemFilesBlockBeforeMutation()
    {
        var state = Initial(); var fake = new Fake(state) { LocationPart = 9 }; var store = new Store();
        var result = new OperationRunner(fake, 'C', recoveryStore: store).Execute(state, Request(), new(true));
        Assert.False(result.Succeeded); Assert.Contains("其他 Windows", result.Message); Assert.Empty(fake.Steps);
        fake.LocationPart = 2; fake.Standard = false;
        result = new OperationRunner(fake, 'C', recoveryStore: store).Execute(state, Request(), new(true));
        Assert.False(result.Succeeded); Assert.Contains("OEM", result.Message); Assert.Empty(fake.Steps);
    }
    [Fact] public void AlreadyDisabledWinReWithStagedImageCanRebuild()
    {
        var state = Initial(); var fake = new Fake(state) { Enabled = false, Staged = true }; var store = new Store();
        var result = new OperationRunner(fake, 'C', recoveryStore: store).Execute(state, Request(), new(true));
        Assert.True(result.Succeeded, result.Message);
        Assert.DoesNotContain("Disable", fake.Steps);
    }
    [Fact] public void MissingImageOrInsufficientCFreeSpaceBlocksBeforeMutation()
    {
        var state = Initial(); var fake = new Fake(state) { ImageSize = 0 }; var store = new Store();
        Assert.False(new OperationRunner(fake, 'C', recoveryStore: store).Execute(state, Request(), new(true)).Succeeded);
        fake.ImageSize = 60 * G;
        Assert.False(new OperationRunner(fake, 'C', recoveryStore: store).Execute(state, Request(), new(true)).Succeeded);
        Assert.Empty(fake.Steps);
    }
    [Fact] public void DisabledWinReWithoutLocationDoesNotAuthorizeDataDriveRecovery()
    {
        var state = Initial() with { Partitions = [C() with { Size = 50 * G },
            C() with { Number = 2, Offset = 51 * G, Size = 50 * G, Letter = 'D', IsBoot = false },
            R() with { Number = 3, Offset = 101 * G }] };
        var fake = new Fake(state) { Enabled = false, Staged = true, LocationPart = 3 }; var store = new Store();
        var request = new OperationRequest(Operation.Expand, 0, 2, 10 * G, RebuildRecovery: true);
        var result = new OperationRunner(fake, 'C', recoveryStore: store).Execute(state, request, new(true));
        Assert.False(result.Succeeded);
        Assert.Empty(fake.Steps);
    }
    [Fact] public void DataDriveCanExpandOnlyWhenWinReBelongsToRunningWindows()
    {
        var state = Initial() with { Partitions = [C() with { Size = 50 * G },
            C() with { Number = 2, Offset = 51 * G, Size = 50 * G, Letter = 'D', IsBoot = false },
            R() with { Number = 3, Offset = 101 * G }] };
        var fake = new Fake(state) { LocationPart = 3 }; var store = new Store();
        var request = new OperationRequest(Operation.Expand, 0, 2, 10 * G, RebuildRecovery: true);
        var result = new OperationRunner(fake, 'C', recoveryStore: store).Execute(state, request, new(true));
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(60 * G, fake.State.Partitions.Single(p => p.Letter == 'D').Size);
        Assert.Equal(51 * G, fake.State.Partitions.Single(p => p.Letter == 'D').Offset);
    }
    [Fact] public void OtherWindowsDataDriveRequiresConfirmationAndNoHibernation()
    {
        var state = Initial() with { Partitions = [C() with { Size = 50 * G },
            C() with { Number = 2, Offset = 51 * G, Size = 50 * G, Letter = 'D', IsBoot = false },
            R() with { Number = 3, Offset = 101 * G }] };
        var fake = new Fake(state) { LocationPart = 3, ProbeState = new(true, HibernationState.None, []) }; var store = new Store();
        var request = new OperationRequest(Operation.Expand, 0, 2, 10 * G, RebuildRecovery: true);
        var runner = new OperationRunner(fake, 'C', fake, recoveryStore: store);
        Assert.False(runner.Execute(state, request, new(true)).Succeeded);
        Assert.Empty(fake.Steps);
        fake.ProbeState = new(true, HibernationState.Active, []);
        Assert.False(runner.Execute(state, request, new(true, OtherSystemConfirmed: true)).Succeeded);
        Assert.Empty(fake.Steps);
        fake.ProbeState = new(true, HibernationState.None, []);
        Assert.True(runner.Execute(state, request, new(true, OtherSystemConfirmed: true)).Succeeded);
    }
    [Fact] public void FailedReadOnlyScanIsReportedAfterVerifiedWinReRebuild()
    {
        var state = Initial(); var fake = new Fake(state) { BadScan = true }; var store = new Store();
        var result = new OperationRunner(fake, 'C', recoveryStore: store).Execute(state, Request(), new(true));
        Assert.True(result.Succeeded, result.Message);
        Assert.Contains(result.Checks!, x => x.Message.Contains("scan unavailable"));
        Assert.Null(store.Value);
    }
    [Fact] public void MultipleRecoveryPartitionsAndBitLockerBlock()
    {
        var state = Initial(); var fake = new Fake(state); var store = new Store();
        var extra = state with { Partitions = [.. state.Partitions, R() with { DiskNumber = 1, Number = 4 }] };
        Assert.False(new OperationRunner(fake, 'C', recoveryStore: store).Execute(extra, Request(), new(true)).Succeeded);
        var encrypted = state with { Partitions = state.Partitions.Select(p => p.Letter == 'C' ? p with { IsEncrypted = true } : p).ToArray() };
        fake.State = encrypted;
        Assert.False(new OperationRunner(fake, 'C', recoveryStore: store).Execute(encrypted, Request(), new(true)).Succeeded);
        Assert.Empty(fake.Steps);
    }
}
