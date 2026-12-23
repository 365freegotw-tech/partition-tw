using PartitionTW.Core;

namespace PartitionTW.Tests;
public partial class RunnerTests
{
    private const ulong G = PartitionRules.GiB;
    private static PartitionInfo Part(int number = 1, ulong offset = G, ulong size = 100 * G, char? letter = 'C') =>
        new(0, number, offset, size, letter, "NTFS", "Data", 70 * G, "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7", 0,
            false, number == 1, false, false, false, false, false, false, false, false, 30 * G, 450 * G);
    private static StorageSnapshot Initial(params PartitionInfo[] parts) =>
        new([new DiskInfo(0, 500 * G, PartitionStyle.Gpt, "SATA", false, false, false, false, false, Identity: "test-disk-0")], parts.Length == 0 ? [Part()] : parts);
    private sealed class Fake(StorageSnapshot snapshot) : IStorageProvider, IVolumeProbe
    {
        public StorageSnapshot State = snapshot;
        public bool Ac = true;
        public string? FailAt;
        public bool ReturnOldNumber;
        public bool CreatedWithoutDefaultLetter;
        public bool RenumberAfterDelete;
        public List<string> Steps = [];
        public int ReadCount;
        public VolumeProbe ProbeState = new(false, HibernationState.None, []);
        public bool ScanHasErrors;
        public bool ShiftOffset;
        public int ReadDiskFailures;
        public bool FailFullReadAfterResize;
        public ulong? PostDeleteSupportedMax;
        public List<int> ReadDiskNumbers = [];
        public (int Disk, ulong Offset, ulong Size)? CreatedGeometry;
        public StorageSnapshot Read() { ReadCount++; if (FailFullReadAfterResize && Steps.Contains("Resize")) throw new TimeoutException("unrelated disk timed out"); return State; }
        public StorageSnapshot ReadDisk(int disk, int partition = -1, ulong offset = 0)
        {
            ReadCount++; ReadDiskNumbers.Add(disk);
            if (ReadDiskFailures-- > 0) throw new TimeoutException("target read timed out");
            return State with { Disks = State.Disks.Where(x => x.Number == disk).ToArray(), Partitions = State.Partitions.Where(x => x.DiskNumber == disk).ToArray() };
        }
        public bool IsLetterAvailable(char letter) => State.Partitions.All(p => p.Letter != letter);
        private void Step(string action)
        {
            Steps.Add(action);
            if (FailAt == action) throw new InvalidOperationException("simulated failure");
        }
        public void Resize(int disk, int partition, ulong size)
        {
            Step("Resize");
            State = State with { Partitions = State.Partitions.Select(p => p.DiskNumber == disk && p.Number == partition ? p with { Size = size, Offset = p.Offset + (ShiftOffset ? G : 0), FreeBytes = size < p.Size ? p.FreeBytes - (p.Size - size) : p.FreeBytes } : p).ToArray() };
        }
        public int Create(int disk, ulong offset, ulong size)
        {
            Step("Create");
            CreatedGeometry = (disk, offset, size);
            var number = State.Partitions.Where(p => p.DiskNumber == disk).Max(p => p.Number) + 1;
            State = State with { Partitions = [.. State.Partitions, Part(number, offset, size, null) with { DiskNumber = disk, IsBoot = false, FileSystem = "", Label = "", FreeBytes = 0, NoDefaultDriveLetter = CreatedWithoutDefaultLetter }] };
            return ReturnOldNumber ? 1 : number;
        }
        public void Format(int disk, int partition, FileSystemKind kind)
        {
            Step("Format");
            State = State with { Partitions = State.Partitions.Select(p => p.DiskNumber == disk && p.Number == partition ? p with { FileSystem = kind == FileSystemKind.Ntfs ? "NTFS" : "exFAT", FreeBytes = p.Size } : p).ToArray() };
        }
        public void SetLabel(int disk, int partition, string label)
        {
            Step("Label");
            State = State with { Partitions = State.Partitions.Select(p => p.DiskNumber == disk && p.Number == partition ? p with { Label = label } : p).ToArray() };
        }
        public void SetLetter(int disk, int partition, char letter)
        {
            Step("Letter");
            State = State with { Partitions = State.Partitions.Select(p => p.DiskNumber == disk && p.Number == partition ? p with { Letter = letter } : p).ToArray() };
        }
        public bool IsOnAcPower() => Ac;
        public void Delete(int disk, int partition)
        {
            Step("Delete");
            State = State with { Partitions = State.Partitions.Where(p => p.DiskNumber != disk || p.Number != partition)
                .Select(p => p.DiskNumber == disk ? p with
                {
                    Number = RenumberAfterDelete && p.Number > partition ? p.Number - 1 : p.Number,
                    SupportedMax = PostDeleteSupportedMax ?? p.SupportedMax
                } : p).ToArray() };
        }
        public ScanResult Scan(int disk, int partition)
        {
            Step("Scan");
            var p = State.Partitions.Single(x => x.DiskNumber == disk && x.Number == partition);
            return new(disk, partition, p.Letter, ScanHasErrors, ScanHasErrors ? "ErrorsFound" : "NoErrorsFound");
        }
        public string Repair(char letter, bool systemDrive) { Step("Repair"); return "scheduled"; }
        public VolumeProbe Probe(char letter) => ProbeState;
    }
    private static OperationRequest Create(int source = 1, ulong offset = 0, char letter = 'D', string label = "Data", ulong bytes = 10 * G) =>
        new(Operation.Create, 0, source, bytes, offset, FileSystemKind.Ntfs, label, letter);
    private static RunResult Run(Fake f, StorageSnapshot preview, OperationRequest? request = null, Confirmation? confirmation = null) =>
        new OperationRunner(f, 'C', f).Execute(preview, request ?? Create(), confirmation ?? new(true));
    private sealed class PendingStore : IPendingCreateStore
    {
        public PendingCreate? Value;
        public PendingCreate? Load() => Value;
        public void Save(PendingCreate pending) => Value = pending;
        public void Clear() => Value = null;
    }

