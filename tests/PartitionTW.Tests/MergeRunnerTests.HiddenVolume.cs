using PartitionTW.Core;

namespace PartitionTW.Tests;

// Win10 power-cut finding: after a restart the fenced partition has no letter or mount point, but Windows still
// mounts NTFS on the hidden volume, so raw writes into its range are refused unless it is locked and dismounted.
// Deleting the recovery partition also renumbers it (#5 -> #4), so the lock must use the live partition number.
public partial class MergeRunnerTests
{
    public static readonly string[] HiddenResumePoints =
    [
        "move.after-fence", "move.after-stage-write", "move.after-journal-staged", "move.disk-write.partial",
        "move.after-disk-write", "move.after-verify", "move.after-journal-completed", "move.before-setlayout"
    ];
    public static IEnumerable<object[]> HiddenResumeCases() => HiddenResumePoints.Select(x => new object[] { x });

    // C #1 at 1 MiB; D #5 at [2, 8) MiB. Moving D right by less than its size makes the destination overlap the source.
    private static (Fake Fake, Store Store, MergePlan Plan, string Dir) SetupOverlapping()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ptw-merge-hidden-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var disk = Path.Combine(dir, "disk.bin");
        var bytes = new byte[12 * (int)M];
        Random.Shared.NextBytes(bytes.AsSpan(2 * (int)M, 6 * (int)M));
        File.WriteAllBytes(disk, bytes);
        var fake = new Fake(disk);
        fake.Snapshot = fake.Snapshot with { Partitions = [Part(1, M, M, 'C'), Part(5, 2 * M, 6 * M, 'D')] };
        fake.Layout = fake.Layout with { Partitions = [fake.Layout.Partitions[0], fake.Layout.Partitions[1] with { Number = 5, Size = 6 * M }] };
        var free = 8 * M;
        var planned = MergePlanner.Plan(fake.Snapshot, 0, 1, [free], 'C');
        Assert.True(planned.Allowed, planned.Reason);
        var move = planned.Plan!.Steps.Single(x => x.Kind == MergeStepKind.Move);
        Assert.True(move.DestinationOffset - move.SourceOffset < move.Size, "destination must overlap the source");
        return (fake, new Store(), planned.Plan, dir);
    }

    // The recovery partition before D was deleted while Windows was down: D's live number changes from #5 to #4.
    private static void RenumberAfterRestart(Fake fake)
    {
        fake.Layout = fake.Layout with { Partitions = fake.Layout.Partitions.Select(x => x.Number == 5 ? x with { Number = 4 } : x).ToArray() };
        fake.Snapshot = fake.Snapshot with { Partitions = fake.Snapshot.Partitions.Select(x => x.Number == 5 ? x with { Number = 4 } : x).ToArray() };
    }

    [Fact]
    public void ProtectedDiskModelRefusesRawWritesIntoAMountedVolumeUntilLocked()
    {
        var (fake, _, _, dir) = SetupOverlapping();
        try
        {
            fake.ProtectMountedVolumes = true;
            var block = new byte[M];
            using (var disk = fake.OpenDisk(0))
            {
                disk.Position = (long)(8 * M); // unallocated: allowed
                disk.Write(block);
                disk.Position = (long)(7 * M); // inside hidden D: refused
                var denied = Assert.Throws<IOException>(() => disk.Write(block));
                Assert.Contains("存取被拒", denied.Message);
                using (fake.LockAndDismountPartition(0, 5, 2 * M, 6 * M)) { disk.Position = (long)(7 * M); disk.Write(block); }
            }
            Assert.Throws<IOException>(() => fake.LockAndDismountPartition(0, 5, 3 * M, 6 * M)); // wrong geometry
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory, MemberData(nameof(HiddenResumeCases))]
    public void FencedResumeLocksTheHiddenVolumeByItsLivePartitionNumber(string point)
    {
        var (fake, store, plan, dir) = SetupOverlapping();
        try
        {
            var (fs, area) = NewArea();
            fake.ProtectMountedVolumes = true;
            var diskPath = Path.Combine(dir, "disk.bin");
            var original = File.ReadAllBytes(diskPath).AsSpan(2 * (int)M, 6 * (int)M).ToArray();
            var before = fake.Layout.Partitions[1];
            Assert.Throws<SimulatedPowerLossException>(() => Runner(fake, store, area, new CrashAt(point)).Start(fake.Snapshot, plan, new(true)));
            Assert.Equal(1, fake.Locks);
            Assert.Equal(0, fake.Held);
            Assert.Equal(before.Attributes | MergeRunner.Fence, fake.Layout.Partitions[1].Attributes);
            Assert.Null(fake.Snapshot.Partitions.Single(x => x.Number == 5).Letter);
            RenumberAfterRestart(fake);
            var log = new List<string>();
            var result = Runner(fake, store, area, log: log).Continue(store.Value!);
            Assert.True(result.Succeeded, result.Message);
            Assert.Null(store.Value);
            Assert.Equal(1, fake.Locks);
            Assert.Equal((0, 4, before.Offset, before.Size), Assert.Single(fake.PartitionLocks));
            Assert.Equal(0, fake.Held);
            Assert.True(fake.HeldAtLayoutWrite[^1], "the final layout write must run while the hidden volume is locked");
            Assert.Contains(log, x => x.Contains("livePartition=4", StringComparison.Ordinal) &&
                x.Contains("locked and dismounted hidden volume", StringComparison.Ordinal));
            var moved = fake.Layout.Partitions[1];
            Assert.Equal((4, plan.Steps[0].DestinationOffset, before.Attributes), (moved.Number, moved.Offset, moved.Attributes));
            Assert.Equal('D', fake.Snapshot.Partitions.Single(x => x.Number == 4).Letter);
            Assert.Equal(original, File.ReadAllBytes(diskPath).AsSpan((int)moved.Offset, 6 * (int)M).ToArray());
            Assert.True(NoMoveLeftovers(fs), string.Join(", ", fs.Nodes.Keys));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory, InlineData("move.after-fence"), InlineData("move.after-disk-write")]
    public void FailedHiddenVolumeLockStopsWithoutWritingAndKeepsTheRecord(string point)
    {
        var (fake, store, plan, dir) = SetupOverlapping();
        try
        {
            var (_, area) = NewArea();
            fake.ProtectMountedVolumes = true;
            var diskPath = Path.Combine(dir, "disk.bin");
            Assert.Throws<SimulatedPowerLossException>(() => Runner(fake, store, area, new CrashAt(point)).Start(fake.Snapshot, plan, new(true)));
            RenumberAfterRestart(fake);
            var diskBefore = File.ReadAllBytes(diskPath);
            var layoutBefore = fake.Layout;
            var stepBefore = store.Value!.StepIndex;
            fake.FailPartitionLock = true;
            var log = new List<string>();
            var result = Runner(fake, store, area, log: log).Continue(store.Value!);
            Assert.False(result.Succeeded);
            Assert.True(result.Incomplete);
            Assert.StartsWith("暫時隱藏的資料槽無法安全鎖定，已停止，這次沒有寫入磁碟。", result.Message);
            Assert.DoesNotContain("FSCTL", result.Message);
            Assert.NotNull(store.Value);
            Assert.Equal(stepBefore, store.Value!.StepIndex);
            Assert.Equal(MergeFailure.Stopped, store.Value.FailureCode);
            Assert.Equal(diskBefore, File.ReadAllBytes(diskPath));
            Assert.Equal(layoutBefore.Partitions, fake.Layout.Partitions);
            Assert.Equal(0, fake.Held);
            Assert.Contains(log, x => x.Contains("livePartition=4", StringComparison.Ordinal) && x.Contains("FSCTL_LOCK_VOLUME refused", StringComparison.Ordinal));
            Assert.Equal((0, 4, 2 * M, 6 * M), Assert.Single(fake.PartitionLocks));

            fake.FailPartitionLock = false;
            var resumed = Runner(fake, store, area).Continue(store.Value);
            Assert.True(resumed.Succeeded, resumed.Message);
            Assert.Equal(plan.Steps[0].DestinationOffset, fake.Layout.Partitions[1].Offset);
        }
        finally { Directory.Delete(dir, true); }
    }
}
