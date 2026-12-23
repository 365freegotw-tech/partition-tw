using System.Text;
using System.Text.Json;
using PartitionTW.Core;

namespace PartitionTW.Tests;

public class WorkerProtocolTests
{
    private const ulong G = PartitionRules.GiB, M = PartitionRules.MiB;
    private const string Nonce = "0123456789abcdef0123456789abcdef";
    private const string Pipe = "PartitionTW-fedcba9876543210fedcba9876543210";

    private static WorkerRequest Valid(WorkerTask task) => task switch
    {
        WorkerTask.Probe => new(1, "probe", "zh-TW", Nonce),
        WorkerTask.Execute => new(1, "execute", "zh-TW", Nonce, new(0, Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "disk-0"),
            new(1, G, 100 * G), new("create", 10 * G, 0, "NTFS", "Data", "D")),
        WorkerTask.Repair => new(1, "repair", "en", Nonce, new(0), new(2, 101 * G, 50 * G)),
        WorkerTask.ScheduleChkdsk => new(1, "schedule-chkdsk", "en", Nonce, new(0), new(2, 101 * G, 50 * G)),
        WorkerTask.Resume => new(1, "resume", "zh-TW", Nonce, Mode: "continue"),
        WorkerTask.Abandon => new(1, "abandon", "zh-TW", Nonce),
        _ => new(1, "retry-winre", "zh-TW", Nonce)
    };

    private static string[] Args(WorkerTask task, WorkerRequest? request = null, string? pipe = null, string parent = "4242") =>
        ["--v", "1", "--task", WorkerTasks.Name(task), "--request", WorkerProtocol.EncodeRequest(request ?? Valid(task)), "--result-pipe", pipe ?? Pipe, "--parent", parent];

    public static IEnumerable<object[]> AllTasks() => Enum.GetValues<WorkerTask>().Select(x => new object[] { x });

    [Theory, MemberData(nameof(AllTasks))]
    public void EveryTaskParsesFromItsCommandLine(WorkerTask task)
    {
        var line = WorkerProtocol.TryParse(Args(task), out var error);
        Assert.True(line is not null, error);
        Assert.Equal(task, line!.Task);
        Assert.Equal(Pipe, line.ResultPipe);
        Assert.Equal(4242, line.Parent);
        Assert.Equal(Valid(task).Nonce, line.Request.Nonce);
        Assert.True(WorkerTasks.TryParse(WorkerTasks.Name(task), out var back) && back == task);
    }

    [Fact]
    public void OnlyProbeIsReadOnly()
    {
        Assert.False(WorkerTasks.Writes(WorkerTask.Probe));
        Assert.All(Enum.GetValues<WorkerTask>().Where(x => x != WorkerTask.Probe), x => Assert.True(WorkerTasks.Writes(x)));
    }

    [Fact]
    public void ArgumentOrderDoesNotMatter()
    {
        var a = Args(WorkerTask.Abandon);
        string[] reordered = [a[8], a[9], a[4], a[5], a[0], a[1], a[6], a[7], a[2], a[3]];
        Assert.NotNull(WorkerProtocol.TryParse(reordered, out _));
    }