    [Fact] public void WindowCannotCloseWhileRunning() { Assert.False(OperationRunner.CanClose(true)); Assert.True(OperationRunner.CanClose(false)); }
    [Fact] public void EveryStageReadsBackState()
    {
        var s = Initial(); var f = new Fake(s);
        Assert.True(Run(f, s).Succeeded);
        Assert.True(f.ReadCount >= 6);
    }
    [Fact] public void FirstPostShrinkReadTimesOutThenRetryCompletes()
    {
        var initial = Initial(); var fake = new Fake(initial) { ReadDiskFailures = 1 };
        var store = new PendingStore(); var log = new List<string>();
        var result = new OperationRunner(fake, 'C', fake, store).Execute(initial, Create(), new(true), log.Add);
        Assert.True(result.Succeeded, result.Message);
        Assert.Null(store.Value);
        Assert.Contains(log, x => x.Contains("READBACK disk=0 attempt=1") && x.Contains("result=failed") && x.Contains("elapsed_ms="));
        Assert.Contains(log, x => x.Contains("READBACK disk=0 attempt=2") && x.Contains("result=ok"));
    }
    [Theory][InlineData(false)][InlineData(true)]
    public void FailedCreateLeavesRecoverableStateForEitherButton(bool restore)
    {
        var initial = Initial(); var fake = new Fake(initial) { FailAt = "Create" };
        var store = new PendingStore();
        var failed = new OperationRunner(fake, 'C', fake, store).Execute(initial, Create(), new(true));
        Assert.False(failed.Succeeded);
        Assert.True(failed.Incomplete);
        Assert.NotNull(store.Value);
        Assert.Equal(90 * G, fake.State.Partitions.Single().Size);
        fake.FailAt = null;
        var result = new OperationRunner(fake, 'C', fake, store).Recover(store.Value!, restore);
        Assert.True(result.Succeeded, result.Message);
        Assert.Null(store.Value);
        Assert.Equal(restore ? 100 * G : 90 * G, fake.State.Partitions.Single(x => x.Number == 1).Size);
        Assert.Equal(restore ? 1 : 2, fake.State.Partitions.Count);
    }
    [Fact] public void ThreeFailedPostShrinkReadsLeavePendingStateWithoutCreating()
    {
        var initial = Initial(); var fake = new Fake(initial) { ReadDiskFailures = 3 };
        var store = new PendingStore(); var log = new List<string>();
        var failed = new OperationRunner(fake, 'C', fake, store).Execute(initial, Create(), new(true), log.Add);
        Assert.False(failed.Succeeded);
        Assert.True(failed.Incomplete);
        Assert.NotNull(store.Value);
        Assert.DoesNotContain("Create", fake.Steps);
        Assert.Equal(3, log.Count(x => x.StartsWith("READBACK") && x.Contains("result=failed")));
        var resumed = new OperationRunner(fake, 'C', fake, store).Recover(store.Value!, false);
        Assert.True(resumed.Succeeded, resumed.Message);
        Assert.Null(store.Value);
    }
    [Fact] public void OtherDiskTimeoutAfterShrinkDoesNotAffectTarget()
    {
        var initial = Initial();
        var fake = new Fake(initial) { FailFullReadAfterResize = true };
        var result = Run(fake, initial);
        Assert.True(result.Succeeded, result.Message);
        Assert.All(fake.ReadDiskNumbers, number => Assert.Equal(0, number));
        Assert.Equal(1, fake.ReadCount - fake.ReadDiskNumbers.Count);
    }
    [Fact] public void PendingOperationRoundTripsForRestart()
    {
        var pending = new PendingCreate(Create(), 100 * G, G, 'C', "Created", 2, "test-disk-0");
        var json = System.Text.Json.JsonSerializer.Serialize(pending, StorageJson.Options);
        Assert.Equal(pending, StorageJson.Deserialize<PendingCreate>(json));
    }
    [Fact] public void RecoveryRejectsDifferentDiskIdentity()
    {
        var initial = Initial(); var fake = new Fake(initial) { FailAt = "Create" };
        var store = new PendingStore();
        Assert.True(new OperationRunner(fake, 'C', fake, store).Execute(initial, Create(), new(true)).Incomplete);
        fake.FailAt = null;
        fake.State = fake.State with { Disks = [fake.State.Disks[0] with { Identity = "replacement-disk" }] };
        var result = new OperationRunner(fake, 'C', fake, store).Recover(store.Value!, false);
        Assert.False(result.Succeeded);
        Assert.True(result.Incomplete);
        Assert.DoesNotContain("Format", fake.Steps);
    }
    [Fact] public void BackUpCheckboxRequired() { var s = Initial(); var f = new Fake(s); Assert.False(Run(f, s, confirmation: new(false)).Succeeded); Assert.Empty(f.Steps); }
    [Fact] public void SystemDriveRunsWithBackupOnly() { var s = Initial(); var f = new Fake(s); Assert.True(Run(f, s, confirmation: new(true)).Succeeded); Assert.Contains("Resize", f.Steps); }
    [Fact] public void BatteryBlocksMutation() { var s = Initial(); var f = new Fake(s) { Ac = false }; Assert.False(Run(f, s).Succeeded); Assert.Empty(f.Steps); }
    [Fact] public void ChangedLayoutBlocksMutation() { var s = Initial(); var f = new Fake(Initial(Part() with { Size = 90 * G })); Assert.False(Run(f, s).Succeeded); Assert.Empty(f.Steps); }
    [Theory][InlineData(Operation.Create)][InlineData(Operation.Expand)][InlineData(Operation.Delete)][InlineData(Operation.Format)]
    public void FloatingVolumeFieldsDoNotChangeLayout(Operation kind)
    {
        var target = Part(2, 101 * G, 100 * G, 'D') with { IsBoot = false };
        var preview = Initial(Part(), target);
        var changed = preview with { Partitions = preview.Partitions.Select(p => p with { FreeBytes = p.FreeBytes + G, SupportedMin = p.SupportedMin + G, SupportedMax = p.SupportedMax - G }).Reverse().ToArray(), UsedLetters = ['X'] };
        var request = kind switch
        {
            Operation.Create => Create(0, 201 * G, 'E'),
            Operation.Expand => new(Operation.Expand, 0, 2, 10 * G),
            _ => new(kind, 0, 2, 0)
        };
        var f = new Fake(changed);
        var result = Run(f, preview, request, kind is Operation.Delete or Operation.Format ? new(true) : new(true));
        Assert.True(result.Succeeded, result.Message);
        Assert.NotEmpty(f.Steps);
    }
    [Theory][InlineData("Offset")][InlineData("Size")][InlineData("GptType")][InlineData("Letter")]
    public void StructuralChangeStopsAllMutationsAndLogsActualDifference(string field)
    {
        var preview = Initial(Part());
        var old = preview.Partitions[0];
        var changed = field switch
        {
            "Offset" => old with { Offset = old.Offset + G },
            "Size" => old with { Size = old.Size - G },
            "GptType" => old with { GptType = "different" },
            _ => old with { Letter = 'R' }
        };
        var f = new Fake(Initial(changed)); var log = new List<string>();
        var result = new OperationRunner(f, 'C', f).Execute(preview, Create(), new(true), log.Add);
        Assert.False(result.Succeeded);
        Assert.Empty(f.Steps);
        Assert.Contains(log, x => x.Contains(field) && x.Contains("Disk 0 Partition 1"));
    }
    [Fact] public void FormatIsOnlyCalledForJustCreatedPartition()
    {
        var s = Initial(); var f = new Fake(s);
        Assert.True(Run(f, s).Succeeded);
        Assert.Equal(["Resize", "Scan", "Create", "Format", "Label", "Letter", "Scan"], f.Steps);
        Assert.Equal("Data", f.State.Partitions[0].Label);
        Assert.Equal('C', f.State.Partitions[0].Letter);
        Assert.Equal('D', f.State.Partitions[1].Letter);
        Assert.Equal("Data", f.State.Partitions[1].Label);
    }
    [Fact] public void UnknownCreatedIdentityCannotBeFormatted()
    {
        var s = Initial(); var f = new Fake(s) { ReturnOldNumber = true };
        Assert.False(Run(f, s).Succeeded);
        Assert.DoesNotContain("Format", f.Steps);
    }
    [Theory]
    [InlineData(null)]
    [InlineData("Create")]
    [InlineData("Format")]
    public void NewPartitionWithoutDefaultLetterCanBeCompleted(string? interruptedAt)
    {
        var initial = Initial(Part() with { IsPageFile = true });
        var fake = new Fake(initial) { CreatedWithoutDefaultLetter = true, FailAt = interruptedAt };
        var store = new PendingStore();
        var runner = new OperationRunner(fake, 'C', fake, store);
        var result = runner.Execute(initial, Create(letter: 'G', label: "資料測試", bytes: G), new(true));
        if (interruptedAt is not null)
        {
            Assert.True(result.Incomplete);
            Assert.NotNull(store.Value);
            fake.FailAt = null;
            result = runner.Recover(store.Value, false);
        }
        Assert.True(result.Succeeded, result.Message);
        Assert.Null(store.Value);
        var created = Assert.Single(result.Current.Partitions, p => p.Number == 2);
        Assert.True(created.NoDefaultDriveLetter);
        Assert.Equal("NTFS", created.FileSystem);
        Assert.Equal("資料測試", created.Label);
        Assert.Equal('G', created.Letter);
    }
    [Fact] public void RecoveryRejectsPageFileOnNonWindowsSource()
    {
        var source = Part(size: 90 * G, letter: 'E') with { IsBoot = false, IsPageFile = true };
        var fake = new Fake(Initial(source));
        var pending = new PendingCreate(Create(), 100 * G, G, 'E', "Shrunk", null, "test-disk-0");
        var result = new OperationRunner(fake, 'C').Recover(pending, false);
        Assert.False(result.Succeeded);
        Assert.True(result.Incomplete);
        Assert.Contains("來源分割區或磁碟狀態已變更", result.Message);
        Assert.Empty(fake.Steps);
    }
    [Theory]
    [InlineData(Operation.Create)]
    [InlineData(Operation.Expand)]
    [InlineData(Operation.Delete)]
    [InlineData(Operation.Format)]
    public void ExistingPartitionWithoutDefaultLetterRemainsProtected(Operation kind)
    {
        var target = Part(letter: 'E') with { IsBoot = false, NoDefaultDriveLetter = true };
        var snapshot = Initial(target);
        var fake = new Fake(snapshot);
        var request = Create() with { Kind = kind };
        Assert.True(PartitionRules.IsProtected(target));
        Assert.False(PartitionRules.CanSelect(target, kind, 'C'));
        Assert.False(PartitionRules.Check(snapshot, request, 'C').Allowed);
        Assert.False(Run(fake, snapshot, request).Succeeded);
        Assert.Empty(fake.Steps);
    }
    [Fact] public void ExistingFreeSpaceCreationDoesNotShrink()
    {
        var s = Initial(); var f = new Fake(s);
        Assert.True(Run(f, s, Create(0, 101 * G), new(true)).Succeeded);
        Assert.Equal(["Create", "Format", "Label", "Letter", "Scan"], f.Steps);
    }
    [Fact] public void Disk1CreateUsesExpectedOffsetSizeAndStepOrder()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PartitionTW.slnx"))) directory = directory.Parent;
        var snapshot = StorageSnapshot.FromJson(File.ReadAllBytes(Path.Combine(directory!.FullName, "tests", "fixtures", "win11-26h2-bridge-read.json")));
        var f = new Fake(snapshot);
        var request = new OperationRequest(Operation.Create, 1, 0, 10737418240UL, 214765142016UL, FileSystemKind.Ntfs, "DataS", 'S');
        var result = new OperationRunner(f, 'C', f).Execute(snapshot, request, new(true));
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal((1, 214765142016UL, 10737418240UL), f.CreatedGeometry);
        Assert.Equal(["Create", "Format", "Label", "Letter", "Scan"], f.Steps);
    }
    [Fact] public void ExpansionDoesNotFormat()
    {
        var s = Initial(); var f = new Fake(s);
        Assert.True(Run(f, s, new(Operation.Expand, 0, 1, 10 * G)).Succeeded);
        Assert.Equal(["Resize", "Scan"], f.Steps);
    }
    [Theory][InlineData("Resize")][InlineData("Create")][InlineData("Format")][InlineData("Label")][InlineData("Letter")]
    public void FailureStopsFurtherSteps(string failAt)
    {
        var s = Initial(); var f = new Fake(s) { FailAt = failAt };
        var result = Run(f, s);
        Assert.False(result.Succeeded);
        Assert.Equal(failAt, f.Steps.Last());
    }
    [Fact] public void CanCreateSeveralDrivesAndShrinkADataDrive()
    {
        var f = new Fake(Initial(Part(size: 300 * G) with { FreeBytes = 260 * G, SupportedMin = 50 * G }));
        foreach (var (letter, label) in new[] { ('D', "Docs"), ('E', "Media"), ('F', "Backup") })
        {
            var s = f.Read();
            Assert.True(Run(f, s, Create(1, letter: letter, label: label, bytes: 40 * G)).Succeeded);
        }
        var d = f.State.Partitions.Single(x => x.Letter == 'D');
        Assert.True(Run(f, f.Read(), Create(d.Number, letter: 'G', label: "Games"), new(true)).Succeeded);
        Assert.Equal(["Docs", "Media", "Backup", "Games"], f.State.Partitions.Where(x => x.Number > 1).Select(x => x.Label).ToArray());
    }
    [Fact] public void CanExpandEAfterUserRemovesAdjacentF()
    {
        var e = Part(2, 101 * G, 30 * G, 'E') with { IsBoot = false };
        var fPart = Part(3, 131 * G, 30 * G, 'F') with { IsBoot = false };
        var s = Initial(Part(), e, fPart); var f = new Fake(s);
        Assert.False(Run(f, s, new(Operation.Expand, 0, 2, 10 * G), new(true)).Succeeded);
        Assert.Empty(f.Steps);
        f.State = Initial(Part(), e);
        Assert.True(Run(f, f.State, new(Operation.Expand, 0, 2, 10 * G), new(true)).Succeeded);
    }
    [Fact] public void DeleteReadbackReplacesSurvivingPartitionsForImmediateExpand()
    {
        var r = Part(1, G, 160 * G, 'R') with { IsBoot = false, SupportedMax = 160 * G };
        var s = Part(2, 161 * G, 40 * G, 'S') with { IsBoot = false };
        var initial = Initial(r, s);
        var fake = new Fake(initial) { PostDeleteSupportedMax = 250 * G };
        var deleted = Run(fake, initial, new(Operation.Delete, 0, 2, 0), new(true));
        Assert.True(deleted.Succeeded, deleted.Message);
        Assert.DoesNotContain(deleted.Current.Partitions, p => p.Number == 2);
        Assert.Equal(250 * G, deleted.Current.Partitions.Single(p => p.Number == 1).SupportedMax);
        var expanded = Run(fake, deleted.Current, new(Operation.Expand, 0, 1, 40 * G));
        Assert.True(expanded.Succeeded, expanded.Message);
    }
    [Fact] public void CThenDThenRecoveryUsesOrdinaryDeleteAndExpand()
    {
        var c = Part() with { SupportedMax = 100 * G };
        var d = Part(2, 101 * G, 40 * G, 'D') with { IsBoot = false };
        var recovery = Part(3, 141 * G, G, null) with { IsBoot = false, GptType = "de94bba4-06d1-4d40-a16a-bfd50179d6ac" };
        var initial = Initial(c, d, recovery);
        var fake = new Fake(initial) { PostDeleteSupportedMax = 141 * G, RenumberAfterDelete = true };
        var deleted = Run(fake, initial, new(Operation.Delete, 0, 2, 0), new(true));
        Assert.True(deleted.Succeeded, deleted.Message);
        var expanded = Run(fake, deleted.Current, new(Operation.Expand, 0, 1, 40 * G));
        Assert.True(expanded.Succeeded, expanded.Message);
        Assert.Equal(G, fake.State.Partitions.Single(p => p.Letter == 'C').Offset);
        Assert.Equal(140 * G, fake.State.Partitions.Single(p => p.Letter == 'C').Size);
        Assert.Equal(141 * G, fake.State.Partitions.Single(PartitionRules.IsRecovery).Offset);
    }
    [Fact] public void SplitFromCPlacesNewDriveAtCTailBeforeRecovery()
    {
        var recovery = Part(2, 101 * G, G, null) with { IsBoot = false, GptType = "de94bba4-06d1-4d40-a16a-bfd50179d6ac" };
        var initial = Initial(Part(), recovery);
        var fake = new Fake(initial);
        var result = Run(fake, initial, Create(letter: 'E'));
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal((0, 91 * G, 10 * G), fake.CreatedGeometry);
        Assert.Equal(91 * G, fake.State.Partitions.Single(p => p.Letter == 'C').Offset + fake.State.Partitions.Single(p => p.Letter == 'C').Size);
        Assert.Equal(101 * G, fake.State.Partitions.Single(PartitionRules.IsRecovery).Offset);
    }
    [Theory][InlineData(Operation.Delete)][InlineData(Operation.Format)]
    public void DestructiveActionsNeedBackupButNoTypedTarget(Operation kind)
    {
        var d = Part(2, 101 * G, 30 * G, 'D') with { IsBoot = false, Label = "Archive" };
        var s = Initial(Part(), d); var request = new OperationRequest(kind, 0, 2, 0);
        var blocked = new Fake(s);
        Assert.False(Run(blocked, s, request, new(false)).Succeeded);
        Assert.Empty(blocked.Steps);
        var good = new Fake(s);
        Assert.True(Run(good, s, request, new(true)).Succeeded);
        Assert.Contains(kind == Operation.Delete ? "Delete" : "Format", good.Steps);
    }
    [Theory][InlineData(Operation.Delete)][InlineData(Operation.Format)]
    public void OtherWindowsMustBeAcknowledgedForDestructiveActions(Operation kind)
    {
        var s = Initial(Part(), Part(2, 101 * G, 30 * G, 'D') with { IsBoot = false });
        var f = new Fake(s) { ProbeState = new(true, HibernationState.None, ["Windows"]) };
        var request = new OperationRequest(kind, 0, 2, 0);
        Assert.False(Run(f, s, request, new(true)).Succeeded);
        Assert.Empty(f.Steps);
        Assert.True(Run(f, s, request, new(true, true)).Succeeded);
    }
    [Theory][InlineData(Operation.Create)][InlineData(Operation.Expand)][InlineData(Operation.Delete)][InlineData(Operation.Format)]
    public void HibernatedOtherWindowsBlocksAllMutations(Operation kind)
    {
        var s = Initial(Part(), Part(2, 101 * G, 100 * G, 'D') with { IsBoot = false });
        var f = new Fake(s) { ProbeState = new(true, HibernationState.Active, []) };
        var request = kind switch { Operation.Create => Create(2, letter: 'E'), Operation.Expand => new(Operation.Expand, 0, 2, 10 * G), _ => new(kind, 0, 2, 0) };
        Assert.False(Run(f, s, request, new(true, true)).Succeeded);
        Assert.Empty(f.Steps);
    }
    [Theory][InlineData(Operation.Create)][InlineData(Operation.Expand)]
    public void DataAndOtherWindowsCanResizeWithoutMovingStart(Operation kind)
    {
        foreach (var other in new[] { false, true })
        {
            var d = Part(2, 101 * G, 100 * G, 'D') with { IsBoot = false, FreeBytes = 70 * G, SupportedMax = 450 * G };
            var s = Initial(Part(), d); var f = new Fake(s) { ProbeState = new(other, HibernationState.None, []) };
            var request = kind == Operation.Create ? Create(2, letter: 'E') : new(Operation.Expand, 0, 2, 10 * G);
            var result = Run(f, s, request, new(true, other));
            Assert.True(result.Succeeded, result.Message);
            Assert.Equal(d.Offset, result.Current.Partitions.Single(x => x.Number == 2).Offset);
            Assert.Contains("Scan", f.Steps);
        }
    }
    [Theory][InlineData(Operation.Create)][InlineData(Operation.Expand)]
    public void ChangedStartOffsetStopsBeforeFurtherMutation(Operation kind)
    {
        var s = Initial(); var f = new Fake(s) { ShiftOffset = true };
        var request = kind == Operation.Create ? Create() : new(Operation.Expand, 0, 1, 10 * G);
        Assert.False(Run(f, s, request).Succeeded);
        Assert.Equal(["Resize"], f.Steps);
    }
    [Fact] public void ScanNeverTriggersRepairAutomatically()
    {
        var s = Initial(); var f = new Fake(s) { ScanHasErrors = true };
        var result = Run(f, s);
        Assert.True(result.Succeeded);
        Assert.Contains(result.Checks!, x => x.HasErrors);
        Assert.DoesNotContain("Repair", f.Steps);
    }
    [Theory][InlineData("HIBR", HibernationState.Active)][InlineData("hibr", HibernationState.Active)]
    [InlineData("WAKE", HibernationState.Active)][InlineData("wake", HibernationState.Active)]
    [InlineData("NONE", HibernationState.None)]
    public void HibernationHeaderIsCaseInsensitive(string header, HibernationState expected) =>
        Assert.Equal(expected, HibernationStateDetector.FromHeader(System.Text.Encoding.ASCII.GetBytes(header)));
    [Fact] public void UnreadableHibernationStateDoesNotBlock()
    {
        var s = Initial(Part(), Part(2, 101 * G, 100 * G, 'D') with { IsBoot = false });
        var f = new Fake(s) { ProbeState = new(true, HibernationState.Unknown, []) };
        Assert.True(Run(f, s, Create(2, letter: 'E'), new(true, true)).Succeeded);
    }
}
