using PartitionTW.Core;

namespace PartitionTW.Tests;

public partial class MergeRunnerTests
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
        // Fenced-volume resume: calls to LockAndDismountPartition, an injected lock failure, and the number of
        // lock handles currently held (letter or partition).
        public readonly List<(int Disk, int Number, ulong Offset, ulong Size)> PartitionLocks = [];
        public bool FailPartitionLock;
        public int Held;
        public readonly List<bool> HeldAtLayoutWrite = [];
        // Models Windows' raw write protection: a raw write that overlaps a partition in the layout is refused unless a
        // volume lock is held. A hidden (fenced) volume is still mounted by Windows after a restart.
        public bool ProtectMountedVolumes;
        public bool IsOnAcPower() => true;
        public DiskLayout ReadLayout(int disk) => Layout;
        public IDisposable LockAndDismount(char letter)
        {
            Locks++;
            if (failLock) throw new IOException("volume in use");
            return new HeldLock(this);
        }
        public IDisposable LockAndDismountPartition(int disk, int partitionNumber, ulong expectedOffset, ulong expectedSize)
        {
            PartitionLocks.Add((disk, partitionNumber, expectedOffset, expectedSize));
            if (FailPartitionLock) throw new IOException("FSCTL_LOCK_VOLUME refused (5)");
            var live = Layout.Partitions.SingleOrDefault(x => x.Number == partitionNumber);
            if (live is null || live.Offset != expectedOffset || live.Size != expectedSize)
                throw new IOException("geometry mismatch");
            return new HeldLock(this);
        }
        private sealed class HeldLock : IDisposable
        {
            private Fake? owner;
            public HeldLock(Fake owner) { this.owner = owner; owner.Held++; }
            public void Dispose() { if (owner is not null) owner.Held--; owner = null; }
        }
        public Stream OpenDisk(int disk)
        {
            var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return ProtectMountedVolumes ? new ProtectedDisk(file, this) : file;
        }
        private sealed class ProtectedDisk(FileStream inner, Fake owner) : Stream
        {
            public override bool CanRead => inner.CanRead;
            public override bool CanSeek => inner.CanSeek;
            public override bool CanWrite => inner.CanWrite;
            public override long Length => inner.Length;
            public override long Position { get => inner.Position; set => inner.Position = value; }
            public override void Flush() => inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count)
            {
                var start = (ulong)inner.Position;
                if (owner.Held == 0 && owner.Layout.Partitions.Any(x => x.Offset < start + (ulong)count && start < x.Offset + x.Size))
                    throw new IOException("原始磁碟寫入失敗：存取被拒。");
                inner.Write(buffer, offset, count);
            }
            protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        }
        public void SetPartition(int disk, LayoutPartition expected, ulong offset, ulong attributes)
        {
            var old = Layout.Partitions.Single(x => x.Id == expected.Id);
            HeldAtLayoutWrite.Add(Held > 0);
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
        public bool WinReEnabled = true;
        public bool FailStandardAfterDisable;
        public bool FailPrepare;
        public bool FailEnable;
        public int EnableCalls;
        public int WinRePartition = 2;
        public int RegisteredPartition = 1;
        public string WinReInfo() => $"Windows RE status: {(WinReEnabled ? "Enabled" : "Disabled")}\nWindows RE location: " +
            (WinReEnabled ? $@"\\?\GLOBALROOT\device\harddisk0\partition{WinRePartition}\Recovery\WindowsRE" : "");
        public ulong WinReImageSize(string location) => PartitionRules.GiB / 2;
        public string ImageHash = new('a', 64);
        public string? StagedHash;
        // Ordered WinRE calls: Disable, StagedHash (a read of the staged copy), Flush, DeleteRecovery, Register, CopyHash, Enable.
        public readonly List<string> Calls = [];
        public string? CopyHash;
        public string WinReImageSha256(string location)
        {
            Calls.Add(location.Length == 0 ? "StagedHash" : location.Contains($"partition{RegisteredPartition}\\", StringComparison.Ordinal) ? "CopyHash" : "SourceHash");
            return location.Length == 0 ? StagedHash ?? ImageHash
                : CopyHash is not null && location.Contains($"partition{RegisteredPartition}\\", StringComparison.Ordinal) ? CopyHash : ImageHash;
        }
        public bool StandardRecoveryOnly(int disk, int partition) => WinReEnabled || !FailStandardAfterDisable;
        public void DisableWinRe() { Calls.Add("Disable"); WinReEnabled = false; }
        public void StageWinReImage(int disk, int partition) { }
        public Exception? FlushFailure;
        public string FlushStagedWinRe()
        {
            Calls.Add("Flush");
            if (FlushFailure is not null) throw FlushFailure;
            return "volume=C: file=flushed";
        }
        public void EnableWinRe()
        {
            Calls.Add("Enable");
            EnableCalls++;
            if (FailEnable) throw new IOException("enable unavailable");
            WinReEnabled = true;
            WinRePartition = Layout.Partitions.Any(x => x.Number == 2) ? 2 : RegisteredPartition;
        }
        public void DeleteRecovery(int disk, int partition, ulong offset, ulong size, string identity)
        {
            Calls.Add("DeleteRecovery");
            Layout = Layout with { Partitions = Layout.Partitions.Where(x => x.Offset != offset).ToArray() };
            Snapshot = Snapshot with { Partitions = Snapshot.Partitions.Where(x => x.Offset != offset).ToArray() };
        }
        public int CreateRecovery(int disk, ulong offset, ulong size)
        {
            Layout = Layout with { Partitions = [.. Layout.Partitions, new(3, offset, size, Guid.NewGuid(), Type, 0, "Recovery")] };
            Snapshot = Snapshot with { Partitions = [.. Snapshot.Partitions, Part(3, offset, size, 'R') with { Letter = null }] };
            return 3;
        }
        public void PrepareRecovery(int disk, int partition)
        {
            if (FailPrepare) throw new IOException("prepare unavailable");
            var type = Guid.Parse("de94bba4-06d1-4d40-a16a-bfd50179d6ac");
            Layout = Layout with { Partitions = Layout.Partitions.Select(x => x.Number == partition ? x with { Type = type, Attributes = 0x8000000000000001 } : x).ToArray() };
            Snapshot = Snapshot with { Partitions = Snapshot.Partitions.Select(x => x.Number == partition ? x with { GptType = type.ToString(), Label = "Recovery" } : x).ToArray() };
        }
        public void RegisterRecovery(int disk, int partition) { Calls.Add("Register"); RegisteredPartition = partition; }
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
    private static MergeRunner Runner(Fake fake, Store store, string dir) => new(fake, fake, fake, store, TestState.For(dir), 'C');

    private static (Fake Fake, Store Store, MergePlan Plan, string Dir) SetupRecovery()
    {
        var (fake, store, _, dir) = Setup();
        var g = PartitionRules.GiB;
        var recoveryType = Guid.Parse("de94bba4-06d1-4d40-a16a-bfd50179d6ac");
        fake.Layout = fake.Layout with { Partitions = [fake.Layout.Partitions[0] with { Offset = g, Size = 100 * g },
            fake.Layout.Partitions[1] with { Offset = 101 * g, Size = g, Type = recoveryType }] };
        fake.Snapshot = fake.Snapshot with { Disks = [fake.Snapshot.Disks[0] with { Size = 112 * g }],
            Partitions = [Part(1, g, 100 * g, 'C'), Part(2, 101 * g, g, 'R') with { Letter = null, GptType = recoveryType.ToString(), IsHidden = true }] };
        var checkedPlan = MergePlanner.Plan(fake.Snapshot, 0, 1, [102 * g], 'C');
        Assert.True(checkedPlan.Allowed, checkedPlan.Reason);
        return (fake, store, checkedPlan.Plan!, dir);
    }
    [Theory, InlineData(false), InlineData(true)]
    public void RecoveryAbortRestoresAndReportsFinalStatus(bool enableFails)
    {
        var (fake, store, plan, dir) = SetupRecovery();
        try
        {
            fake.FailStandardAfterDisable = true; fake.FailEnable = enableFails;
            var log = new List<string>();
            var result = Runner(fake, store, dir).Start(fake.Snapshot, plan, new(true), log.Add);
            Assert.False(result.Succeeded);
            Assert.True(result.Incomplete);
            Assert.Equal(!enableFails, fake.WinReEnabled);
            Assert.Equal(1, fake.EnableCalls);
            Assert.Contains(enableFails ? "WinRE: Disabled" : "WinRE: Enabled", result.Message);
            Assert.Contains(log, x => x.Contains(enableFails ? "Windows RE status: Disabled" : "Windows RE status: Enabled"));
            Assert.Equal(100 * PartitionRules.GiB, fake.Snapshot.Partitions[0].Size);
            Assert.Equal(2, fake.Layout.Partitions.Count);
            fake.FailStandardAfterDisable = false; fake.FailEnable = false;
            Assert.True(Runner(fake, store, dir).Continue(store.Value!).Succeeded);
        }
        finally { Directory.Delete(dir, true); }
    }
    [Fact] public void RecoveryResumeAfterFallbackOnWindowsRegistersNewPartition()
    {
        var (fake, store, plan, dir) = SetupRecovery();
        try
        {
            fake.FailPrepare = true;
            var result = Runner(fake, store, dir).Start(fake.Snapshot, plan, new(true));
            Assert.False(result.Succeeded);
            Assert.True(fake.WinReEnabled);
            Assert.Equal(1, fake.WinRePartition);
            fake.FailPrepare = false;
            result = Runner(fake, store, dir).Continue(store.Value!);
            Assert.True(result.Succeeded, result.Message);
            Assert.Equal(3, fake.WinRePartition);
            Assert.True(fake.WinReEnabled);
            Assert.Null(store.Value);
        }
        finally { Directory.Delete(dir, true); }
    }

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
            // G2: the half-moved partition stays hidden with no drive letter until the final layout write.
            Assert.Equal(before.Attributes | MergeRunner.Fence, fake.Layout.Partitions[1].Attributes);
            Assert.Null(fake.Snapshot.Partitions.Single(x => x.Number == 2).Letter);
            Assert.Equal(1, fake.Locks);
            Assert.True(Runner(fake, store, dir).Continue(store.Value!).Succeeded);
            Assert.Equal(1, fake.Locks);
            // Windows may mount NTFS on the hidden volume at boot, so the resume locks it by partition number.
            Assert.Equal((0, 2, before.Offset, before.Size), Assert.Single(fake.PartitionLocks));
            Assert.Equal(0, fake.Held);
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
