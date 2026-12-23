using PartitionTW.Core;

namespace PartitionTW.Tests;

// 825-fix3: flush the staged winre.wim before the old recovery partition is deleted, check it again before it is
// copied, and never enable WinRE after a hash mismatch once the old partition is gone.
public partial class RecoveryRebuildTests
{
    private const string Corrupt = "218bcb5bc663a0dfa931541200fcd8bf0f08476b9450b516fc085e28cd590e54";

    [Fact]
    public void RebuildFlushesTheVerifiedStagedImageBeforeDeletingRecovery()
    {
        var state = Initial(); var fake = new Fake(state); var store = new Store(); var log = new List<string>();
        var result = new RecoveryRebuildRunner(fake, fake, store, 'C') { Log = log.Add }.Start(state, Request(), new(true));
        Assert.True(result.Succeeded, result.Message);
        var order = fake.Order;
        // Disable -> VerifyStaged -> Flush -> (deletion whitelist re-reads the hash) -> DeleteRecovery.
        Assert.Equal(["Disable", "StagedHash", "Flush", "StagedHash", "DeleteRecovery"], order.Take(5));
        // The staged copy is checked again right before Register.
        Assert.Equal("StagedHash", order[order.IndexOf("Register") - 1]);
        Assert.Equal(1, order.Count(x => x == "Flush"));
        Assert.Contains(log, x => x.StartsWith("WINRE flush volume=C: file=flushed elapsed_ms=", StringComparison.Ordinal) && x.EndsWith(" result=ok", StringComparison.Ordinal));
    }

    [Fact]
    public void RebuildFlushFailureNeverDeletesAndRestoresTheOriginalWinRe()
    {
        var state = Initial(); var fake = new Fake(state) { FailAt = "Flush" }; var store = new Store(); var log = new List<string>();
        var result = new RecoveryRebuildRunner(fake, fake, store, 'C') { Log = log.Add }.Start(state, Request(), new(true));
        Assert.False(result.Succeeded);
        Assert.True(result.Incomplete);
        Assert.Contains(WinReImage.FlushFailed, result.Message);
        Assert.DoesNotContain("DeleteRecovery", fake.Steps);
        Assert.Equal(1, fake.Steps.Count(x => x == "Enable"));
        Assert.True(fake.Enabled);
        Assert.Equal(2, fake.LocationPart);
        Assert.Equal("Disabled", store.Value!.Stage);
        Assert.Equal(MergeFailure.Stopped, store.Value.FailureCode);
        Assert.Contains(log, x => x.StartsWith("WINRE flush elapsed_ms=", StringComparison.Ordinal) && x.Contains("result=failed", StringComparison.Ordinal));

        fake.FailAt = null;
        var resumed = new RecoveryRebuildRunner(fake, fake, store, 'C').Continue(store.Value, false);
        Assert.True(resumed.Succeeded, resumed.Message);
        Assert.True(fake.Steps.LastIndexOf("Flush") < fake.Steps.IndexOf("DeleteRecovery"));
        Assert.True(WinReInfo.Parse(fake.WinReInfo()).PointsTo(0, 3));
    }

    [Fact]
    public void RebuildStagedMismatchBeforeDeletionStillRestoresTheOriginalWinRe()
    {
        var state = Initial(); var fake = new Fake(state) { StagedHash = Corrupt }; var store = new Store();
        var result = new RecoveryRebuildRunner(fake, fake, store, 'C').Start(state, Request(), new(true));
        Assert.False(result.Succeeded);
        Assert.DoesNotContain("Flush", fake.Steps);
        Assert.DoesNotContain("DeleteRecovery", fake.Steps);
        Assert.Equal(1, fake.Steps.Count(x => x == "Enable"));
        Assert.True(fake.Enabled);
        Assert.Equal(2, fake.LocationPart);
        Assert.Equal(MergeFailure.WinReImageMismatch, store.Value!.FailureCode);
    }

    // Corrupted after deletion: while the rebuild keeps running (caught by the check before Register), or by a power
    // loss followed by "check and continue" (caught by VerifyStaged on resume, with the old partition gone).
    [Theory]
    [InlineData("running", "recovery.after-prepare")]
    [InlineData("running", "recovery.after-delete")]
    [InlineData("power-loss", "recovery.after-delete")]
    [InlineData("power-loss", "recovery.after-prepare")]
    public void RebuildCorruptStagedImageAfterDeletionIsNeverCopiedOrEnabled(string mode, string point)
    {
        var state = Initial(); var fake = new Fake(state); var store = new Store(); var log = new List<string>();
        RunResult result;
        if (mode == "power-loss")
        {
            Assert.Throws<SimulatedPowerLossException>(() => new RecoveryRebuildRunner(fake, fake, store, 'C') { Faults = new CrashAt(point) }.Start(state, Request(), new(true)));
            fake.StagedHash = Corrupt;
            result = new RecoveryRebuildRunner(fake, fake, store, 'C') { Log = log.Add }.Continue(store.Value!, false);
        }
        else
            result = new RecoveryRebuildRunner(fake, fake, store, 'C') { Faults = new ActAt(point, () => fake.StagedHash = Corrupt), Log = log.Add }
                .Start(state, Request(), new(true));
        Assert.False(result.Succeeded);
        Assert.True(result.Incomplete);
        Assert.Contains("DeleteRecovery", fake.Steps);
        Assert.DoesNotContain("Register", fake.Steps);
        Assert.DoesNotContain("Enable", fake.Steps);
        Assert.False(fake.Enabled);
        Assert.NotNull(store.Value);
        Assert.Equal(MergeFailure.WinReImageMismatch, store.Value!.FailureCode);
        Assert.Contains("WinRE: Disabled", result.Message);
        Assert.Contains(log, x => x.StartsWith("WINRE not re-enabled after image hash mismatch", StringComparison.Ordinal));
        Assert.Equal(MergeFailure.WinReImageMismatch, PendingSummary.From(store.Value, DateTimeOffset.UnixEpoch).FailureCode);
        Assert.Null(StateValidation.Check(store.Value));

        // "Retry enabling WinRE only" does not enable the corrupt image either.
        var retry = new RecoveryRebuildRunner(fake, fake, store, 'C').Continue(store.Value, true);
        Assert.False(retry.Succeeded);
        Assert.DoesNotContain("Enable", fake.Steps);
        Assert.NotNull(store.Value);

        fake.StagedHash = null;
        var resumed = new RecoveryRebuildRunner(fake, fake, store, 'C').Continue(store.Value!, false);
        Assert.True(resumed.Succeeded, resumed.Message);
        Assert.True(WinReInfo.Parse(fake.WinReInfo()).PointsTo(0, 3));
    }

    [Fact]
    public void RebuildCopyHashMismatchIsNeverEnabled()
    {
        var state = Initial(); var fake = new Fake(state) { CopyHash = Corrupt }; var store = new Store();
        var result = new RecoveryRebuildRunner(fake, fake, store, 'C').Start(state, Request(), new(true));
        Assert.False(result.Succeeded);
        Assert.True(result.Incomplete);
        Assert.Contains("Register", fake.Steps);
        Assert.DoesNotContain("Enable", fake.Steps);
        Assert.False(fake.Enabled);
        Assert.NotNull(store.Value);
        Assert.Equal("Registering", store.Value!.Stage);
        Assert.Equal(MergeFailure.WinReImageMismatch, store.Value.FailureCode);
        Assert.Contains("新復原分割區上的 winre.wim 雜湊不符，未啟用。", result.Message);
        Assert.Contains("WinRE: Disabled", result.Message);
    }
}
