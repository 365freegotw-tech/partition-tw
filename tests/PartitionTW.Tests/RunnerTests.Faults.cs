using PartitionTW.Core;

namespace PartitionTW.Tests;

// Power loss at every create fault point, on several disk topologies, followed by "check and continue".
public partial class RunnerTests
{
    public static readonly string[] CreatePoints =
    [
        "create.after-shrinkstarted-save", "create.after-shrink", "create.after-shrunk-save", "create.after-creating-save",
        "create.after-new-partition", "create.after-created-save", "create.after-format", "create.after-label", "create.after-letter"
    ];

    // 0: single Windows partition. 1: Windows plus a data partition after it. 2: shrink the data partition.
    private static (StorageSnapshot State, OperationRequest Request) Topology(int topology) => topology switch
    {
        0 => (Initial(), Create()),
        1 => (Initial(Part(), Part(2, 200 * G, 50 * G, 'E') with { IsBoot = false, FreeBytes = 40 * G, SupportedMin = 10 * G, SupportedMax = 50 * G }), Create(bytes: 20 * G)),
        _ => (Initial(Part(), Part(2, 200 * G, 50 * G, 'E') with { IsBoot = false, FreeBytes = 40 * G, SupportedMin = 10 * G, SupportedMax = 50 * G }), Create(source: 2, bytes: 5 * G, letter: 'F', label: "Media"))
    };

    public static IEnumerable<object[]> CreateCrashCases() =>
        from point in CreatePoints from topology in new[] { 0, 1, 2 } select new object[] { point, topology };

    private static (Fake Fake, PendingStore Store, StorageSnapshot Initial, OperationRequest Request, CrashAt Crash) CrashCreate(string point, int topology)
    {
        var (state, request) = Topology(topology);
        var fake = new Fake(state);
        var store = new PendingStore();
        var crash = new CrashAt(point);
        var runner = new OperationRunner(fake, 'C', fake, store) { Faults = crash };
        var preview = new OperationRunner(new Fake(state), 'C').Execute(state, request, new(true));
        Assert.True(preview.Succeeded, preview.Message);
        var error = Assert.Throws<SimulatedPowerLossException>(() => runner.Execute(state, request, new(true)));
        Assert.Equal(point, error.Point);
        Assert.NotNull(store.Value);
        return (fake, store, state, request, crash);
    }

