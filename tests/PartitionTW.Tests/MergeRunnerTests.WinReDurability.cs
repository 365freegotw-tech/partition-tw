using PartitionTW.Core;

namespace PartitionTW.Tests;

// 825-fix3: a Windows 10 power loss 32 seconds after the old recovery partition was deleted left the staged
// System32\Recovery\winre.wim corrupt (same size, different SHA-256). The staged copy is now flushed to disk
// before the deletion, checked again before it is copied, and a hash mismatch after the deletion never enables WinRE.
public partial class MergeRunnerTests
{
    private const string Corrupt = "218bcb5bc663a0dfa931541200fcd8bf0f08476b9450b516fc085e28cd590e54";

    [Fact]
    public void RecoveryDeletionFlushesTheVerifiedStagedImageFirst()
    {
        var (fake, store, plan, dir) = SetupRecovery();
        try
        {
            var log = new List<string>();
            var result = Runner(fake, store, NewArea().Area, log: log).Start(fake.Snapshot, plan, new(true));
            Assert.True(result.Succeeded, result.Message);
            // Disable -> VerifyStaged (staged hash) -> Flush -> DeleteRecovery; later the staged copy is checked
            // again before it is copied (Register) and the copy before Enable.
            Assert.Equal(["SourceHash", "Disable", "StagedHash", "Flush", "DeleteRecovery", "StagedHash", "Register", "CopyHash", "Enable"], fake.Calls);
            Assert.Contains(log, x => x.StartsWith("WINRE flush volume=C: file=flushed elapsed_ms=", StringComparison.Ordinal) && x.EndsWith(" result=ok", StringComparison.Ordinal));
        }
        finally { Directory.Delete(dir, true); }
    }

    public static IEnumerable<object[]> FlushFailures() =>
    [
        [new IOException("FlushFileBuffers \\\\.\\C: 失敗：存取被拒。 (5)")],
        [new UnauthorizedAccessException("denied")],
        [new InvalidOperationException("volume handle")]
    ];

