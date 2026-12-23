using PartitionTW.Core;

namespace PartitionTW.Tests;

// Power loss at every merge and move fault point, then "check and continue" in a fresh runner.
public partial class MergeRunnerTests
{
    public static readonly string[] MovePoints =
    [
        "merge.after-pending-save", "move.after-fence", "move.after-stage-write", "move.after-journal-staged", "move.disk-write.partial",
        "move.after-disk-write", "move.after-verify", "move.after-journal-completed", "move.before-setlayout", "move.after-setlayout",
        "move.before-letter", "merge.after-expand"
    ];
    public static readonly string[] RecoveryPoints =
    [
        "merge.after-pending-save", "recovery.after-disable", "recovery.after-stage", "recovery.after-delete", "recovery.after-create",
        "recovery.after-prepare", "recovery.after-register", "merge.after-expand"
    ];
    public static IEnumerable<object[]> MoveCrashCases() => from p in MovePoints from fence in new[] { true, false } where fence || p != "move.after-fence" select new object[] { p, fence };
    public static IEnumerable<object[]> RecoveryCrashCases() => RecoveryPoints.Select(x => new object[] { x });

    private static (MemoryStateFileSystem Fs, SecureStateDirectory Area) NewArea()
    {
        var fs = new MemoryStateFileSystem();
        return (fs, new SecureStateDirectory(fs, TestState.Root()));
    }
    private static MergeRunner Runner(Fake fake, Store store, SecureStateDirectory area, IFaultPoint? faults = null, bool fence = true,
        ISleepGuard? guard = null, int interval = 64, List<string>? log = null) =>
        new(fake, fake, fake, store, area, 'C') { Faults = faults, UseFence = fence, SleepGuard = guard ?? NoSleepGuard.Instance, LayoutCheckInterval = interval, Log = log is null ? null : log.Add };

    private static bool NoMoveLeftovers(MemoryStateFileSystem fs) =>
        !fs.Nodes.Keys.Any(x => x.Contains("move-", StringComparison.Ordinal) || x.EndsWith(MoveEngine.StageName, StringComparison.Ordinal) ||
            x.EndsWith(MoveEngine.JournalName, StringComparison.Ordinal));