    public static IEnumerable<object[]> BadCommandLines()
    {
        var a = Args(WorkerTask.Probe);
        yield return [Array.Empty<string>(), "參數數量不符"];
        yield return [a[..8], "參數數量不符"];
        yield return [(string[])[.. a, "--resume", "x"], "參數數量不符"];
        yield return [(string[])[.. a[..8], "--resume", "4242"], "不支援的參數"];
        yield return [(string[])[.. a[..8], "--v", "1"], "參數重複"];
        yield return [(string[])[.. a[..8], "--PARENT", "1"], "不支援的參數"];
        yield return [(string[])[.. a[..8], "/parent", "1"], "不支援的參數"];
        yield return [(string[])["--v", "2", .. a[2..]], "協議版本不符"];
        yield return [(string[])["--v", "01", .. a[2..]], "協議版本不符"];
        yield return [Args(WorkerTask.Probe) is var t1 ? (string[])[.. t1[..2], "--task", "format-all", .. t1[4..]] : [], "不支援的工作"];
        yield return [Args(WorkerTask.Probe) is var t2 ? (string[])[.. t2[..2], "--task", "Probe", .. t2[4..]] : [], "不支援的工作"];
        yield return [Args(WorkerTask.Probe, pipe: "PartitionTW-short"), "回傳管道名稱不符"];
        yield return [Args(WorkerTask.Probe, pipe: "PartitionTW-FEDCBA9876543210FEDCBA9876543210"), "回傳管道名稱不符"];
        yield return [Args(WorkerTask.Probe, pipe: @"\\.\pipe\PartitionTW-fedcba9876543210fedcba9876543210"), "回傳管道名稱不符"];
        yield return [Args(WorkerTask.Probe, pipe: "Other-fedcba9876543210fedcba9876543210"), "回傳管道名稱不符"];
        yield return [Args(WorkerTask.Probe, parent: "0"), "父程序編號不符"];
        yield return [Args(WorkerTask.Probe, parent: "-1"), "父程序編號不符"];
        yield return [Args(WorkerTask.Probe, parent: "0042"), "父程序編號不符"];
        yield return [Args(WorkerTask.Probe, parent: "99999999999"), "父程序編號不符"];
        yield return [Args(WorkerTask.Probe, parent: "12a"), "父程序編號不符"];
        yield return [(string[])[.. a[..4], "--request", "", .. a[6..]], "請求編碼不符"];
        yield return [(string[])[.. a[..4], "--request", "abc+/=", .. a[6..]], "請求編碼不符"];
        yield return [(string[])[.. a[..4], "--request", "A", .. a[6..]], "請求編碼不符"];
        yield return [(string[])[.. a[..4], "--request", new string('A', 12000), .. a[6..]], "請求編碼不符"];
        yield return [(string[])[.. a[..4], "--request", "bm90IGpzb24", .. a[6..]], "請求格式不符"];
    }

    [Theory, MemberData(nameof(BadCommandLines))]
    public void BadCommandLinesAreRejected(string[] args, string expected)
    {
        Assert.Null(WorkerProtocol.TryParse(args, out var error));
        Assert.Equal(expected, error);
    }

    [Fact]
    public void TaskOnCommandLineMustMatchRequest()
    {
        var args = Args(WorkerTask.Abandon, Valid(WorkerTask.RetryWinRe));
        Assert.Null(WorkerProtocol.TryParse(args, out var error));
        Assert.Equal("請求工作與命令列不符", error);
    }

    [Fact]
    public void RequestOverEightKibIsRejected()
    {
        var json = Encoding.UTF8.GetBytes("{\"v\":1,\"task\":\"probe\",\"lang\":\"en\",\"nonce\":\"" + Nonce + "\",\"mode\":\"" + new string('x', 8300) + "\"}");
        var encoded = Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string[] args = ["--v", "1", "--task", "probe", "--request", encoded, "--result-pipe", Pipe, "--parent", "1"];
        Assert.Null(WorkerProtocol.TryParse(args, out var error));
        Assert.True(error is "請求過大" or "請求編碼不符", error);
    }

    [Theory]
    [InlineData("{\"v\":1,\"task\":\"probe\",\"lang\":\"en\",\"nonce\":\"" + Nonce + "\",\"resume\":true}")]
    [InlineData("{\"v\":1,\"task\":\"probe\",\"lang\":\"en\"}")]
    [InlineData("{\"v\":\"1\",\"task\":\"probe\",\"lang\":\"en\",\"nonce\":\"" + Nonce + "\"}")]
    [InlineData("{\"v\":1,\"task\":\"probe\",\"lang\":null,\"nonce\":\"" + Nonce + "\"}")]
    [InlineData("[1]")]
    [InlineData("null")]
    public void RequestJsonIsReadStrictly(string json)
    {
        Assert.Null(WorkerProtocol.ParseRequest(Encoding.UTF8.GetBytes(json), WorkerTask.Probe, out var error));
        Assert.NotEmpty(error);
    }

