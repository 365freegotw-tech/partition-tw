using PartitionTW.Core;

namespace PartitionTW.Tests;

// Power loss at every recovery-rebuild fault point, then "check and continue".
public partial class RecoveryRebuildTests
{
    public static readonly string[] RebuildPoints =
    [
        "recovery.after-planned-save", "recovery.after-disable", "recovery.after-stage", "recovery.after-delete", "recovery.after-expand",
        "recovery.after-create", "recovery.after-prepare", "recovery.after-register", "recovery.enable.before", "recovery.after-enable"
    ];
    public static IEnumerable<object[]> RebuildCrashCases() =>
        from p in RebuildPoints from style in new[] { PartitionStyle.Gpt, PartitionStyle.Mbr } select new object[] { p, style };

    [Theory, MemberData(nameof(RebuildCrashCases))]
    public void RebuildCrashAtEveryPointResumesWithoutRepeatingDestructiveWork(string point, PartitionStyle style)
    {
        var state = Initial(style); var fake = new Fake(state); var store = new Store();
        var runner = new RecoveryRebuildRunner(fake, fake, store, 'C') { Faults = new CrashAt(point) };
        Assert.Throws<SimulatedPowerLossException>(() => runner.Start(state, Request(), new(true)));
        Assert.NotNull(store.Value);
        Assert.Null(store.Value!.Failure);
        Assert.Equal(new string('b', 64), store.Value.Plan.ImageSha256);
        var result = new RecoveryRebuildRunner(fake, fake, store, 'C').Continue(store.Value, false);
        Assert.True(result.Succeeded, result.Message);
        Assert.Null(store.Value);
        Assert.True(fake.Enabled);
        Assert.Equal(110 * G, fake.State.Partitions.Single(p => p.Letter == 'C').Size);
        Assert.Equal(G, fake.State.Partitions.Single(p => p.Letter == 'C').Offset);
        foreach (var step in new[] { "DeleteRecovery", "Resize", "CreateRecovery" })
            Assert.Equal(1, fake.Steps.Count(x => x == step));
        Assert.True(WinReInfo.Parse(fake.WinReInfo()).PointsTo(0, 3));
    }

    [Fact]
    public void RebuildFaultPointsAreHitInOrder()
    {
        var state = Initial(); var fake = new Fake(state); var store = new Store(); var points = new RecordPoints();
        var result = new RecoveryRebuildRunner(fake, fake, store, 'C') { Faults = points }.Start(state, Request(), new(true));
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(RebuildPoints, points.Hits);
    }

    [Theory]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData("1111111111111111111111111111111111111111111111111111111111111111")]
    public void StagedImageHashMismatchStopsBeforeDelete(string staged)
    {
        var state = Initial(); var fake = new Fake(state) { StagedHash = staged }; var store = new Store();
        var result = new RecoveryRebuildRunner(fake, fake, store, 'C').Start(state, Request(), new(true));
        Assert.False(result.Succeeded);
        Assert.True(result.Incomplete);
        Assert.DoesNotContain("DeleteRecovery", fake.Steps);
        Assert.True(fake.Enabled);
        Assert.Contains(fake.HashReads, x => x.Length == 0);
    }

    [Fact]
    public void CopiedImageHashMismatchAfterRegisterIsReported()
    {
        var state = Initial(); var fake = new Fake(state) { CopyHash = new string('9', 64) }; var store = new Store();
        var result = new RecoveryRebuildRunner(fake, fake, store, 'C').Start(state, Request(), new(true));
        Assert.False(result.Succeeded);
        Assert.True(result.Incomplete);
        Assert.Contains("Register", fake.Steps);
        Assert.NotNull(store.Value);
    }

    [Fact]
    public void LegacyRecordWithoutHashFallsBackToSourceImageHash()
    {
        var state = Initial(); var fake = new Fake(state) { FailAt = "DeleteRecovery" }; var store = new Store();
        Assert.True(new RecoveryRebuildRunner(fake, fake, store, 'C').Start(state, Request(), new(true)).Incomplete);
        fake.FailAt = null;
        // A record written by 0.3.2 has no image hash: the staged copy is compared with the image on the old partition.
        var legacy = store.Value! with { Plan = store.Value.Plan with { ImageSha256 = null } };
        fake.HashReads.Clear();
        var result = new RecoveryRebuildRunner(fake, fake, store, 'C').Continue(legacy, false);
        Assert.True(result.Succeeded, result.Message);
        Assert.Contains(fake.HashReads, x => x.Contains("partition2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void RebuildAbandonOnlyWhenDiskIsGone(bool present, bool probeError, bool allowed)
    {
        Assert.True(RecoveryRebuild.TryGeometry(Initial(), Request(), 'C', out var plan, out var reason), reason);
        var pending = new PendingRecovery(plan!, "Deleted");
        var disk = new DiskInfo(1, 202 * G, PartitionStyle.Gpt, "SATA", false, false, false, false, false,
            ProbeError: probeError ? "timeout" : null, Identity: present ? "disk-0" : "other-disk");
        var decision = RecoveryRebuildRunner.CheckAbandon(pending, new([disk], []));
        Assert.Equal(allowed, decision.Allowed);
        var store = new Store { Value = pending };
        var fake = new Fake(Initial());
        var result = new RecoveryRebuildRunner(fake, fake, store, 'C').Abandon(pending, new([disk], []));
        Assert.Equal(allowed, result.Succeeded);
        Assert.Equal(allowed, store.Value is null);
    }
}