    [Theory, MemberData(nameof(MoveCrashCases))]
    public void MoveCrashAtEveryPointResumesWithIdenticalData(string point, bool useFence)
    {
        var (fake, store, plan, dir) = Setup();
        try
        {
            var (fs, area) = NewArea();
            var diskPath = Path.Combine(dir, "disk.bin");
            var original = File.ReadAllBytes(diskPath).AsSpan(2 * (int)M, 2 * (int)M).ToArray();
            var before = fake.Layout.Partitions[1];
            var crash = new CrashAt(point);
            Assert.Throws<SimulatedPowerLossException>(() => Runner(fake, store, area, crash, useFence).Start(fake.Snapshot, plan, new(true)));
            Assert.NotNull(store.Value);
            Assert.Null(store.Value!.Failure); // a power loss saves nothing extra
            var stepsBefore = store.Value.StepIndex;
            if (useFence && stepsBefore == 0 && point is not "merge.after-pending-save" and not "move.after-setlayout" and not "move.before-letter")
                Assert.Equal(before.Attributes | MergeRunner.Fence, fake.Layout.Partitions[1].Attributes);
            var result = Runner(fake, store, area, fence: useFence).Continue(store.Value);
            Assert.True(result.Succeeded, result.Message);
            Assert.Null(store.Value);
            var moved = fake.Layout.Partitions[1];
            Assert.Equal(plan.Steps[0].DestinationOffset, moved.Offset);
            Assert.Equal(before.Attributes, moved.Attributes);
            Assert.Equal('D', fake.Snapshot.Partitions.Single(x => x.Number == 2).Letter);
            Assert.Equal(original, File.ReadAllBytes(diskPath).AsSpan((int)moved.Offset, 2 * (int)M).ToArray());
            Assert.Equal(plan.Steps.Single(x => x.Kind == MergeStepKind.Expand).Size, fake.Snapshot.Partitions.Single(x => x.Number == 1).Size);
            Assert.True(NoMoveLeftovers(fs), string.Join(", ", fs.Nodes.Keys));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory, MemberData(nameof(RecoveryCrashCases))]
    public void RecoveryMergeCrashAtEveryPointResumesAndReenablesWinRe(string point)
    {
        var (fake, store, plan, dir) = SetupRecovery();
        try
        {
            var (_, area) = NewArea();
            Assert.Throws<SimulatedPowerLossException>(() => Runner(fake, store, area, new CrashAt(point)).Start(fake.Snapshot, plan, new(true)));
            Assert.NotNull(store.Value);
            Assert.Equal(new string('a', 64), store.Value!.RecoveryImageSha256);
            var result = Runner(fake, store, area).Continue(store.Value);
            Assert.True(result.Succeeded, result.Message);
            Assert.Null(store.Value);
            Assert.True(fake.WinReEnabled);
            Assert.Equal(3, fake.RegisteredPartition);
            Assert.Equal(plan.Steps.Single(x => x.Kind == MergeStepKind.Expand).Size, fake.Snapshot.Partitions.Single(x => x.Number == 1).Size);
            Assert.Single(fake.Layout.Partitions, x => x.Number == 3);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("ABABABABABABABABABABABABABABABABABABABABABABABABABABABABABABABAB")]
    public void StagedWinReHashMismatchStopsBeforeDeletingRecovery(string staged)
    {
        var (fake, store, plan, dir) = SetupRecovery();
        try
        {
            fake.StagedHash = staged;
            var result = Runner(fake, store, NewArea().Area).Start(fake.Snapshot, plan, new(true));
            Assert.False(result.Succeeded);
            Assert.True(result.Incomplete);
            Assert.Equal(MergeFailure.WinReImageMismatch, store.Value!.FailureCode);
            Assert.Equal(2, fake.Layout.Partitions.Count); // the old recovery partition is untouched
            Assert.True(fake.WinReEnabled); // and WinRE is turned back on
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void StagedHashIsComparedCaseInsensitively()
    {
        var (fake, store, plan, dir) = SetupRecovery();
        try
        {
            fake.StagedHash = new string('A', 64);
            var result = Runner(fake, store, NewArea().Area).Start(fake.Snapshot, plan, new(true));
            Assert.True(result.Succeeded, result.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void UnreadableImageHashRefusesToStart()
    {
        var (fake, store, plan, dir) = SetupRecovery();
        try
        {
            fake.ImageHash = "not-a-hash";
            var result = Runner(fake, store, NewArea().Area).Start(fake.Snapshot, plan, new(true));
            Assert.False(result.Succeeded);
            Assert.Contains("winre.wim 的雜湊", result.Message);
            Assert.Null(store.Value);
            Assert.True(fake.WinReEnabled);
        }
        finally { Directory.Delete(dir, true); }
    }

    private sealed class Battery(Fake fake) : IStorageProvider
    {
        public int Calls;
        public int FailAfter = int.MaxValue;
        public bool IsOnAcPower() => ++Calls <= FailAfter;
        public StorageSnapshot Read() => fake.Read();
        public StorageSnapshot ReadDisk(int disk, int partition = -1, ulong offset = 0) => fake.ReadDisk(disk, partition, offset);
        public bool IsLetterAvailable(char letter) => true;
        public void Resize(int disk, int partition, ulong size) => fake.Resize(disk, partition, size);
        public int Create(int disk, ulong offset, ulong size) => throw new NotSupportedException();
        public void Format(int disk, int partition, FileSystemKind kind) => throw new NotSupportedException();
        public void SetLabel(int disk, int partition, string label) => throw new NotSupportedException();
        public void SetLetter(int disk, int partition, char letter) => fake.SetLetter(disk, partition, letter);
        public void Delete(int disk, int partition) => throw new NotSupportedException();
        public ScanResult Scan(int disk, int partition) => fake.Scan(disk, partition);
        public string Repair(char letter, bool systemDrive) => throw new NotSupportedException();
    }

    [Fact]
    public void AcLossDuringRunnerMoveSavesPausedCodeAndKeepsFence()
    {
        var (fake, store, plan, dir) = SetupLarge();
        try
        {
            var (fs, area) = NewArea();
            var battery = new Battery(fake) { FailAfter = 2 }; // Start + Continue pass, first chunk boundary fails
            var guard = new CountingSleepGuard();
            var points = new RecordPoints();
            var result = new MergeRunner(battery, fake, fake, store, area, 'C') { SleepGuard = guard, Faults = points }.Start(fake.Snapshot, plan, new(true));
            Assert.False(result.Succeeded);
            Assert.True(result.Incomplete);
            Assert.Contains("move.ac-lost", points.Hits);
            Assert.Equal(MergeFailure.PausedOnBattery, store.Value!.FailureCode);
            Assert.Equal(MergeRunner.Fence | 0x100, fake.Layout.Partitions[1].Attributes);
            Assert.Equal(0, guard.Active);
            Assert.Equal(1, guard.Taken);
            var engine = new MoveEngine(area.Child(MergeRunner.MoveDirectory(store.Value.StepIndex)));
            Assert.False(engine.HasNoRawWrites());
            var resumed = Runner(fake, store, area, guard: guard).Continue(store.Value);
            Assert.True(resumed.Succeeded, resumed.Message);
            Assert.Equal(0, guard.Active);
            Assert.Equal(2, guard.Taken);
            Assert.True(NoMoveLeftovers(fs));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory, InlineData(1), InlineData(2)]
    public void LayoutChangedByAnotherProgramPausesWithDiskChanged(int interval)
    {
        var (fake, store, plan, dir) = SetupLarge();
        try
        {
            var (_, area) = NewArea();
            var points = new RecordPoints();
            var tamper = new TamperOnChunk(fake, points);
            var result = Runner(fake, store, area, tamper, interval: interval).Start(fake.Snapshot, plan, new(true));
            Assert.False(result.Succeeded);
            Assert.True(result.Incomplete);
            Assert.Equal(MergeFailure.DiskChanged, store.Value!.FailureCode);
            Assert.Contains("move.disk-changed", points.Hits);
        }
        finally { Directory.Delete(dir, true); }
    }

    // After the first completed chunk, another program resizes the moving partition.
    private sealed class TamperOnChunk(Fake fake, RecordPoints inner) : IFaultPoint
    {
        public void Hit(string name)
        {
            inner.Hit(name);
            if (name == "move.after-journal-completed" && inner.Hits.Count(x => x == name) == 1)
                fake.Layout = fake.Layout with { Partitions = fake.Layout.Partitions.Select(x => x.Number == 2 ? x with { Size = x.Size + M } : x).ToArray() };
        }
    }

    [Fact]
    public void DiskIdentityChangeIsReportedAsDiskChanged()
    {
        var (fake, store, plan, dir) = Setup();
        try
        {
            var (_, area) = NewArea();
            Assert.Throws<SimulatedPowerLossException>(() => Runner(fake, store, area, new CrashAt("move.after-verify")).Start(fake.Snapshot, plan, new(true)));
            fake.Layout = fake.Layout with { Id = Guid.NewGuid() };
            var result = Runner(fake, store, area).Continue(store.Value!);
            Assert.False(result.Succeeded);
            Assert.Equal(MergeFailure.DiskChanged, store.Value!.FailureCode);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void FenceIsSetAfterLockAndClearedInTheFinalLayoutWrite()
    {
        var (fake, store, plan, dir) = Setup();
        try
        {
            var log = new List<string>();
            var result = Runner(fake, store, NewArea().Area, log: log).Start(fake.Snapshot, plan, new(true));
            Assert.True(result.Succeeded, result.Message);
            var set = log.FindIndex(x => x.StartsWith("FENCE set", StringComparison.Ordinal));
            var cleared = log.FindIndex(x => x.StartsWith("FENCE cleared", StringComparison.Ordinal));
            Assert.True(set >= 0 && cleared > set);
            Assert.Equal(0x100UL, fake.Layout.Partitions[1].Attributes);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void FenceDisabledIsLoggedAndNeverHidesThePartition()
    {
        var (fake, store, plan, dir) = Setup();
        try
        {
            var log = new List<string>();
            Assert.Throws<SimulatedPowerLossException>(() => Runner(fake, store, NewArea().Area, new CrashAt("move.after-verify"), fence: false, log: log)
                .Start(fake.Snapshot, plan, new(true)));
            Assert.Contains(log, x => x.StartsWith("FENCE disabled", StringComparison.Ordinal));
            Assert.Equal(0x100UL, fake.Layout.Partitions[1].Attributes);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void StartRejectsPartitionThatAlreadyCarriesFenceBits()
    {
        var (fake, store, plan, dir) = Setup();
        try
        {
            fake.Layout = fake.Layout with { Partitions = fake.Layout.Partitions.Select(x => x.Number == 2 ? x with { Attributes = x.Attributes | MergeRunner.Hidden } : x).ToArray() };
            var result = Runner(fake, store, NewArea().Area).Start(fake.Snapshot, plan, new(true));
            Assert.False(result.Succeeded);
            Assert.Null(store.Value);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SleepGuardIsBalancedOnSuccessFailureAndPowerLoss()
    {
        var (fake, store, plan, dir) = Setup();
        try
        {
            var guard = new CountingSleepGuard();
            var area = NewArea().Area;
            Assert.Throws<SimulatedPowerLossException>(() => Runner(fake, store, area, new CrashAt("move.after-disk-write"), guard: guard).Start(fake.Snapshot, plan, new(true)));
            Assert.Equal(0, guard.Active);
            fake.FailCommit = true;
            Assert.False(Runner(fake, store, area, guard: guard).Continue(store.Value!).Succeeded);
            Assert.Equal(0, guard.Active);
            Assert.True(Runner(fake, store, area, guard: guard).Continue(store.Value!).Succeeded);
            Assert.Equal(0, guard.Active);
            Assert.Equal(3, guard.Taken);
            Assert.Equal(1, guard.MaxActive);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("merge.after-pending-save", true)]
    [InlineData("move.after-fence", true)]
    [InlineData("move.after-stage-write", true)]
    [InlineData("move.after-journal-staged", false)]
    [InlineData("move.after-disk-write", false)]
    [InlineData("move.after-setlayout", false)]
    public void MergeAbandonAllowedOnlyBeforeRawWrites(string point, bool allowed)
    {
        var (fake, store, plan, dir) = Setup();
        try
        {
            var (fs, area) = NewArea();
            Assert.Throws<SimulatedPowerLossException>(() => Runner(fake, store, area, new CrashAt(point)).Start(fake.Snapshot, plan, new(true)));
            var runner = Runner(fake, store, area);
            var decision = runner.CheckAbandon(store.Value!, _ => fake.Layout);
            Assert.Equal(allowed, decision.Allowed);
            if (!allowed) return;
            Assert.Equal(AbandonCase.NoRawWrites, decision.Case);
            var result = runner.Abandon(store.Value!, _ => fake.Layout);
            Assert.True(result.Succeeded, result.Message);
            Assert.Null(store.Value);
            Assert.Equal(0x100UL, fake.Layout.Partitions[1].Attributes);
            Assert.Equal(2 * M, fake.Layout.Partitions[1].Offset);
            Assert.Equal('D', fake.Snapshot.Partitions.Single(x => x.Number == 2).Letter);
            Assert.True(NoMoveLeftovers(fs));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void MergeAbandonWhenDiskMissingOrUnreadable()
    {
        var (fake, store, plan, dir) = Setup();
        try
        {
            var area = NewArea().Area;
            Assert.Throws<SimulatedPowerLossException>(() => Runner(fake, store, area, new CrashAt("move.after-verify")).Start(fake.Snapshot, plan, new(true)));
            var runner = Runner(fake, store, area);
            Assert.Equal(AbandonCase.DiskMissing, runner.CheckAbandon(store.Value!, _ => null).Case);
            var denied = runner.CheckAbandon(store.Value!, _ => throw new InvalidOperationException("無法讀取磁碟"));
            Assert.False(denied.Allowed);
            Assert.True(runner.Abandon(store.Value!, _ => null).Succeeded);
            Assert.Null(store.Value);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void CompletedMergeWithScanIssuesKeepsRecordUntilAbandoned()
    {
        var (fake, store, plan, dir) = Setup();
        try
        {
            var scanFake = new ScanIssues(fake);
            var area = NewArea().Area;
            var runner = new MergeRunner(scanFake, fake, fake, store, area, 'C');
            var result = runner.Start(fake.Snapshot, plan, new(true));
            Assert.False(result.Succeeded);
            Assert.True(result.Incomplete);
            Assert.Equal(MergeFailure.ScanIssues, store.Value!.FailureCode);
            Assert.Equal(plan.Steps.Count, store.Value.StepIndex);
            Assert.Equal(AbandonCase.CompletedWithScanIssues, runner.CheckAbandon(store.Value, _ => fake.Layout).Case);
            Assert.True(runner.Abandon(store.Value, _ => fake.Layout).Succeeded);
            Assert.Null(store.Value);
        }
        finally { Directory.Delete(dir, true); }
    }

    private sealed class ScanIssues(Fake fake) : IStorageProvider
    {
        public bool IsOnAcPower() => true;
        public StorageSnapshot Read() => fake.Read();
        public StorageSnapshot ReadDisk(int disk, int partition = -1, ulong offset = 0) => fake.ReadDisk(disk, partition, offset);
        public bool IsLetterAvailable(char letter) => true;
        public void Resize(int disk, int partition, ulong size) => fake.Resize(disk, partition, size);
        public int Create(int disk, ulong offset, ulong size) => throw new NotSupportedException();
        public void Format(int disk, int partition, FileSystemKind kind) => throw new NotSupportedException();
        public void SetLabel(int disk, int partition, string label) => throw new NotSupportedException();
        public void SetLetter(int disk, int partition, char letter) => fake.SetLetter(disk, partition, letter);
        public void Delete(int disk, int partition) => throw new NotSupportedException();
        public ScanResult Scan(int disk, int partition) => fake.Scan(disk, partition) with { HasErrors = true };
        public string Repair(char letter, bool systemDrive) => throw new NotSupportedException();
    }

    [Theory, InlineData(false), InlineData(true)]
    public void RetryWinReOnlyReenablesAndNeverMovesData(bool finished)
    {
        var (fake, store, plan, dir) = SetupRecovery();
        try
        {
            fake.FailEnable = true;
            var area = NewArea().Area;
            var result = Runner(fake, store, area).Start(fake.Snapshot, plan, new(true));
            Assert.False(result.Succeeded);
            Assert.False(fake.WinReEnabled);
            var pending = store.Value!;
            if (finished) store.Value = pending = pending with { StepIndex = plan.Steps.Count };
            var layout = fake.Layout;
            fake.FailEnable = false;
            var retry = Runner(fake, store, area).RetryWinRe(pending);
            Assert.True(retry.Succeeded, retry.Message);
            Assert.True(fake.WinReEnabled);
            Assert.Equal(layout, fake.Layout);
            Assert.Equal(finished, store.Value is null);
            Assert.Equal(!finished, retry.Incomplete);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void RetryWinReWhenEnableStillFailsGivesGuidance()
    {
        var (fake, store, plan, dir) = SetupRecovery();
        try
        {
            fake.FailEnable = true;
            var area = NewArea().Area;
            Runner(fake, store, area).Start(fake.Snapshot, plan, new(true));
            var retry = Runner(fake, store, area).RetryWinRe(store.Value!);
            Assert.False(retry.Succeeded);
            Assert.True(retry.Incomplete);
            Assert.Contains(WinReImage.Guidance, retry.Message);
            Assert.NotNull(store.Value);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void RetryWinReWithoutRecoveryStepIsRefused()
    {
        var (fake, store, plan, dir) = Setup();
        try
        {
            var pending = new PendingMerge(plan, fake.Layout.Id, [], 0);
            var retry = Runner(fake, store, NewArea().Area).RetryWinRe(pending);
            Assert.False(retry.Succeeded);
            Assert.True(retry.Incomplete);
        }
        finally { Directory.Delete(dir, true); }
    }

    // 24 MiB disk: C 1-2 MiB, D 2-18 MiB (16 MiB = two 8 MiB chunks), free 18-24 MiB.
    private static (Fake Fake, Store Store, MergePlan Plan, string Dir) SetupLarge()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ptw-merge-runner-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var disk = Path.Combine(dir, "disk.bin");
        var bytes = new byte[40 * (int)M];
        Random.Shared.NextBytes(bytes.AsSpan(2 * (int)M, 16 * (int)M));
        File.WriteAllBytes(disk, bytes);
        var fake = new Fake(disk);
        fake.Snapshot = new([new(0, 40 * M, PartitionStyle.Gpt, "File", false, false, false, false, false, Identity: "disk")],
            [Part(1, M, M, 'C'), Part(2, 2 * M, 16 * M, 'D')]);
        fake.Layout = fake.Layout with { Partitions = [fake.Layout.Partitions[0], fake.Layout.Partitions[1] with { Size = 16 * M }] };
        var checkedPlan = MergePlanner.Plan(fake.Snapshot, 0, 1, [18 * M], 'C');
        Assert.True(checkedPlan.Allowed, checkedPlan.Reason);
        return (fake, new Store(), checkedPlan.Plan!, dir);
    }
}