    public static IEnumerable<object[]> BadRequests()
    {
        var execute = Valid(WorkerTask.Execute);
        var p = execute.Params!;
        yield return [WorkerTask.Probe, Valid(WorkerTask.Probe) with { V = 2 }, "協議版本不符"];
        yield return [WorkerTask.Probe, Valid(WorkerTask.Probe) with { Lang = "fr" }, "語言不符"];
        yield return [WorkerTask.Probe, Valid(WorkerTask.Probe) with { Nonce = "1234" }, "請求編號不符"];
        yield return [WorkerTask.Probe, Valid(WorkerTask.Probe) with { Nonce = Nonce.ToUpperInvariant() }, "請求編號不符"];
        yield return [WorkerTask.Probe, Valid(WorkerTask.Probe) with { Target = new(1, G, G) }, "掃描不接受操作內容"];
        yield return [WorkerTask.Probe, Valid(WorkerTask.Probe) with { Mode = "continue" }, "續做方式不符"];
        yield return [WorkerTask.Execute, execute with { Disk = new(-1) }, "磁碟錨點不符"];
        yield return [WorkerTask.Execute, execute with { Disk = new(0, Guid.Empty) }, "磁碟錨點不符"];
        yield return [WorkerTask.Execute, execute with { Disk = new(0, null, "a\nb") }, "磁碟錨點不符"];
        yield return [WorkerTask.Execute, execute with { Target = new(0, G, G) }, "分割區錨點不符"];
        yield return [WorkerTask.Execute, execute with { Target = new(1, G, 0) }, "分割區錨點不符"];
        yield return [WorkerTask.Execute, execute with { Params = p with { Kind = "wipe" } }, "操作種類不符"];
        yield return [WorkerTask.Execute, execute with { Params = p with { Bytes = 10 * G + 512 } }, "大小必須以 1 MiB 對齊"];
        yield return [WorkerTask.Execute, execute with { Params = p with { Offset = M + 1 } }, "大小必須以 1 MiB 對齊"];
        yield return [WorkerTask.Execute, execute with { Params = p with { FileSystem = "FAT32" } }, "檔案系統不符"];
        yield return [WorkerTask.Execute, execute with { Params = p with { Letter = "d" } }, "磁碟代號不符"];
        yield return [WorkerTask.Execute, execute with { Params = p with { Letter = "DE" } }, "磁碟代號不符"];
        yield return [WorkerTask.Execute, execute with { Params = p with { Label = "bad\"label" } }, "標籤不符"];
        yield return [WorkerTask.Execute, execute with { Params = p with { Letter = null } }, "新槽設定不完整"];
        yield return [WorkerTask.Execute, execute with { Params = p with { Kind = "expand", Bytes = 0 } }, "大小必須以 1 MiB 對齊"];
        yield return [WorkerTask.Execute, execute with { Disk = null }, "執行請求不完整"];
        yield return [WorkerTask.Execute, execute with { Params = null }, "執行請求不完整"];
        yield return [WorkerTask.Execute, execute with { Merge = new(1, [4 * M]) }, "執行請求不完整"];
        yield return [WorkerTask.Execute, execute with { Target = null }, "執行請求不完整"];
        yield return [WorkerTask.Execute, execute with { Params = p with { Kind = "format" }, Target = null }, "執行請求不完整"];
        yield return [WorkerTask.Execute, execute with { Params = null, Merge = new(1, []) }, "合併選取不符"];
        yield return [WorkerTask.Execute, execute with { Params = null, Merge = new(1, [4 * M, 4 * M]) }, "合併選取不符"];
        yield return [WorkerTask.Execute, execute with { Params = null, Merge = new(1, [4 * M + 1]) }, "合併選取不符"];
        yield return [WorkerTask.Execute, execute with { Params = null, Merge = new(0, [4 * M]) }, "合併選取不符"];
        yield return [WorkerTask.Repair, Valid(WorkerTask.Repair) with { Target = null }, "修復請求不完整"];
        yield return [WorkerTask.Repair, Valid(WorkerTask.Repair) with { Params = p }, "修復請求不完整"];
        yield return [WorkerTask.ScheduleChkdsk, Valid(WorkerTask.ScheduleChkdsk) with { Disk = null }, "修復請求不完整"];
        yield return [WorkerTask.Resume, Valid(WorkerTask.Resume) with { Mode = "force" }, "續做方式不符"];
        yield return [WorkerTask.Resume, Valid(WorkerTask.Resume) with { Params = p }, "續做類工作不接受新的操作內容"];
        yield return [WorkerTask.Abandon, Valid(WorkerTask.Abandon) with { Mode = "continue" }, "續做方式不符"];
        yield return [WorkerTask.Abandon, Valid(WorkerTask.Abandon) with { Merge = new(1, [4 * M]) }, "續做類工作不接受新的操作內容"];
        yield return [WorkerTask.RetryWinRe, Valid(WorkerTask.RetryWinRe) with { Params = p }, "續做類工作不接受新的操作內容"];
    }