    [Theory, MemberData(nameof(CreateCrashCases))]
    public void CreateCrashAtEveryPointResumesToOneCompleteVolume(string point, int topology)
    {
        var (fake, store, initial, request, _) = CrashCreate(point, topology);
        var log = new List<string>();
        var result = new OperationRunner(fake, 'C', fake, store) { Log = log.Add }.Recover(store.Value!, false);
        Assert.Null(store.Value);
        var source = fake.State.Partitions.Single(x => x.Number == request.SourcePartition);
        var original = initial.Partitions.Single(x => x.Number == request.SourcePartition);
        if (point == "create.after-shrinkstarted-save")
        {
            // Power was lost before the shrink: nothing changed, the record is simply cleared.
            Assert.False(result.Succeeded);
            Assert.Equal(initial.Partitions, fake.State.Partitions);
            return;
        }
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(original.Offset, source.Offset);
        Assert.Equal(original.Size - request.Bytes, source.Size);
        var added = Assert.Single(fake.State.Partitions, x => initial.Partitions.All(p => p.Number != x.Number));
        Assert.Equal(source.Offset + source.Size, added.Offset);
        Assert.Equal(request.Bytes, added.Size);
        Assert.Equal("NTFS", added.FileSystem);
        Assert.Equal(request.Label, added.Label);
        Assert.Equal(request.Letter, added.Letter);
        Assert.Equal(1, fake.Steps.Count(x => x == "Create"));
        Assert.Equal(1, fake.Steps.Count(x => x == "Format"));
        Assert.Equal(point == "create.after-new-partition", log.Any(x => x.StartsWith("CREATE adopt", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("create.after-shrink", 0)][InlineData("create.after-shrink", 1)][InlineData("create.after-shrink", 2)]
    [InlineData("create.after-shrunk-save", 0)][InlineData("create.after-shrunk-save", 1)][InlineData("create.after-shrunk-save", 2)]
    [InlineData("create.after-creating-save", 0)][InlineData("create.after-creating-save", 1)][InlineData("create.after-creating-save", 2)]
    public void CreateCrashBeforeNewPartitionCanRestoreOriginal(string point, int topology)
    {
        var (fake, store, initial, request, _) = CrashCreate(point, topology);
        var result = new OperationRunner(fake, 'C', fake, store).Recover(store.Value!, true);
        Assert.True(result.Succeeded, result.Message);
        Assert.Null(store.Value);
        Assert.Equal(initial.Partitions.Single(x => x.Number == request.SourcePartition).Size,
            fake.State.Partitions.Single(x => x.Number == request.SourcePartition).Size);
        Assert.Equal(initial.Partitions.Count, fake.State.Partitions.Count);
    }

    [Theory]
    [InlineData("create.after-new-partition")][InlineData("create.after-created-save")][InlineData("create.after-format")]
    public void CreateCrashAfterNewPartitionRefusesRestoreOriginal(string point)
    {
        var (fake, store, _, _, _) = CrashCreate(point, 0);
        var result = new OperationRunner(fake, 'C', fake, store).Recover(store.Value!, true);
        Assert.False(result.Succeeded);
        Assert.True(result.Incomplete);
        Assert.NotNull(store.Value);
    }

    [Fact]
    public void G1AdoptionRequiresUnchangedNeighbours()
    {
        var (fake, store, _, _, _) = CrashCreate("create.after-new-partition", 0);
        Assert.Equal("Creating", store.Value!.Stage);
        Assert.Null(store.Value.CreatedPartition);
        Assert.NotNull(store.Value.ExistingOffsets);
        // Another partition appeared somewhere else on the disk: identity cannot be proven, stop.
        fake.State = fake.State with { Partitions = [.. fake.State.Partitions, Part(9, 400 * G, G, null) with { IsBoot = false, FileSystem = "" }] };
        var result = new OperationRunner(fake, 'C', fake, store).Recover(store.Value!, false);
        Assert.False(result.Succeeded);
        Assert.Contains("新分割區身分無法確認", result.Message);
        Assert.NotNull(store.Value);
    }

    [Fact]
    public void G1AdoptionRefusesFormattedPartition()
    {
        var (fake, store, _, _, _) = CrashCreate("create.after-new-partition", 0);
        fake.State = fake.State with { Partitions = fake.State.Partitions.Select(x => x.Number == 2 ? x with { FileSystem = "FAT32" } : x).ToArray() };
        var result = new OperationRunner(fake, 'C', fake, store).Recover(store.Value!, false);
        Assert.False(result.Succeeded);
        Assert.Equal("Creating", store.Value!.Stage);
    }

    [Fact]
    public void G1AdoptionNeedsExistingOffsetsFromNewerRecords()
    {
        var (fake, store, _, _, _) = CrashCreate("create.after-new-partition", 0);
        // A 0.3.2 record had no offset list: the partition is never adopted blindly.
        var result = new OperationRunner(fake, 'C', fake, store).Recover(store.Value! with { ExistingOffsets = null }, false);
        Assert.False(result.Succeeded);
        Assert.Contains("新分割區身分無法確認", result.Message);
    }

    [Fact]
    public void CreateFaultPointsFollowTheStageOrder()
    {
        var state = Initial(); var fake = new Fake(state); var store = new PendingStore(); var points = new RecordPoints();
        var stages = new List<string>();
        var result = new OperationRunner(fake, 'C', fake, new RecordingStore(store, stages)) { Faults = points }.Execute(state, Create(), new(true));
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(CreatePoints, points.Hits);
        Assert.Equal(["ShrinkStarted", "Shrunk", "Creating", "Created", "Formatting"], stages);
    }

    private sealed class RecordingStore(PendingStore inner, List<string> stages) : IPendingCreateStore
    {
        public PendingCreate? Load() => inner.Load();
        public void Save(PendingCreate pending) { stages.Add(pending.Stage); inner.Save(pending); }
        public void Clear() => inner.Clear();
    }

    [Theory]
    [InlineData("ShrinkStarted", false, true)]
    [InlineData("Shrunk", false, true)]
    [InlineData("Creating", false, false)]
    [InlineData("Created", false, false)]
    [InlineData("Shrunk", true, false)]
    public void CreateAbandonOnlyBeforeAnyNewPartition(string stage, bool overlapping, bool allowed)
    {
        var request = Create();
        var pending = new PendingCreate(request, 100 * G, G, 'C', stage, DiskIdentity: "test-disk-0");
        var parts = new List<PartitionInfo> { Part(size: 90 * G) };
        if (overlapping) parts.Add(Part(2, 91 * G, 10 * G, null) with { IsBoot = false });
        var decision = OperationRunner.CheckAbandon(pending, Initial([.. parts]));
        Assert.Equal(allowed, decision.Allowed);
        if (allowed) Assert.Equal(AbandonCase.CreateNotStarted, decision.Case);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void CreateAbandonWhenDiskMissingNeedsEveryDiskIdentified(bool probeError, bool blankIdentity, bool allowed)
    {
        var pending = new PendingCreate(Create(), 100 * G, G, 'C', "Created", 2, "removed-disk");
        var disk = new DiskInfo(0, 500 * G, PartitionStyle.Gpt, "SATA", false, false, false, false, false,
            ProbeError: probeError ? "timeout" : null, Identity: blankIdentity ? "" : "test-disk-0");
        var decision = OperationRunner.CheckAbandon(pending, new([disk], [Part()]));
        Assert.Equal(allowed, decision.Allowed);
        if (allowed) Assert.Equal(AbandonCase.DiskMissing, decision.Case);
    }

    [Fact]
    public void CreateAbandonClearsOnlyTheRecord()
    {
        var state = Initial(Part(size: 90 * G)); var fake = new Fake(state); var store = new PendingStore();
        store.Value = new PendingCreate(Create(), 100 * G, G, 'C', "Shrunk", DiskIdentity: "test-disk-0");
        var result = new OperationRunner(fake, 'C', fake, store).Abandon(store.Value, state);
        Assert.True(result.Succeeded, result.Message);
        Assert.Null(store.Value);
        Assert.Empty(fake.Steps);
    }
}
