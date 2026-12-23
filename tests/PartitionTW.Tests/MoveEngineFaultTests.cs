using PartitionTW.Core;

namespace PartitionTW.Tests;

// The raw move engine on its own: power loss at every write point, in every chunk, for overlapping and
// separate source/destination ranges. Resume must always reproduce the source bytes exactly.
public class MoveEngineFaultTests
{
    private const ulong M = PartitionRules.MiB;
    private static readonly string[] Points =
    [
        "move.after-stage-write", "move.after-journal-staged", "move.disk-write.partial", "move.after-disk-write",
        "move.after-verify", "move.after-journal-completed"
    ];

    // (source MiB, destination MiB, size MiB): overlapping by half, overlapping by one chunk, and separate.
    public static IEnumerable<object[]> Cases() =>
        from layout in new[] { (2, 4, 4), (2, 3, 3), (1, 6, 3) }
        from point in Points
        from occurrence in new[] { 1, 2 }
        select new object[] { layout.Item1, layout.Item2, layout.Item3, point, occurrence };

    private static (MemoryStream Disk, byte[] Expected) Disk(int source, int size)
    {
        var bytes = new byte[12 * (int)M];
        new Random(source * 31 + size).NextBytes(bytes.AsSpan(source * (int)M, size * (int)M));
        return (new MemoryStream(bytes, true), bytes.AsSpan(source * (int)M, size * (int)M).ToArray());
    }

    [Theory, MemberData(nameof(Cases))]
    public void CrashThenResumeReproducesSourceBytes(int source, int destination, int size, string point, int occurrence)
    {
        var (disk, expected) = Disk(source, size);
        var fs = new MemoryStateFileSystem();
        var area = new SecureStateDirectory(fs, TestState.Root()).Child("move-0");
        var engine = new MoveEngine(area) { Faults = new CrashAt(point, occurrence) };
        Assert.Throws<SimulatedPowerLossException>(() => engine.CopyRight(disk, "disk", (ulong)source * M, (ulong)destination * M, (ulong)size * M, (int)M));
        var resumed = new MoveEngine(area).CopyRight(disk, "disk", (ulong)source * M, (ulong)destination * M, (ulong)size * M, (int)M);
        Assert.Equal(size, resumed.Completed.Count);
        Assert.Equal(expected, disk.ToArray().AsSpan(destination * (int)M, size * (int)M).ToArray());
        new MoveEngine(area).Clear();
        Assert.Null(area.Read(MoveEngine.StageName));
        Assert.Null(area.Read(MoveEngine.JournalName));
    }

    [Fact]
    public void StageFileIsRewrittenInPlaceAndZeroedOnClear()
    {
        var (disk, _) = Disk(2, 4);
        var fs = new MemoryStateFileSystem();
        var root = new SecureStateDirectory(fs, TestState.Root());
        var area = root.Child("move-0");
        new MoveEngine(area).CopyRight(disk, "disk", 2 * M, 6 * M, 4 * M, (int)M);
        Assert.Equal(4, fs.Overwrites);
        Assert.DoesNotContain(fs.Operations, x => x.StartsWith("delete ", StringComparison.Ordinal) && x.EndsWith(MoveEngine.StageName, StringComparison.Ordinal));
        new MoveEngine(area).Clear();
        var zeroed = Assert.Single(fs.Zeroed);
        Assert.EndsWith(MoveEngine.StageName, zeroed.Path);
        Assert.All(zeroed.Data, b => Assert.Equal(0, b));
        Assert.True(root.DeleteEmptyDirectory("move-0"));
        Assert.DoesNotContain(fs.Nodes.Keys, x => x.Contains("move-0", StringComparison.Ordinal));
    }

    [Fact]
    public void DeleteEmptyDirectoryKeepsNonEmptyDirectory()
    {
        var fs = new MemoryStateFileSystem();
        var root = new SecureStateDirectory(fs, TestState.Root());
        root.Child("move-1").Write("keep.bin", [1]);
        Assert.False(root.DeleteEmptyDirectory("move-1"));
        Assert.False(root.DeleteEmptyDirectory("move-9"));
        Assert.NotNull(root.Child("move-1").Read("keep.bin"));
    }