    [Theory, MemberData(nameof(BadRequests))]
    public void RequestRulesPerTask(WorkerTask task, WorkerRequest request, string expected) =>
        Assert.Equal(expected, WorkerProtocol.Validate(request, task));

    [Theory]
    [InlineData("create", Operation.Create, false)]
    [InlineData("expand", Operation.Expand, false)]
    [InlineData("recovery-rebuild", Operation.Expand, true)]
    [InlineData("format", Operation.Format, false)]
    [InlineData("delete", Operation.Delete, false)]
    public void OperationKindsMapToCoreRequests(string kind, Operation expected, bool rebuild)
    {
        var request = Valid(WorkerTask.Execute) with { Params = new(kind, kind is "format" or "delete" ? 0 : 10 * G, 0, "exFAT", "Data", "E") };
        Assert.Null(WorkerProtocol.Validate(request, WorkerTask.Execute));
        var op = WorkerProtocol.ToOperation(request);
        Assert.Equal(expected, op.Kind);
        Assert.Equal(rebuild, op.RebuildRecovery);
        Assert.Equal(FileSystemKind.ExFat, op.FileSystem);
        Assert.Equal('E', op.Letter);
        Assert.Equal(1, op.SourcePartition);
    }

    [Fact]
    public void ResumeAcceptsRestoreOriginal() =>
        Assert.Null(WorkerProtocol.Validate(Valid(WorkerTask.Resume) with { Mode = "restore-original" }, WorkerTask.Resume));

    [Fact]
    public void EncodedRequestIsUrlSafeAndRoundTrips()
    {
        var request = Valid(WorkerTask.Execute);
        var encoded = WorkerProtocol.EncodeRequest(request);
        Assert.Matches("^[A-Za-z0-9_-]+$", encoded);
        var line = WorkerProtocol.TryParse(Args(WorkerTask.Execute, request), out var error);
        Assert.True(line is not null, error);
        Assert.Equal(request.Disk, line!.Request.Disk);
        Assert.Equal(request.Target, line.Request.Target);
        Assert.Equal(request.Params, line.Request.Params);
    }

    [Fact]
    public void ResultRoundTripsAndRejectsGarbage()
    {
        var result = new WorkerResult(1, Nonce, (int)WorkerExit.PendingSaved, MergeFailure.PausedOnBattery, "已安全暫停。",
            Pending: new(PendingSummary.Merge, 2, 4, "Move", 0, MergeFailure.PausedOnBattery, DateTimeOffset.UnixEpoch));
        var bytes = WorkerProtocol.SerializeResult(result);
        Assert.DoesNotContain((byte)'\n', bytes);
        var back = WorkerProtocol.ParseResult(bytes);
        Assert.Equal(result.Nonce, back!.Nonce);
        Assert.Equal(result.Pending, back.Pending);
        Assert.Null(WorkerProtocol.ParseResult("{"u8));
    }

    [Theory]
    [InlineData(true, false, WorkerExit.Success)]
    [InlineData(false, true, WorkerExit.PendingSaved)]
    [InlineData(false, false, WorkerExit.SafeStop)]
    public void RunResultsMapToExitCodes(bool succeeded, bool incomplete, WorkerExit expected) =>
        Assert.Equal(expected, WorkerProtocol.ExitFor(new(succeeded, "", new([], []), Incomplete: incomplete)));

    [Fact]
    public void ExitCodesAreFixed()
    {
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], Enum.GetValues<WorkerExit>().Select(x => (int)x));
        Assert.Equal(@"Global\PartitionTW.Elevated", WorkerProtocol.MutexName);
        Assert.Equal(["--v", "--task", "--request", "--result-pipe", "--parent"], WorkerProtocol.Arguments);
        Assert.DoesNotContain("--resume", WorkerProtocol.Arguments);
        Assert.Equal(7, WorkerTasks.All.Count);
    }

    [Theory]
    [InlineData("PartitionTW-00000000000000000000000000000000", true)]
    [InlineData("PartitionTW-0000000000000000000000000000000g", false)]
    [InlineData("PartitionTW-000000000000000000000000000000000", false)]
    [InlineData(null, false)]
    public void PipeNamesAreExact(string? name, bool ok) => Assert.Equal(ok, WorkerProtocol.IsPipeName(name));
}