    [Theory, MemberData(nameof(FlushFailures))]
    public void FlushFailureNeverDeletesTheRecoveryPartitionAndRestoresWinRe(Exception failure)
    {
        var (fake, store, plan, dir) = SetupRecovery();
        try
        {
            fake.FlushFailure = failure;
            var log = new List<string>();
            var area = NewArea().Area;
            var result = Runner(fake, store, area, log: log).Start(fake.Snapshot, plan, new(true));
            Assert.False(result.Succeeded);
            Assert.True(result.Incomplete);
            Assert.Contains(WinReImage.FlushFailed, result.Message);
            Assert.DoesNotContain("DeleteRecovery", fake.Calls);
            Assert.Equal(2, fake.Layout.Partitions.Count);
            Assert.Equal(1, fake.EnableCalls); // the old recovery partition is intact: WinRE goes back to it
            Assert.True(fake.WinReEnabled);
            Assert.Equal(2, fake.WinRePartition);
            Assert.Equal(MergeFailure.Stopped, store.Value!.FailureCode);
            Assert.Equal(0, store.Value.StepIndex);
            Assert.Contains(log, x => x.StartsWith("WINRE flush elapsed_ms=", StringComparison.Ordinal) && x.Contains("result=failed", StringComparison.Ordinal));

            // After the cause is fixed, "check and continue" flushes again and completes.
            fake.FlushFailure = null;
            fake.Calls.Clear();
            var resumed = Runner(fake, store, area).Continue(store.Value);
            Assert.True(resumed.Succeeded, resumed.Message);
            Assert.True(fake.Calls.IndexOf("Flush") < fake.Calls.IndexOf("DeleteRecovery"));
            Assert.Equal(3, fake.RegisteredPartition);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void StagedMismatchBeforeDeletionStillRestoresTheOriginalWinRe()
    {
        var (fake, store, plan, dir) = SetupRecovery();
        try
        {
            fake.StagedHash = Corrupt;
            var result = Runner(fake, store, NewArea().Area).Start(fake.Snapshot, plan, new(true));
            Assert.False(result.Succeeded);
            Assert.Equal(MergeFailure.WinReImageMismatch, store.Value!.FailureCode);
            Assert.DoesNotContain("Flush", fake.Calls);
            Assert.DoesNotContain("DeleteRecovery", fake.Calls);
            Assert.Equal(1, fake.EnableCalls);
            Assert.True(fake.WinReEnabled);
            Assert.Equal(2, fake.WinRePartition);
            Assert.Contains("WinRE: Enabled", result.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    // The staged image is corrupted after the old recovery partition was deleted: either while the merge keeps
    // running, or by a power loss followed by "check and continue" (the 825-r4 Windows 10 case).
    [Theory, InlineData(false), InlineData(true)]
    public void CorruptStagedImageAfterDeletionIsNeverCopiedOrEnabled(bool powerLoss)
    {
        var (fake, store, plan, dir) = SetupRecovery();
        try
        {
            var area = NewArea().Area;
            var log = new List<string>();
            RunResult result;
            if (powerLoss)
            {
                Assert.Throws<SimulatedPowerLossException>(() => Runner(fake, store, area, new CrashAt("recovery.after-delete")).Start(fake.Snapshot, plan, new(true)));
                fake.StagedHash = Corrupt;
                result = Runner(fake, store, area, log: log).Continue(store.Value!);
            }
            else
                result = Runner(fake, store, area, new ActAt("recovery.after-delete", () => fake.StagedHash = Corrupt), log: log).Start(fake.Snapshot, plan, new(true));
            Assert.False(result.Succeeded);
            Assert.True(result.Incomplete);
            Assert.Equal(0, fake.EnableCalls);
            Assert.DoesNotContain("Enable", fake.Calls);
            Assert.DoesNotContain("Register", fake.Calls);
            Assert.False(fake.WinReEnabled);
            Assert.NotNull(store.Value);
            Assert.Equal(MergeFailure.WinReImageMismatch, store.Value!.FailureCode);
            Assert.Equal(MergeStepKind.RebuildRecovery, plan.Steps[store.Value.StepIndex].Kind);
            Assert.Contains(WinReImage.StagedCorrupt, result.Message);
            Assert.Contains("WinRE: Disabled", result.Message);
            Assert.DoesNotContain("WinRE: Enabled", result.Message);
            Assert.Contains(log, x => x.StartsWith("WINRE not re-enabled after image hash mismatch", StringComparison.Ordinal));

            // "Retry enabling WinRE only" must not enable the corrupt image either.
            var retry = Runner(fake, store, area).RetryWinRe(store.Value);
            Assert.False(retry.Succeeded);
            Assert.Contains(WinReImage.StagedCorrupt, retry.Message);
            Assert.Equal(0, fake.EnableCalls);
            Assert.DoesNotContain("Register", fake.Calls);
            Assert.NotNull(store.Value);

            // Once a good image is back in System32\Recovery, "check and continue" completes.
            fake.StagedHash = null;
            var resumed = Runner(fake, store, area).Continue(store.Value!);
            Assert.True(resumed.Succeeded, resumed.Message);
            Assert.True(fake.WinReEnabled);
            Assert.Equal(3, fake.WinRePartition);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void CopyHashMismatchOnTheNewPartitionIsNeverEnabled()
    {
        var (fake, store, plan, dir) = SetupRecovery();
        try
        {
            fake.CopyHash = Corrupt;
            var area = NewArea().Area;
            var result = Runner(fake, store, area).Start(fake.Snapshot, plan, new(true));
            Assert.False(result.Succeeded);
            Assert.True(result.Incomplete);
            Assert.Contains("Register", fake.Calls);
            Assert.Equal(0, fake.EnableCalls);
            Assert.False(fake.WinReEnabled);
            Assert.NotNull(store.Value);
            Assert.Equal(MergeFailure.WinReImageMismatch, store.Value!.FailureCode);
            Assert.Contains("新復原分割區上的 winre.wim 雜湊不符，未啟用。", result.Message);
            Assert.Contains("WinRE: Disabled", result.Message);

            var retry = Runner(fake, store, area).RetryWinRe(store.Value);
            Assert.False(retry.Succeeded);
            Assert.Equal(0, fake.EnableCalls);
            Assert.False(fake.WinReEnabled);
        }
        finally { Directory.Delete(dir, true); }
    }
}
