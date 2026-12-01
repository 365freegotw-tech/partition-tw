using PartitionTW.Core;

namespace PartitionTW.Tests;

public class MergeTests
{
    private const ulong M = PartitionRules.MiB;
    private const ulong G = PartitionRules.GiB;
    private const string DataType = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7";
    private const string RecoveryType = "de94bba4-06d1-4d40-a16a-bfd50179d6ac";
    private static PartitionInfo Part(int number, ulong offset, ulong size, char? letter, string type = DataType) =>
        new(0, number, offset, size, letter, "NTFS", "", size / 2, type, 0, false, letter == 'C', false,
            false, false, false, false, false, false, false, 0, size);
    private static StorageSnapshot Snapshot(params PartitionInfo[] parts) =>
        new([new(0, 100 * G, PartitionStyle.Gpt, "SATA", false, false, false, false, false, Identity: "disk-1")], parts);

    private sealed class InterruptedWriteStream(FileStream file) : Stream
    {
        private bool interrupted;
        public override bool CanRead => file.CanRead;
        public override bool CanSeek => file.CanSeek;
        public override bool CanWrite => file.CanWrite;
        public override long Length => file.Length;
        public override long Position { get => file.Position; set => file.Position = value; }
        public override void Flush() => file.Flush(true);
        public override int Read(byte[] buffer, int offset, int count) => file.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => file.Read(buffer);
        public override long Seek(long offset, SeekOrigin origin) => file.Seek(offset, origin);
        public override void SetLength(long value) => file.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (!interrupted)
            {
                interrupted = true;
                file.Write(buffer[..(buffer.Length / 2)]);
                file.Flush(true);
                throw new IOException("simulated power cut");
            }
            file.Write(buffer);
        }
    }

    [Fact] public void MovesDataRightAndKeepsTargetOffset()
    {
        var result = MergePlanner.Plan(Snapshot(Part(1, G, 20 * G, 'C'), Part(2, 21 * G, 30 * G, 'D')), 0, 1, [51 * G], 'C');
        Assert.True(result.Allowed, result.Reason);
        var plan = result.Plan!;
        Assert.Equal(G, plan.TargetOffset);
        Assert.Equal(49 * G - M, plan.AddedBytes);
        Assert.Equal([MergeStepKind.Move, MergeStepKind.Expand], plan.Steps.Select(x => x.Kind));
        Assert.Equal(70 * G - M, plan.Steps[0].DestinationOffset);
    }

    [Fact] public void MultipleGapsMoveRightmostFirst()
    {
        var s = Snapshot(Part(1, G, 20 * G, 'C'), Part(2, 26 * G, 20 * G, 'D'), Part(3, 56 * G, 20 * G, 'E'));
        var plan = MergePlanner.Plan(s, 0, 1, [21 * G, 46 * G, 76 * G], 'C').Plan!;
        Assert.Equal([3, 2, 1], plan.Steps.Select(x => x.Partition));
        Assert.Equal(80 * G - M, plan.Steps[0].DestinationOffset);
        Assert.Equal(60 * G - M, plan.Steps[1].DestinationOffset);
        Assert.Equal(39 * G - M, plan.AddedBytes);
    }

    [Fact] public void RecoveryIsDeletedAndRebuiltAroundMovedData()
    {
        var s = Snapshot(Part(1, G, 20 * G, 'C'), Part(2, 21 * G, G, null, RecoveryType), Part(3, 22 * G, 30 * G, 'D'));
        var plan = MergePlanner.Plan(s, 0, 1, [52 * G], 'C').Plan!;
        Assert.Equal([MergeStepKind.DeleteRecovery, MergeStepKind.Move, MergeStepKind.RebuildRecovery, MergeStepKind.Expand], plan.Steps.Select(x => x.Kind));
        Assert.Equal(69 * G - M, plan.Steps[2].DestinationOffset);
    }

    [Fact] public void SmallRecoveryReservesOneGiBBeforeExpandingTarget()
    {
        var recovery = Part(2, 21 * G, 950 * M, null, RecoveryType);
        var d = Part(3, recovery.Offset + recovery.Size, 30 * G, 'D');
        var plan = MergePlanner.Plan(Snapshot(Part(1, G, 20 * G, 'C'), recovery, d), 0, 1,
            [d.Offset + d.Size], 'C').Plan!;
        Assert.Equal(G, plan.Steps.Single(x => x.Kind == MergeStepKind.RebuildRecovery).Size);
        Assert.Equal(100 * G - (d.Offset + d.Size) - M - (G - 950 * M), plan.AddedBytes);
    }

    [Fact] public void ProtectedIntermediateAndSkippedGapAreRejected()
    {
        var blocked = Snapshot(Part(1, G, 20 * G, 'C'), Part(2, 21 * G, 20 * G, 'D') with { IsPageFile = true });
        Assert.Contains("不能搬移", MergePlanner.Plan(blocked, 0, 1, [41 * G], 'C').Reason);
        var gaps = Snapshot(Part(1, G, 20 * G, 'C'), Part(2, 26 * G, 20 * G, 'D'));
        Assert.Contains("一併勾選", MergePlanner.Plan(gaps, 0, 1, [46 * G], 'C').Reason);
        Assert.False(MergePlanner.Plan(gaps, 0, 1, [], 'C').Allowed);
    }

    [Theory]
    [InlineData("Efi")][InlineData("Msr")][InlineData("Oem")][InlineData("OtherWindows")]
    [InlineData("Encrypted")][InlineData("PageFile")][InlineData("CurrentWindows")]
    public void UnsafeIntermediatePartitionsAreBlocked(string kind)
    {
        var middle = Part(2, 21 * G, 20 * G, 'D');
        middle = kind switch
        {
            "Efi" => middle with { GptType = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b" },
            "Msr" => middle with { GptType = "e3c9e316-0b5c-4db8-817d-f92df00215ae" },
            "Oem" => middle with { IsOem = true },
            "OtherWindows" => middle with { OtherWindows = true },
            "Encrypted" => middle with { IsEncrypted = true },
            "PageFile" => middle with { IsPageFile = true },
            _ => middle with { Letter = 'C', IsBoot = true }
        };
        Assert.False(MergePlanner.Plan(Snapshot(Part(1, G, 20 * G, 'X'), middle), 0, 1, [41 * G], 'C').Allowed);
    }

    [Fact] public void OverlapAndInterruptedResumePreserveBytes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ptw-move-test-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "disk.bin");
            var original = new byte[8 * (int)M];
            Random.Shared.NextBytes(original);
            File.WriteAllBytes(path, original);
            var engine = new MoveEngine(Path.Combine(dir, "journal"));
            using (var disk = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.Throws<OperationCanceledException>(() => engine.CopyRight(disk, "disk-1", M, 2 * M, 5 * M, (int)M,
                    (done, _) => { if (done >= M) throw new OperationCanceledException(); }));
            using (var disk = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                engine.CopyRight(disk, "disk-1", M, 2 * M, 5 * M, (int)M);
            Assert.Equal(original.AsSpan((int)M, 5 * (int)M).ToArray(), File.ReadAllBytes(path).AsSpan(2 * (int)M, 5 * (int)M).ToArray());
            engine.Clear();
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact] public void CorruptCompletedChunkStopsResume()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ptw-move-test-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "disk.bin");
            File.WriteAllBytes(path, new byte[5 * (int)M]);
            var engine = new MoveEngine(Path.Combine(dir, "journal"));
            using (var disk = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.Throws<OperationCanceledException>(() => engine.CopyRight(disk, "disk-1", M, 2 * M, 2 * M, (int)M,
                    (_, _) => throw new OperationCanceledException()));
            using (var disk = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                disk.Position = 3 * (long)M;
                disk.WriteByte(1);
                disk.Flush(true);
                Assert.Throws<InvalidDataException>(() => engine.CopyRight(disk, "disk-1", M, 2 * M, 2 * M, (int)M));
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact] public void PartialChunkWriteResumesFromDurableStage()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ptw-move-test-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "disk.bin");
            var original = new byte[5 * (int)M];
            Random.Shared.NextBytes(original);
            File.WriteAllBytes(path, original);
            var engine = new MoveEngine(Path.Combine(dir, "journal"));
            using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var interrupted = new InterruptedWriteStream(file))
                Assert.Throws<IOException>(() => engine.CopyRight(interrupted, "disk-1", M, 2 * M, 2 * M, (int)M));
            using (var disk = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                engine.CopyRight(disk, "disk-1", M, 2 * M, 2 * M, (int)M);
            Assert.Equal(original.AsSpan((int)M, 2 * (int)M).ToArray(), File.ReadAllBytes(path).AsSpan(2 * (int)M, 2 * (int)M).ToArray());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact] public void PlannedMovesCreateContiguousSpaceAndKeepBothDataVolumes()
    {
        var small = new StorageSnapshot(
            [new(0, 12 * M, PartitionStyle.Gpt, "File", false, false, false, false, false, Identity: "image-1")],
            [Part(1, M, M, 'C'), Part(2, 2 * M, 2 * M, 'D'), Part(3, 5 * M, 2 * M, 'E')]);
        var plan = MergePlanner.Plan(small, 0, 1, [4 * M, 7 * M], 'C').Plan!;
        Assert.Equal(5 * M, plan.AddedBytes);
        var dir = Path.Combine(Path.GetTempPath(), "ptw-move-test-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        try
        {
            var image = Path.Combine(dir, "disk.bin");
            var bytes = new byte[12 * (int)M];
            bytes.AsSpan(2 * (int)M, 2 * (int)M).Fill(0xD);
            bytes.AsSpan(5 * (int)M, 2 * (int)M).Fill(0xE);
            File.WriteAllBytes(image, bytes);
            var engine = new MoveEngine(Path.Combine(dir, "journal"));
            using (var disk = new FileStream(image, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                foreach (var step in plan.Steps.Where(x => x.Kind == MergeStepKind.Move))
                {
                    engine.CopyRight(disk, "image-1", step.SourceOffset, step.DestinationOffset, step.Size, (int)M);
                    engine.Clear();
                }
            var result = File.ReadAllBytes(image);
            Assert.All(result.AsSpan(7 * (int)M, 2 * (int)M).ToArray(), b => Assert.Equal(0xD, b));
            Assert.All(result.AsSpan(9 * (int)M, 2 * (int)M).ToArray(), b => Assert.Equal(0xE, b));
        }
        finally { Directory.Delete(dir, true); }
    }
}