    [Theory, InlineData(2), InlineData(3), InlineData(5)]
    public void PauseAtChunkBoundaryKeepsCompletedChunksAndResumes(int chunks)
    {
        var (disk, expected) = Disk(1, chunks);
        var area = TestState.Area().Child("move-0");
        var engine = new MoveEngine(area);
        var boundaries = new List<int>();
        var paused = Assert.Throws<MovePausedException>(() => engine.CopyRight(disk, "disk", M, 7 * M, (ulong)chunks * M, (int)M,
            afterChunk: done => { boundaries.Add(done); throw new MovePausedException(MergeFailure.PausedOnBattery, "battery"); }));
        Assert.Equal(MergeFailure.PausedOnBattery, paused.Code);
        Assert.Equal([1], boundaries);
        Assert.False(engine.HasNoRawWrites());
        var journal = engine.Load()!;
        Assert.Single(journal.Completed);
        Assert.Null(journal.Staged);
        boundaries.Clear();
        engine.CopyRight(disk, "disk", M, 7 * M, (ulong)chunks * M, (int)M, afterChunk: boundaries.Add);
        Assert.Equal(Enumerable.Range(2, chunks - 2), boundaries); // never called after the last chunk
        Assert.Equal(expected, disk.ToArray().AsSpan(7 * (int)M, chunks * (int)M).ToArray());
    }

    [Fact]
    public void HasNoRawWritesIsTrueOnlyBeforeJournalStaging()
    {
        var (disk, _) = Disk(2, 2);
        var area = TestState.Area().Child("move-0");
        Assert.True(new MoveEngine(area).HasNoRawWrites());
        Assert.Throws<SimulatedPowerLossException>(() => new MoveEngine(area) { Faults = new CrashAt("move.after-stage-write") }
            .CopyRight(disk, "disk", 2 * M, 6 * M, 2 * M, (int)M));
        Assert.True(new MoveEngine(area).HasNoRawWrites());
        Assert.Throws<SimulatedPowerLossException>(() => new MoveEngine(area) { Faults = new CrashAt("move.after-journal-staged") }
            .CopyRight(disk, "disk", 2 * M, 6 * M, 2 * M, (int)M));
        Assert.False(new MoveEngine(area).HasNoRawWrites());
    }

    [Fact]
    public void CorruptStagedChunkStopsResume()
    {
        var (disk, _) = Disk(2, 2);
        var area = TestState.Area().Child("move-0");
        Assert.Throws<SimulatedPowerLossException>(() => new MoveEngine(area) { Faults = new CrashAt("move.disk-write.partial") }
            .CopyRight(disk, "disk", 2 * M, 6 * M, 2 * M, (int)M));
        var staged = area.Read(MoveEngine.StageName)!;
        staged[10] ^= 0xFF;
        area.OverwriteInPlace(MoveEngine.StageName, staged);
        var error = Assert.Throws<InvalidDataException>(() => new MoveEngine(area).CopyRight(disk, "disk", 2 * M, 6 * M, 2 * M, (int)M));
        Assert.Contains("暫存區塊雜湊不符", error.Message);
    }

    [Fact]
    public void JournalForAnotherRangeIsRefused()
    {
        var (disk, _) = Disk(2, 2);
        var area = TestState.Area().Child("move-0");
        Assert.Throws<SimulatedPowerLossException>(() => new MoveEngine(area) { Faults = new CrashAt("move.after-journal-completed") }
            .CopyRight(disk, "disk", 2 * M, 6 * M, 2 * M, (int)M));
        Assert.Throws<InvalidOperationException>(() => new MoveEngine(area).CopyRight(disk, "disk", 2 * M, 7 * M, 2 * M, (int)M));
        Assert.Throws<InvalidOperationException>(() => new MoveEngine(area).CopyRight(disk, "other", 2 * M, 6 * M, 2 * M, (int)M));
    }

    [Fact]
    public void TamperedJournalIsRefused()
    {
        var (disk, _) = Disk(2, 2);
        var area = TestState.Area().Child("move-0");
        Assert.Throws<SimulatedPowerLossException>(() => new MoveEngine(area) { Faults = new CrashAt("move.after-journal-completed") }
            .CopyRight(disk, "disk", 2 * M, 6 * M, 2 * M, (int)M));
        var data = area.Read(MoveEngine.JournalName)!;
        var text = System.Text.Encoding.UTF8.GetString(data).Replace("\"Size\":2097152", "\"Size\":3145728", StringComparison.Ordinal);
        area.Write(MoveEngine.JournalName, System.Text.Encoding.UTF8.GetBytes(text));
        Assert.Throws<StateIntegrityException>(() => new MoveEngine(area).Load());
    }

    [Fact]
    public void FaultPointsRunInWriteOrder()
    {
        var (disk, _) = Disk(2, 2);
        var points = new RecordPoints();
        new MoveEngine(TestState.Area().Child("move-0")) { Faults = points }.CopyRight(disk, "disk", 2 * M, 6 * M, 2 * M, (int)M);
        Assert.Equal([.. Points, .. Points], points.Hits);
    }
}
