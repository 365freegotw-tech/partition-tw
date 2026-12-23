using System.Text;
using PartitionTW.Core;

namespace PartitionTW.Tests;

public class StatusBeaconTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 10, 0, 0, TimeSpan.FromHours(8));

    private static (MemoryStateFileSystem Fs, SecureStateDirectory State, SecureStateDirectory Status) Areas()
    {
        var fs = new MemoryStateFileSystem();
        return (fs, new SecureStateDirectory(fs, TestState.Root()), new SecureStateDirectory(fs, TestState.Root(), policy: StatePolicy.Status));
    }

    [Fact]
    public void NoPendingWritesEmptyDocument()
    {
        var (_, state, status) = Areas();
        Assert.True(new StatusBeacon(status, "0.4.0").TryRefresh(state));
        var document = StatusBeacon.Parse(status.Read(StatusBeacon.FileName));
        Assert.NotNull(document);
        Assert.Null(document!.Pending);
        Assert.Equal(-1, document.Disk);
        Assert.Equal("0.4.0", document.WorkerVersion);
    }

    [Fact]
    public void StatusFileUsesUsersReadOnlyDescriptor()
    {
        var (fs, state, status) = Areas();
        new StatusBeacon(status, "0.4.0").TryRefresh(state);
        var node = fs.Nodes.Single(x => x.Key.EndsWith(StatusBeacon.FileName, StringComparison.Ordinal)).Value;
        Assert.Equal(StatusAcl.FileSddl, node.Sddl);
        Assert.Null(StateAclPolicy.CheckStatus(new(false, false, node.Sddl, 1), false));
    }

    [Fact]
    public void PendingCreateSummaryHasNoInternalDetails()
    {
        var (_, state, status) = Areas();
        new PendingCreateStateStore(state).Save(StateEnvelopeTests.SampleCreate("Creating"));
        new StatusBeacon(status, "0.4.0").TryRefresh(state);
        var bytes = status.Read(StatusBeacon.FileName)!;
        var document = StatusBeacon.Parse(bytes)!;
        Assert.Equal(PendingSummary.Create, document.Pending);
        Assert.Equal(3, document.Step);
        Assert.Equal(5, document.Of);
        Assert.Equal("Creating", document.Stage);
        var text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("disk-0", text);
        Assert.DoesNotContain("sha256", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\\\", text);
    }

    [Fact]
    public void PendingMergeSummaryCarriesFailureCode()
    {
        var (_, state, status) = Areas();
        new PendingMergeStateStore(state).Save(StateEnvelopeTests.SampleMerge() with { FailureCode = MergeFailure.PausedOnBattery, Failure = "x" });
        new StatusBeacon(status, "0.4.0").TryRefresh(state);
        var document = StatusBeacon.Parse(status.Read(StatusBeacon.FileName))!;
        Assert.Equal(PendingSummary.Merge, document.Pending);
        Assert.Equal(MergeFailure.PausedOnBattery, document.FailureCode);
        Assert.Equal(1, document.Step);
    }

    [Fact]
    public void PendingRecoveryWithFailureIsStopped()
    {
        var summary = PendingSummary.From(StateEnvelopeTests.SampleRecovery() with { Failure = "x" }, Now);
        Assert.Equal(PendingSummary.Recovery, summary.Kind);
        Assert.Equal(MergeFailure.Stopped, summary.FailureCode);
        Assert.Equal(StateValidation.RecoveryStages.Count, summary.Of);
    }

    [Fact]
    public void FinishedMergeSummaryStaysInRange()
    {
        var merge = StateEnvelopeTests.SampleMerge();
        var summary = PendingSummary.From(merge with { StepIndex = merge.Plan.Steps.Count, FailureCode = MergeFailure.ScanIssues }, Now);
        Assert.Equal("Finished", summary.Stage);
        Assert.Equal(summary.Of, summary.Step);
    }

    [Fact]
    public void TamperedRecordIsReportedAsStateInvalid()
    {
        var (_, state, status) = Areas();
        state.Write(PendingMergeStateStore.FileName, Encoding.UTF8.GetBytes("{\"schema\":\"partitiontw.pending-merge\",\"v\":2}"));
        new StatusBeacon(status, "0.4.0").TryRefresh(state);
        var document = StatusBeacon.Parse(status.Read(StatusBeacon.FileName))!;
        Assert.Equal(PendingSummary.Unknown, document.Pending);
        Assert.Equal(PendingSummary.StateInvalid, document.FailureCode);
    }

    [Fact]
    public void StoreCallbackRefreshesBeaconOnSaveAndClear()
    {
        var (_, state, status) = Areas();
        var beacon = new StatusBeacon(status, "0.4.0");
        var store = new PendingCreateStateStore(state, () => beacon.TryRefresh(state));
        store.Save(StateEnvelopeTests.SampleCreate());
        Assert.Equal(PendingSummary.Create, StatusBeacon.Parse(status.Read(StatusBeacon.FileName))!.Pending);
        store.Clear();
        Assert.Null(StatusBeacon.Parse(status.Read(StatusBeacon.FileName))!.Pending);
    }

    [Fact]
    public void RoundTripKeepsEveryField()
    {
        var document = StatusBeacon.Document(new(PendingSummary.Merge, 2, 4, "Move", 1, MergeFailure.DiskChanged, Now), "0.4.0", Now);
        Assert.Equal(document, StatusBeacon.Parse(StatusBeacon.Serialize(document)));
        var text = Encoding.UTF8.GetString(StatusBeacon.Serialize(document));
        foreach (var name in new[] { "\"v\"", "\"pending\"", "\"step\"", "\"of\"", "\"stage\"", "\"disk\"", "\"failureCode\"", "\"updated\"", "\"workerVersion\"" })
            Assert.Contains(name, text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"v\":2,\"pending\":null,\"step\":0,\"of\":0,\"stage\":\"\",\"disk\":-1,\"failureCode\":null,\"updated\":\"2026-12-24T10:00:00+08:00\",\"workerVersion\":\"0.4.0\"}")]
    [InlineData("{\"v\":1,\"pending\":\"delete-all\",\"step\":0,\"of\":0,\"stage\":\"\",\"disk\":-1,\"failureCode\":null,\"updated\":\"2026-12-24T10:00:00+08:00\",\"workerVersion\":\"0.4.0\"}")]
    [InlineData("{\"v\":1,\"pending\":\"merge\",\"step\":5,\"of\":4,\"stage\":\"Move\",\"disk\":0,\"failureCode\":null,\"updated\":\"2026-12-24T10:00:00+08:00\",\"workerVersion\":\"0.4.0\"}")]
    [InlineData("{\"v\":1,\"pending\":\"merge\",\"step\":1,\"of\":4,\"stage\":\"Move\",\"disk\":-2,\"failureCode\":null,\"updated\":\"2026-12-24T10:00:00+08:00\",\"workerVersion\":\"0.4.0\"}")]
    [InlineData("{\"v\":1,\"pending\":null,\"step\":0,\"of\":0,\"stage\":\"\",\"disk\":-1,\"failureCode\":null,\"updated\":\"2026-12-24T10:00:00+08:00\",\"workerVersion\":\"0.4.0\",\"path\":\"x\"}")]
    [InlineData("{\"v\":1,\"pending\":null,\"step\":0,\"of\":0,\"stage\":\"\",\"disk\":-1,\"failureCode\":null,\"updated\":\"2026-12-24T10:00:00+08:00\"}")]
    [InlineData("{\"v\":1,\"pending\":null,\"step\":0,\"of\":0,\"stage\":\"0123456789012345678901234567890123\",\"disk\":-1,\"failureCode\":null,\"updated\":\"2026-12-24T10:00:00+08:00\",\"workerVersion\":\"0.4.0\"}")]
    public void MalformedStatusIsIgnored(string text) => Assert.Null(StatusBeacon.Parse(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void OversizedStatusIsIgnored() => Assert.Null(StatusBeacon.Parse(new byte[4097]));

    [Fact]
    public void UnwritableStatusFolderOnlyLogs()
    {
        var (fs, state, _) = Areas();
        var root = TestState.Root();
        fs.Put(root, StatusAcl.DirectorySddl, directory: true, reparse: true);
        fs.FailRename = true;
        var status = new SecureStateDirectory(fs, root, policy: StatePolicy.Status);
        var log = new List<string>();
        Assert.False(new StatusBeacon(status, "0.4.0").TryRefresh(state, log.Add));
        Assert.Contains(log, x => x.StartsWith("STATUS", StringComparison.Ordinal));
    }
}