public class WorkerPlannerTests
{
    private const ulong G = PartitionRules.GiB;
    private static readonly Guid DiskId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static PartitionInfo Part(int number, ulong offset, ulong size, char? letter) =>
        new(0, number, offset, size, letter, "NTFS", "Data", size / 2, "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7", 0,
            false, number == 1, false, false, false, false, false, false, false, false, size / 4, 450 * G);
    private static StorageSnapshot Live() => new([new(0, 500 * G, PartitionStyle.Gpt, "NVMe", false, false, false, false, false, Identity: "disk-0", Model: "Test SSD")],
        [Part(1, G, 100 * G, 'C'), Part(2, 101 * G, 50 * G, 'E') with { IsBoot = false }]);
    private static WorkerRequest Request(DiskAnchor disk, PartitionAnchor target, string kind = "format") =>
        new(1, "execute", "zh-TW", "0123456789abcdef0123456789abcdef", disk, target, new(kind, 0, 0, "NTFS", "Data", null));

    public static IEnumerable<object[]> Mismatches()
    {
        yield return [new DiskAnchor(1), new PartitionAnchor(2, 101 * G, 50 * G)];
        yield return [new DiskAnchor(0, null, "other-disk"), new PartitionAnchor(2, 101 * G, 50 * G)];
        yield return [new DiskAnchor(0, Guid.NewGuid()), new PartitionAnchor(2, 101 * G, 50 * G)];
        yield return [new DiskAnchor(0), new PartitionAnchor(3, 101 * G, 50 * G)];
        yield return [new DiskAnchor(0), new PartitionAnchor(2, 102 * G, 50 * G)];
        yield return [new DiskAnchor(0), new PartitionAnchor(2, 101 * G, 49 * G)];
    }

    [Theory, MemberData(nameof(Mismatches))]
    public void AnchorsThatDoNotMatchTheLiveDiskAreRefused(DiskAnchor disk, PartitionAnchor target)
    {
        Assert.Equal(WorkerPlanner.LayoutChanged, WorkerPlanner.CheckAnchors(Request(disk, target), Live(), DiskId));
        Assert.Null(WorkerPlanner.Plan(Request(disk, target), WorkerTask.Execute, Live(), DiskId, 'C', out var reason));
        Assert.Equal(WorkerPlanner.LayoutChanged, reason);
    }

    [Fact]
    public void ProbeErrorOnTheDiskIsALayoutChange()
    {
        var live = Live() with { Disks = [Live().Disks[0] with { ProbeError = "timeout" }] };
        Assert.Equal(WorkerPlanner.LayoutChanged, WorkerPlanner.CheckAnchors(Request(new(0), new(2, 101 * G, 50 * G)), live, DiskId));
    }

    [Fact]
    public void MatchingAnchorsProduceDestructiveFormatConfirmation()
    {
        var request = Request(new(0, DiskId, "DISK-0"), new(2, 101 * G, 50 * G));
        var plan = WorkerPlanner.Plan(request, WorkerTask.Execute, Live(), DiskId, 'C', out var reason);
        Assert.True(plan is not null, reason);
        Assert.Equal(Operation.Format, plan!.Operation!.Kind);
        Assert.True(plan.Confirmation.Destructive);
        Assert.Contains(plan.Confirmation.Facts, x => x.Key.StartsWith("實體磁碟", StringComparison.Ordinal));
        Assert.All(plan.Confirmation.Facts.Concat(plan.Confirmation.Details).Append(plan.Confirmation.Instruction),
            line => Assert.False(string.IsNullOrWhiteSpace(line.Format(x => x))));
    }

    [Fact]
    public void InvalidRequestIsRefusedBeforeLookingAtTheDisk()
    {
        var request = Request(new(0), new(2, 101 * G, 50 * G)) with { Nonce = "bad" };
        Assert.Null(WorkerPlanner.Plan(request, WorkerTask.Execute, Live(), DiskId, 'C', out var reason));
        Assert.Equal("請求編號不符", reason);
    }

    [Fact]
    public void TextLinesFormatWithTranslation()
    {
        var line = new TextLine("分割區 #{0}", 3);
        Assert.Equal("Partition #3", line.Format(x => x == "分割區 #{0}" ? "Partition #{0}" : x));
    }
}
