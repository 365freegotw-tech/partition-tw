using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.Json;
using PartitionTW.Core;

namespace PartitionTW.Tests;

public class ReadCoordinatorTests
{
    private const ulong G = PartitionRules.GiB;
    private sealed class FakeSource(bool hangY = true, SafetyProbe? ySafety = null, bool unlettered = false) : IReadProbeSource
    {
        public ConcurrentBag<string> Calls { get; } = [];
        public ConcurrentBag<BridgeRequest> Requests { get; } = [];
        private static readonly DiskInfo Disk = new(1, 300 * G, PartitionStyle.Gpt, "Virtual", false, false, false, false, false);
        private static PartitionInfo Part(int number, ulong offset, char? letter) => new(1, number, offset, 100 * G, letter,
            "", "", 0, "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 0, false, false, false, false,
            false, false, false, false, false, false, 0, 0);
        public async Task<string> QueryAsync(string action, int disk, int partition, CancellationToken cancellationToken)
        {
            Calls.Add($"{action}:{partition}");
            Requests.Add(BridgeRequests.Query(action, disk, partition));
            if (hangY && action == "read-safety" && partition == 2) await Task.Delay(Timeout.Infinite, cancellationToken);
            object value = action switch
            {
                "read-disks" => new[] { Disk },
                "read-disk" => Disk,
                "read-partitions" => unlettered ? new[] { Part(1, G, 'R'), Part(2, 150 * G, 'Y'), Part(3, 260 * G, null) with { Size = 20 * G } } : new[] { Part(1, G, 'R'), Part(2, 150 * G, 'Y') },
                "read-safety" => partition == 2 && ySafety is not null ? ySafety : new SafetyProbe(false, false, false),
                "read-volume" => new VolumeDetails("NTFS", "Data", 80 * G, false),
                "read-limits" => new SizeDetails(10 * G, 100 * G),
                "read-letters" => new[] { 'R', 'Y' },
                _ => throw new InvalidOperationException(action)
            };
            return JsonSerializer.Serialize(value, StorageJson.Options);
        }
    }
    private sealed class HiddenRecoverySource(bool mbr, string? failure = null, bool empty = false) : IReadProbeSource
    {
        private readonly FakeSource inner = new(false, unlettered: true);
        public ConcurrentBag<string> Calls => inner.Calls;
        public async Task<string> QueryAsync(string action, int disk, int partition, CancellationToken token)
        {
            var json = await inner.QueryAsync(action, disk, partition, token);
            if (action == "read-partitions")
            {
                var parts = StorageJson.Deserialize<PartitionInfo[]>(json);
                parts[2] = parts[2] with { IsHidden = true, GptType = mbr ? "" : "{de94bba4-06d1-4d40-a16a-bfd50179d6ac}", MbrType = mbr ? 39 : 0 };
                return JsonSerializer.Serialize(parts, StorageJson.Options);
            }
            if (action == "read-volume" && partition == 3)
            {
                if (failure is not null) throw new InvalidOperationException(failure);
                if (empty) return JsonSerializer.Serialize(new VolumeDetails("", "", 0, false));
            }
            return json;
        }
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task HiddenGptAndMbrRecoveryReadsVolumeWithoutLetterSafetyOrLimits(bool mbr)
    {
        var source = new HiddenRecoverySource(mbr);
        var snapshot = await new ReadCoordinator(source).ReadAsync();
        var recovery = Assert.Single(snapshot.Partitions, PartitionRules.IsRecovery);
        Assert.True(recovery.IsHidden);
        Assert.Null(recovery.Letter);
        Assert.Equal("NTFS", recovery.FileSystem);
        Assert.Null(recovery.ProbeError);
        Assert.Contains("read-volume:3", source.Calls);
        Assert.DoesNotContain("read-safety:3", source.Calls);
        Assert.DoesNotContain("read-limits:3", source.Calls);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task HiddenRecoveryReadFailureOrEmptyFileSystemSetsProbeError(bool empty)
    {
        var source = new HiddenRecoverySource(false, empty ? null : "Get-Volume failed", empty);
        var snapshot = await new ReadCoordinator(source).ReadAsync();
        var recovery = Assert.Single(snapshot.Partitions, PartitionRules.IsRecovery);
        Assert.Contains(empty ? "未回傳檔案系統" : "Get-Volume failed", recovery.ProbeError);
        Assert.False(PartitionRules.CanSelect(recovery, Operation.Delete));
    }

    private sealed class FiveDiskSource : IReadProbeSource
    {
        public async Task<string> QueryAsync(string action, int disk, int partition, CancellationToken cancellationToken)
        {
            if (disk == 4 && action == "read-disk") await Task.Delay(Timeout.Infinite, cancellationToken);
            object value = action switch
            {
                "read-disks" => Enumerable.Range(0, 5).Select(Disk).ToArray(),
                "read-disk" => Disk(disk),
                "read-partitions" => new[] { Part(disk) },
                "read-safety" => new SafetyProbe(false, false, false),
                "read-volume" => new VolumeDetails("NTFS", "Data", 80 * G, false),
                "read-limits" => new SizeDetails(10 * G, 200 * G),
                "read-letters" => new[] { 'R', 'S', 'T', 'U' },
                _ => throw new InvalidOperationException(action)
            };
            return JsonSerializer.Serialize(value, StorageJson.Options);
        }
        private static DiskInfo Disk(int number) => new(number, 300 * G, PartitionStyle.Gpt, "Virtual", false, false, false, false, false);
        private static PartitionInfo Part(int disk) => new(disk, 1, G, 100 * G, (char)('R' + disk), "", "", 0,
            "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 0, false, false, false, false, false, false,
            false, false, false, false, 0, 0);
    }

    [Fact]
    public async Task FullReadSendsOnlyValidBridgeRequests()
    {
        var source = new FakeSource(hangY: false);
        await new ReadCoordinator(source).ReadAsync();

        Assert.Equal(new[] { "read-disk", "read-disks", "read-letters", "read-limits", "read-partitions", "read-safety", "read-volume" },
            source.Requests.Select(request => request.Action).Distinct().Order(StringComparer.Ordinal));
        Assert.All(source.Requests, request => Assert.Null(BridgeCommand.Validate(request)));
    }

    [Fact]
    public async Task NewlyFormattedPartitionCanBeReadBeforeDriveLetterAssignment()
    {
        var source = new FakeSource(false, unlettered: true);
        var snapshot = await new ReadCoordinator(source).ReadAsync();
        var newPart = snapshot.Partitions.Single(p => p.Number == 3);
        Assert.Equal("NTFS", newPart.FileSystem);
        Assert.Equal("Data", newPart.Label);
        Assert.DoesNotContain("read-safety:3", source.Calls);
        Assert.DoesNotContain("read-limits:3", source.Calls);
    }
    [Fact]
    public async Task TargetedReadSkipsDiscoveryAndUnrelatedVolumeProbes()
    {
        var source = new FakeSource();
        var snapshot = await new ReadCoordinator(source).ReadDiskAsync(1, partition: 1);
        Assert.Single(snapshot.Disks);
        Assert.Contains("read-disk:-1", source.Calls);
        Assert.DoesNotContain("read-disks:-1", source.Calls);
        Assert.DoesNotContain("read-safety:2", source.Calls);
        Assert.DoesNotContain("read-volume:2", source.Calls);
        Assert.DoesNotContain("read-limits:2", source.Calls);
    }
    [Fact]
    public async Task WholeDiskRereadAlsoRefreshesUsedDriveLetters()
    {
        var source = new FakeSource(false);
        var snapshot = await new ReadCoordinator(source).ReadDiskAsync(1);
        Assert.True(snapshot.UsedLettersKnown);
        Assert.Equal(['R', 'Y'], snapshot.UsedLetters);
        Assert.Contains("read-letters:-1", source.Calls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DirtyOrEncryptedVolumeSkipsExpensiveProbes(bool dirty, bool encrypted)
    {
        var source = new FakeSource(false, new SafetyProbe(dirty, encrypted, false));
        var snapshot = await new ReadCoordinator(source).ReadAsync();
        Assert.DoesNotContain("read-volume:2", source.Calls);
        Assert.DoesNotContain("read-limits:2", source.Calls);
        Assert.Contains("read-limits:1", source.Calls);
        Assert.False(PartitionRules.CanSelect(snapshot.Partitions.Single(p => p.Letter == 'Y'), Operation.Create));
        Assert.True(PartitionRules.CanSelect(snapshot.Partitions.Single(p => p.Letter == 'R'), Operation.Create));
    }

    [Fact]
    public async Task HungVolumeTimesOutWhileOtherVolumeStaysUsableAndEveryStepIsLogged()
    {
        var log = new List<string>();
        var watch = Stopwatch.StartNew();
        var snapshot = await new ReadCoordinator(new FakeSource(), TimeSpan.FromMilliseconds(80), TimeSpan.FromSeconds(2))
            .ReadAsync(log: line => { lock (log) log.Add(line); });
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
        var usable = snapshot.Partitions.Single(p => p.Letter == 'R');
        var unknown = snapshot.Partitions.Single(p => p.Letter == 'Y');
        Assert.Null(usable.ProbeError);
        Assert.Contains("單項超過 0.08 秒", unknown.ProbeError);
        Assert.True(PartitionRules.Check(snapshot, new(Operation.Create, 1, usable.Number, 10 * G, Letter: 'S'), 'C').Allowed);
        Assert.False(PartitionRules.Check(snapshot, new(Operation.Create, 1, unknown.Number, 10 * G, Letter: 'S'), 'C').Allowed);
        Assert.False(PartitionRules.Targets(snapshot, Operation.Create, 'C').Single(t => t.Letter == 'Y').IsSelectable);
        Assert.Contains(log, line => line.Contains("READ START Disk 1 / 分割區 2 · read-safety"));
        Assert.Contains(log, line => line.Contains("read-safety") && line.Contains("elapsed_ms=") && line.Contains("result=failed"));
        Assert.All(log.Where(line => line.StartsWith("READ END")), line => Assert.Contains("elapsed_ms=", line));
    }
    [Fact]
    public async Task TotalTimeoutKeepsFourCompletedDisksOperable()
    {
        var snapshot = await new ReadCoordinator(new FiveDiskSource(), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(100)).ReadAsync();
        Assert.Equal(5, snapshot.Disks.Count);
        Assert.NotNull(snapshot.Disks.Single(x => x.Number == 4).ProbeError);
        for (var disk = 0; disk < 4; disk++)
        {
            Assert.Null(snapshot.Disks.Single(x => x.Number == disk).ProbeError);
            var source = snapshot.Partitions.Single(x => x.DiskNumber == disk);
            Assert.Null(source.ProbeError);
            Assert.True(PartitionRules.Check(snapshot, new(Operation.Create, disk, 1, 10 * G, Letter: 'V'), 'C').Allowed);
        }
    }

    private sealed class Round6WarmWorkerSource(TimeSpan warmupDelay, TimeSpan queryDelay) : IReadProbeSource, IStorageProvider, IVolumeProbe
    {
        private bool _isWarm;
        public TimeSpan QueryDelay { get; set; } = queryDelay;
        public int WarmupCount { get; private set; }
        public int ResetCount { get; private set; }
        public int QueryCount { get; private set; }
        public int TransientReadDiskFailures { get; set; }
        public List<string> Queries { get; } = [];
        public StorageSnapshot State { get; private set; } = LoadRound6Fixture();

        private static StorageSnapshot LoadRound6Fixture()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PartitionTW.slnx")))
                directory = directory.Parent;
            return StorageSnapshot.FromJson(File.ReadAllBytes(Path.Combine(directory!.FullName, "tests", "fixtures", "win11-26h2-bridge-read.json")));
        }

        public async Task WarmupAsync(CancellationToken cancellationToken)
        {
            if (_isWarm) return;
            WarmupCount++;
            await Task.Delay(warmupDelay, cancellationToken);
            _isWarm = true;
        }

        public async Task ResetAsync(CancellationToken cancellationToken)
        {
            ResetCount++;
            _isWarm = false;
            await WarmupAsync(cancellationToken);
        }

        public async Task<string> QueryAsync(string action, int disk, int partition, CancellationToken cancellationToken)
        {
            if (!_isWarm) throw new InvalidOperationException("Persistent PowerShell worker was not warmed up before query.");
            QueryCount++;
            lock (Queries) Queries.Add($"{action}:{disk}:{partition}");
            try
            {
                await Task.Delay(QueryDelay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                _isWarm = false;
                throw;
            }
            object value = action switch
            {
                "read-disks" => State.Disks.Select(d => d with { Style = PartitionStyle.Other, BusType = "" }).ToArray(),
                "read-disk" => State.Disks.Single(d => d.Number == disk),
                "read-partitions" => State.Partitions.Where(p => p.DiskNumber == disk)
                    .Select(p => p with { FileSystem = "", Label = "", FreeBytes = 0, SupportedMin = 0, SupportedMax = 0 }).ToArray(),
                "read-safety" => State.Partitions.Single(p => p.DiskNumber == disk && p.Number == partition) is var sp
                    ? new SafetyProbe(sp.IsDirty, sp.IsEncrypted, sp.IsPageFile, sp.DirtyError)
                    : throw new InvalidOperationException(),
                "read-volume" => State.Partitions.Single(p => p.DiskNumber == disk && p.Number == partition) is var vp
                    ? new VolumeDetails(vp.FileSystem, vp.Label, vp.FreeBytes, vp.OtherWindows)
                    : throw new InvalidOperationException(),
                "read-limits" => State.Partitions.Single(p => p.DiskNumber == disk && p.Number == partition) is var lp
                    ? new SizeDetails(lp.SupportedMin, lp.SupportedMax)
                    : throw new InvalidOperationException(),
                "read-letters" => State.UsedLetters ?? ['C', 'D', 'E', 'F', 'R'],
                _ => throw new InvalidOperationException(action)
            };
            return JsonSerializer.Serialize(value, StorageJson.Options);
        }

        public StorageSnapshot Read() => new ReadCoordinator(this).ReadAsync().GetAwaiter().GetResult();

        public StorageSnapshot ReadDisk(int disk, int partition = -1, ulong offset = 0)
        {
            if (TransientReadDiskFailures > 0)
            {
                TransientReadDiskFailures--;
                throw new TimeoutException("Simulated transient post-write readback failure");
            }
            return new ReadCoordinator(this, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60))
                .ReadDiskAsync(disk, partition, offset).GetAwaiter().GetResult();
        }

        public bool IsLetterAvailable(char letter) => !(State.UsedLetters ?? []).Contains(char.ToUpperInvariant(letter)) &&
            State.Partitions.All(p => p.Letter != char.ToUpperInvariant(letter));

        public void Resize(int disk, int partition, ulong size) =>
            State = State with
            {
                Partitions = State.Partitions.Select(p => p.DiskNumber == disk && p.Number == partition
                    ? p with { Size = size, FreeBytes = size < p.Size ? p.FreeBytes - (p.Size - size) : p.FreeBytes }
                    : p).ToArray()
            };

        public int Create(int disk, ulong offset, ulong size)
        {
            var next = State.Partitions.Where(p => p.DiskNumber == disk).Max(p => p.Number) + 1;
            var created = new PartitionInfo(disk, next, offset, size, null, "RAW", "", 0,
                "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 0, false, false, false, false,
                false, false, false, false, false, false, 0, size);
            State = State with { Partitions = [.. State.Partitions, created] };
            return next;
        }

        public void Format(int disk, int partition, FileSystemKind fileSystem) =>
            State = State with
            {
                Partitions = State.Partitions.Select(p => p.DiskNumber == disk && p.Number == partition
                    ? p with { FileSystem = fileSystem == FileSystemKind.Ntfs ? "NTFS" : "exFAT", FreeBytes = p.Size, SupportedMin = G, SupportedMax = p.Size }
                    : p).ToArray()
            };

        public void SetLabel(int disk, int partition, string label) =>
            State = State with
            {
                Partitions = State.Partitions.Select(p => p.DiskNumber == disk && p.Number == partition
                    ? p with { Label = label }
                    : p).ToArray()
            };

        public void SetLetter(int disk, int partition, char letter) =>
            State = State with
            {
                Partitions = State.Partitions.Select(p => p.DiskNumber == disk && p.Number == partition
                    ? p with { Letter = char.ToUpperInvariant(letter) }
                    : p).ToArray()
            };

        public void Delete(int disk, int partition) =>
            State = State with { Partitions = State.Partitions.Where(p => p.DiskNumber != disk || p.Number != partition).ToArray() };

        public ScanResult Scan(int disk, int partition)
        {
            var part = State.Partitions.Single(p => p.DiskNumber == disk && p.Number == partition);
            return new(disk, partition, part.Letter, false, $"唯讀檢查 {part.Letter}: NoErrorsFound");
        }

        public string Repair(char letter, bool systemDrive) => "ok";
        public bool IsOnAcPower() => true;
        public VolumeProbe Probe(char letter) => new(false, HibernationState.None, []);
    }

    [Fact]
    public async Task Round6Warmup20SecondsAndQuery2SecondsSucceedsForAllDisksAndPostWriteReadbackUsesWarmWorker()
    {
        var source = new Round6WarmWorkerSource(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(2));
        var coordinator = new ReadCoordinator(source);
        Assert.Equal(TimeSpan.FromSeconds(90), coordinator.WarmupTimeout);
        Assert.Equal(TimeSpan.FromSeconds(45), coordinator.ItemTimeout);
        Assert.Equal(TimeSpan.FromSeconds(60), coordinator.GetQueryTimeout(2));
        Assert.Equal(TimeSpan.FromSeconds(150), coordinator.GetOverallTimeout(2));

        var log = new List<string>();
        var snapshot = await coordinator.ReadAsync(log: line => { lock (log) log.Add(line); });

        Assert.Equal(1, source.WarmupCount);
        Assert.Equal(2, snapshot.Disks.Count);
        Assert.All(snapshot.Disks, d =>
        {
            Assert.Null(d.ProbeError);
            Assert.Equal(PartitionStyle.Gpt, d.Style);
            Assert.True(PartitionRules.CanRetryDisk(d));
        });
        Assert.Equal(6, snapshot.Partitions.Count);
        Assert.All(snapshot.Partitions, p => Assert.Null(p.ProbeError));

        var createTargets = PartitionRules.Targets(snapshot, Operation.Create, 'C');
        Assert.True(createTargets.Single(t => t.Letter == 'C').IsSelectable);
        Assert.True(createTargets.Single(t => t.Letter == 'R').IsSelectable);
        Assert.Contains(createTargets, t => t.DiskNumber == 1 && t.IsFree && t.IsSelectable);

        Assert.Contains(log, line => line.StartsWith("WARMUP START Windows Storage"));
        Assert.Contains(log, line => line.StartsWith("WARMUP END Windows Storage elapsed_ms=") && line.Contains("result=ok"));
        Assert.All(log.Where(line => line.StartsWith("READ END")), line => Assert.Contains("result=ok", line));

        // Requirement 4: Post-write readback (60s, 3 retries) also goes through the warm persistent worker without cold-start penalty.
        var singleDiskReadback = source.ReadDisk(1, 2);
        Assert.Equal(1, source.WarmupCount);
        Assert.Null(Assert.Single(singleDiskReadback.Disks).ProbeError);

        source.QueryDelay = TimeSpan.FromMilliseconds(20);
        source.TransientReadDiskFailures = 1;
        var runnerLog = new List<string>();
        var request = new OperationRequest(Operation.Create, 1, 2, 40 * G, 0, FileSystemKind.Ntfs, "NewS", 'S');
        var runResult = new OperationRunner(source, 'C', source).Execute(snapshot, request, new(true), line => { lock (runnerLog) runnerLog.Add(line); });
        Assert.True(runResult.Succeeded, runResult.Message);
        Assert.Equal(1, source.WarmupCount);
        Assert.Contains(runnerLog, line => line.Contains("READBACK disk=1 attempt=1") && line.Contains("result=failed"));
        Assert.Contains(runnerLog, line => line.Contains("READBACK disk=1 attempt=2") && line.Contains("result=ok"));
        Assert.Contains(runResult.Current.Partitions, p => p.DiskNumber == 1 && p.Letter == 'S' && p.Size == 40 * G);
    }

    private sealed class StuckOnceThenRecoverSource : IReadProbeSource
    {
        public int WarmupCount { get; private set; }
        public int ResetCount { get; private set; }
        private int _disk0ReadAttempts;
        public bool FailDisk0Forever { get; init; }
        public bool FailDisk0UntilManualRetry { get; set; }

        public Task WarmupAsync(CancellationToken cancellationToken)
        {
            WarmupCount++;
            return Task.CompletedTask;
        }

        public Task ResetAsync(CancellationToken cancellationToken)
        {
            ResetCount++;
            return WarmupAsync(cancellationToken);
        }

        public async Task<string> QueryAsync(string action, int disk, int partition, CancellationToken cancellationToken)
        {
            if (action == "read-disk" && disk == 0)
            {
                _disk0ReadAttempts++;
                if (FailDisk0Forever || FailDisk0UntilManualRetry || _disk0ReadAttempts == 1)
                    await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            object value = action switch
            {
                "read-disks" => new[]
                {
                    new DiskInfo(0, 80 * G, PartitionStyle.Other, "", false, false, false, false, false),
                    new DiskInfo(1, 250 * G, PartitionStyle.Other, "", false, false, false, false, false)
                },
                "read-disk" => new DiskInfo(disk, disk == 0 ? 80 * G : 250 * G, PartitionStyle.Gpt, "SATA", false, false, false, false, false, Identity: $"disk-{disk}"),
                "read-partitions" => new[]
                {
                    new PartitionInfo(disk, 1, G, (disk == 0 ? 70UL : 200UL) * G, disk == 0 ? 'C' : 'R', "", "", 0,
                        "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}", 0, false, disk == 0, false, false, false, false, false, false, false, false, 0, 0)
                },
                "read-safety" => new SafetyProbe(false, false, disk == 0),
                "read-volume" => new VolumeDetails("NTFS", disk == 0 ? "Windows" : "TestR", 50 * G, false),
                "read-limits" => new SizeDetails(20 * G, (disk == 0 ? 70UL : 200UL) * G),
                "read-letters" => new[] { 'C', 'R' },
                _ => throw new InvalidOperationException(action)
            };
            return JsonSerializer.Serialize(value, StorageJson.Options);
        }
    }

    [Fact]
    public async Task StuckWorkerIsKilledAndRestartedOnceAndRecovers()
    {
        var source = new StuckOnceThenRecoverSource();
        var log = new List<string>();
        var snapshot = await new ReadCoordinator(source, TimeSpan.FromMilliseconds(60), TimeSpan.FromSeconds(5))
            .ReadAsync(log: log.Add);

        Assert.Equal(1, source.ResetCount);
        Assert.Equal(2, source.WarmupCount);
        Assert.All(snapshot.Disks, d => Assert.Null(d.ProbeError));
        Assert.Contains(log, line => line.StartsWith("WARMUP RESTART START Windows Storage"));
        Assert.Contains(log, line => line.StartsWith("WARMUP RESTART END Windows Storage") && line.Contains("result=ok"));
    }

    [Fact]
    public async Task TimedOutDiskIsNotUnallocatedExcludedFromAllTargetListsAndRetryButtonOnlyRereadsThatDisk()
    {
        var source = new StuckOnceThenRecoverSource { FailDisk0UntilManualRetry = true };
        var coordinator = new ReadCoordinator(source, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5));
        var snapshot = await coordinator.ReadAsync();

        var disk0 = snapshot.Disks.Single(d => d.Number == 0);
        var disk1 = snapshot.Disks.Single(d => d.Number == 1);
        Assert.NotNull(disk0.ProbeError);
        Assert.Null(disk1.ProbeError);

        // 1. Presentation of timed-out disk is NEVER Unallocated (未配置); it is an unreadable failure segment.
        var disk0Layout = PartitionRules.Layout(snapshot, 0);
        var segment = Assert.Single(disk0Layout);
        Assert.True(segment.IsUnreadable);
        Assert.False(segment.IsFree);
        Assert.Equal("無法讀取，資料未變更", segment.Name);
        Assert.NotEqual("未配置", segment.Name);
        Assert.DoesNotContain("Unallocated", segment.Name, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(PartitionRules.FreeSpaces(snapshot, 0));

        // 2. Timed-out disk never appears in any operation's target list.
        foreach (var op in new[] { Operation.Create, Operation.Expand, Operation.Delete, Operation.Format })
        {
            var targets = PartitionRules.Targets(snapshot, op, 'C');
            Assert.DoesNotContain(targets, t => t.DiskNumber == 0);
            Assert.Contains(targets, t => t.DiskNumber == 1);
        }

        // 3. Retry button is enabled for both the timed-out disk and healthy disk.
        Assert.True(PartitionRules.CanRetryDisk(disk0, running: false));
        Assert.True(PartitionRules.CanRetryDisk(disk1, running: false));

        // 4. Pressing retry on Disk 0 only re-reads Disk 0 and recovers it.
        source.FailDisk0UntilManualRetry = false;
        var retried = await coordinator.ReadDiskAsync(0);
        var recoveredDisk0 = Assert.Single(retried.Disks);
        Assert.Equal(0, recoveredDisk0.Number);
        Assert.Null(recoveredDisk0.ProbeError);
        Assert.Single(retried.Partitions, p => p.DiskNumber == 0 && p.Letter == 'C');
    }

    private sealed class FailingWarmupSource(bool hang) : IReadProbeSource
    {
        public async Task WarmupAsync(CancellationToken cancellationToken)
        {
            if (hang) await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("Import-Module Storage 載入失敗");
        }
        public Task<string> QueryAsync(string action, int disk, int partition, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Should not query when warmup failed");
    }

    [Theory]
    [InlineData(true, "暖機超過")]
    [InlineData(false, "Import-Module Storage 載入失敗")]
    public async Task WarmupFailureClearlyReportsReasonAndLogsElapsed(bool hang, string expectedReason)
    {
        var log = new List<string>();
        var coordinator = new ReadCoordinator(new FailingWarmupSource(hang),
            itemTimeout: TimeSpan.FromSeconds(1),
            totalTimeout: TimeSpan.FromSeconds(2),
            warmupTimeout: TimeSpan.FromMilliseconds(60));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.ReadAsync(log: log.Add));
        Assert.Contains("Windows Storage 暖機失敗：", ex.Message);
        Assert.Contains(expectedReason, ex.Message);
        Assert.Contains(log, line => line.StartsWith("WARMUP END Windows Storage elapsed_ms=") && line.Contains("result=failed"));
    }
}
