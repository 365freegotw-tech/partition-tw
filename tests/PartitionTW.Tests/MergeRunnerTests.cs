using PartitionTW.Core;

namespace PartitionTW.Tests;

public class MergeRunnerTests
{
    private const ulong M = PartitionRules.MiB;
    private static readonly Guid Type = Guid.Parse("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
    private static PartitionInfo Part(int number, ulong offset, ulong size, char letter) =>
        new(0, number, offset, size, letter, "NTFS", "Data", size / 2, Type.ToString(), 0, false, letter == 'C',
            false, false, false, false, false, false, false, false, 0, 12 * M);
    private sealed class Store : IPendingMergeStore
    {
        public PendingMerge? Value;
        public PendingMerge? Load() => Value;
        public void Save(PendingMerge pending) => Value = pending;
        public void Clear() => Value = null;
    }
    private sealed class Fake(string path, bool failLock = false, string? lockDetails = null) : IStorageProvider, IRecoveryProvider, IMergeDevice
    {
        public StorageSnapshot Snapshot = new(
            [new(0, 12 * M, PartitionStyle.Gpt, "File", false, false, false, false, false, Identity: "disk")],
            [Part(1, M, M, 'C'), Part(2, 2 * M, 2 * M, 'D')]);
        public DiskLayout Layout = new(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            [new(1, M, M, Guid.Parse("11111111-1111-1111-1111-111111111111"), Type, 0, "C"),
             new(2, 2 * M, 2 * M, Guid.Parse("22222222-2222-2222-2222-222222222222"), Type, 0x100, "Data")]);
        public bool FailCommit;
        public int Locks;
        public bool IsOnAcPower() => true;
        public DiskLayout ReadLayout(int disk) => Layout;
        public IDisposable LockAndDismount(char letter)
        {
            Locks++;
            if (failLock) throw new IOException("volume in use");
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        public Stream OpenDisk(int disk) => new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        public void SetPartition(int disk, LayoutPartition expected, ulong offset, ulong attributes)
        {
            var old = Layout.Partitions.Single(x => x.Id == expected.Id);
            Assert.Equal(expected, old);
            if (FailCommit && offset != old.Offset) { FailCommit = false; throw new IOException("interrupted before table write"); }
            Layout = Layout with { Partitions = Layout.Partitions.Select(x => x.Id == old.Id ? x with { Offset = offset, Attributes = attributes } : x).ToArray() };
            Snapshot = Snapshot with { Partitions = Snapshot.Partitions.Select(x => x.Number == old.Number ? x with
                { Offset = offset, Letter = (attributes & MergeRunner.Hidden) != 0 ? null : x.Letter } : x).ToArray() };
        }
        public string LockFailureDetails(char letter) => lockDetails ?? "powershell.exe、notepad.exe";
        public StorageSnapshot Read() => Snapshot;
        public StorageSnapshot ReadDisk(int disk, int partition = -1, ulong offset = 0) => Snapshot;
        public bool IsLetterAvailable(char letter) => true;
        public void Resize(int disk, int partition, ulong size) => Snapshot = Snapshot with
        { Partitions = Snapshot.Partitions.Select(x => x.Number == partition ? x with { Size = size } : x).ToArray() };
        public int Create(int disk, ulong offset, ulong size) => throw new NotSupportedException();
        public void Format(int disk, int partition, FileSystemKind kind) => throw new NotSupportedException();
        public void SetLabel(int disk, int partition, string label) => throw new NotSupportedException();
        public void SetLetter(int disk, int partition, char letter) => Snapshot = Snapshot with
        { Partitions = Snapshot.Partitions.Select(x => x.Number == partition ? x with { Letter = letter } : x).ToArray() };
        public void Delete(int disk, int partition) => throw new NotSupportedException();
        public ScanResult Scan(int disk, int partition) => new(disk, partition, Snapshot.Partitions.Single(x => x.Number == partition).Letter, false, "OK");
        public string Repair(char letter, bool systemDrive) => throw new NotSupportedException();
        public string WinReInfo() => throw new NotSupportedException();
        public ulong WinReImageSize(string location) => throw new NotSupportedException();
        public bool StandardRecoveryOnly(int disk, int partition) => throw new NotSupportedException();
        public void DisableWinRe() => throw new NotSupportedException();
        public void StageWinReImage(int disk, int partition) => throw new NotSupportedException();
        public void EnableWinRe() => throw new NotSupportedException();
        public void DeleteRecovery(int disk, int partition, ulong offset, ulong size, string identity) => throw new NotSupportedException();
        public int CreateRecovery(int disk, ulong offset, ulong size) => throw new NotSupportedException();
        public void PrepareRecovery(int disk, int partition) => throw new NotSupportedException();
        public void RegisterRecovery(int disk, int partition) => throw new NotSupportedException();
    }

    private static (Fake Fake, Store Store, MergePlan Plan, string Dir) Setup(bool failLock = false, string? lockDetails = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ptw-merge-runner-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var disk = Path.Combine(dir, "disk.bin");
        var bytes = new byte[12 * (int)M];
        Random.Shared.NextBytes(bytes.AsSpan(2 * (int)M, 2 * (int)M));
        File.WriteAllBytes(disk, bytes);
        var fake = new Fake(disk, failLock, lockDetails);
        var plan = MergePlanner.Plan(fake.Snapshot, 0, 1, [4 * M], 'C').Plan!;
        return (fake, new Store(), plan, dir);
    }
    private static MergeRunner Runner(Fake fake, Store store, string dir) => new(fake, fake, fake, store, Path.Combine(dir, "journal"), 'C');

    [Fact] public void LockFailureCancelsBeforeRawWrite()
    {
        var (fake, store, plan, dir) = Setup(true);
        try
        {
            var result = Runner(fake, store, dir).Start(fake.Snapshot, plan, new(true));
            Assert.False(result.Succeeded);
            Assert.Equal("D 槽正在被其他程式使用，請關閉後再試。\n使用中的程式：powershell.exe、notepad.exe", result.Message);
            Assert.Equal(2 * M, fake.Layout.Partitions[1].Offset);
            Assert.Equal(0x100UL, fake.Layout.Partitions[1].Attributes);
            Assert.Null(store.Value);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact] public void LockFailureUsesActualDriveAndOmitsUnknownProgram()
    {
        var (fake, store, _, dir) = Setup(true, "");
        try
        {
            fake.Snapshot = fake.Snapshot with { Partitions = fake.Snapshot.Partitions.Select(x => x.Number == 2 ? x with { Letter = 'E' } : x).ToArray() };
            var plan = MergePlanner.Plan(fake.Snapshot, 0, 1, [4 * M], 'C').Plan!;
            var result = Runner(fake, store, dir).Start(fake.Snapshot, plan, new(true));
            Assert.Equal("E 槽正在被其他程式使用，請關閉後再試。", result.Message);
            Assert.Null(store.Value);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact] public void InterruptedMoveResumesAndPreservesLayoutFields()
    {
        var (fake, store, plan, dir) = Setup();
        try
        {
            var original = File.ReadAllBytes(Path.Combine(dir, "disk.bin")).AsSpan(2 * (int)M, 2 * (int)M).ToArray();
            var before = fake.Layout.Partitions[1];
            fake.FailCommit = true;
            Assert.False(Runner(fake, store, dir).Start(fake.Snapshot, plan, new(true)).Succeeded);
            Assert.Equal(before.Offset, fake.Layout.Partitions[1].Offset);
            Assert.Equal(before.Attributes, fake.Layout.Partitions[1].Attributes);
            Assert.Equal(1, fake.Locks);
            Assert.True(Runner(fake, store, dir).Continue(store.Value!).Succeeded);
            Assert.Equal(2, fake.Locks);
            var moved = fake.Layout.Partitions[1];
            Assert.Equal(plan.Steps[0].DestinationOffset, moved.Offset);
            Assert.Equal((before.Id, before.Type, before.Attributes, before.Name, before.Size),
                (moved.Id, moved.Type, moved.Attributes, moved.Name, moved.Size));
            Assert.Equal('D', fake.Snapshot.Partitions.Single(x => x.Number == 2).Letter);
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(dir, "disk.bin")).AsSpan((int)moved.Offset, 2 * (int)M).ToArray());
            Assert.Null(store.Value);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact] public void CorruptCopiedBlockStopsBeforeLayoutChange()
    {
        var (fake, store, plan, dir) = Setup();
        try
        {
            fake.FailCommit = true;
            Assert.False(Runner(fake, store, dir).Start(fake.Snapshot, plan, new(true)).Succeeded);
            using (var file = new FileStream(Path.Combine(dir, "disk.bin"), FileMode.Open, FileAccess.Write))
            { file.Position = (long)plan.Steps[0].DestinationOffset; file.WriteByte(0xFF); }
            var resumed = Runner(fake, store, dir).Continue(store.Value!);
            Assert.False(resumed.Succeeded);
            Assert.Contains("雜湊不符", resumed.Message);
            Assert.Contains("仍在原位置", resumed.Message);
            Assert.Equal(2 * M, fake.Layout.Partitions[1].Offset);
        }
        finally { Directory.Delete(dir, true); }
    }
}
