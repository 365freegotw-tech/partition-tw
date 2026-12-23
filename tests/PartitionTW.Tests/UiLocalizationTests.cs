using System.Text.RegularExpressions;
using PartitionTW.App;
using PartitionTW.Core;

namespace PartitionTW.Tests;

// 825-r4 UI review: internal stage codes and "WinRE: …" status codes were shown to Traditional Chinese
// users, and a fenced Basic Data volume was labelled "system / recovery" on the disk bar.
// All tests that switch L.English live in this one class, so xUnit never runs them in parallel.
public sealed class UiLocalizationTests : IDisposable
{
    private const ulong G = PartitionRules.GiB;
    private const string DataGpt = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7";
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.FromHours(8));

    public UiLocalizationTests() => L.English = false;
    public void Dispose() => L.English = false;

    public static TheoryData<string, string> AllStages()
    {
        var data = new TheoryData<string, string>();
        foreach (var kind in Enum.GetNames<MergeStepKind>().Append("Finished")) data.Add(PendingSummary.Merge, kind);
        foreach (var stage in StateValidation.CreateStages) data.Add(PendingSummary.Create, stage);
        foreach (var stage in StateValidation.RecoveryStages) data.Add(PendingSummary.Recovery, stage);
        return data;
    }

    private static string Confirmation(WorkerTask task, string kind, string stage) =>
        string.Join("\n", WorkerPlanner.Pending(task, new PendingSummary(kind, 2, 4, stage, 0, null, Now), null).Facts.Select(x => x.Format(L.T)));

    [Theory, MemberData(nameof(AllStages))]
    public void EveryStageHasAReadableNameInBothLanguages(string kind, string stage)
    {
        var name = PendingSummary.StageName(kind, stage);
        Assert.NotEqual("未知階段", name);
        Assert.Matches(@"[\u4e00-\u9fff]", name);
        // Only product names may stay in Latin script.
        Assert.Empty(Regex.Replace(name, @"Windows|winre\.wim|[^A-Za-z]", ""));
        Assert.DoesNotContain(stage, name, StringComparison.Ordinal);

        foreach (var task in new[] { WorkerTask.Resume, WorkerTask.Abandon, WorkerTask.RetryWinRe })
        {
            var zh = Confirmation(task, kind, stage);
            Assert.Contains($"（{name}）", zh);
            Assert.DoesNotContain($"（{stage}）", zh);
            Assert.DoesNotMatch(@"（[A-Za-z]+）", zh);
        }

        L.English = true;
        var en = L.T(name);
        Assert.NotEqual(name, en);
        Assert.DoesNotMatch(@"[\u4e00-\u9fff]", en);
        var english = Confirmation(WorkerTask.Resume, kind, stage);
        Assert.Contains($"({en})", english);
        Assert.DoesNotContain($"({stage})", english);
        Assert.DoesNotMatch(@"[\u4e00-\u9fff]", english);
    }

    [Fact] public void ResumeDialogFromTheVmScreenshotShowsMovePartitionNotMove()
    {
        var zh = Confirmation(WorkerTask.Resume, PendingSummary.Merge, "Move");
        Assert.Contains("未完成的操作：合併未配置空間，步驟 2／4（搬移分割區）", zh);
        Assert.DoesNotContain("（Move）", zh);
        Assert.DoesNotContain("（RebuildRecovery）", Confirmation(WorkerTask.Resume, PendingSummary.Merge, "RebuildRecovery"));
        Assert.Contains("（重建復原分割區）", Confirmation(WorkerTask.Resume, PendingSummary.Merge, "RebuildRecovery"));
        Assert.Contains("（刪除舊復原分割區）", Confirmation(WorkerTask.Resume, PendingSummary.Merge, "DeleteRecovery"));
        Assert.Contains("（擴大分割區）", Confirmation(WorkerTask.Resume, PendingSummary.Merge, "Expand"));
        L.English = true;
        Assert.Contains("Unfinished operation: Merge unallocated space, step 2 of 4 (Moving partition)", Confirmation(WorkerTask.Resume, PendingSummary.Merge, "Move"));
    }

    [Fact] public void UnknownStageCodesAreNeverShownRaw()
    {
        Assert.Equal("未知階段", PendingSummary.StageName(PendingSummary.Merge, "SomethingNew"));
        Assert.Equal("未知階段", PendingSummary.StageName(PendingSummary.Unknown, ""));
        Assert.DoesNotContain("SomethingNew", Confirmation(WorkerTask.Resume, PendingSummary.Merge, "SomethingNew"));
    }

    [Fact] public void RecoveryStopMessageUsesTheStageName()
    {
        var source = File.ReadAllText(Path.Combine(Root(), "src", "PartitionTW.Core", "RecoveryRebuildRunner.cs"));
        Assert.Contains("復原分割區重建停在 {PendingSummary.StageName(PendingSummary.Recovery, pending.Stage)}：", source);
        Assert.DoesNotContain("重建停在 {pending.Stage}", source);
    }

    [Theory]
    [InlineData("WinRE: Enabled", "Windows 復原環境：已啟用")]
    [InlineData("WinRE: Disabled", "Windows 復原環境：已停用")]
    [InlineData("WinRE: Unknown", "Windows 復原環境：狀態未知")]
    public void WinReStatusIsLocalizedInChineseAndKeptInEnglish(string code, string zh)
    {
        Assert.Equal(zh, L.T(code));
        // Exact status line from win10-msix-hardoff-failed.png.
        var mismatch = "新復原分割區上的 winre.wim 雜湊不符，未啟用。 " + code;
        Assert.Equal("新復原分割區上的 winre.wim 雜湊不符，未啟用。 " + zh, L.T(mismatch));
        Assert.DoesNotContain("WinRE:", L.T(mismatch));
        Assert.Equal("合併完成；搬移槽大小與資料已讀回確認。 " + zh, L.T("合併完成；搬移槽大小與資料已讀回確認。 " + code));
        var stopped = $"復原分割區重建停在 刪除舊復原分割區：x。可選擇繼續或重新啟用復原環境；{code}。";
        Assert.Equal($"復原分割區重建停在 刪除舊復原分割區：x。可選擇繼續或重新啟用復原環境；{zh}。", L.T(stopped));

        L.English = true;
        Assert.Equal(code, L.T(code));
        Assert.Equal("The SHA-256 of winre.wim on the new recovery partition does not match; WinRE was not enabled there. " + code, L.T(mismatch));
        Assert.Equal("Merge complete; the moved drive's size and data were checked. " + code, L.T("合併完成；搬移槽大小與資料已讀回確認。 " + code));
        var english = L.T(stopped);
        Assert.EndsWith(" " + code, english);
        Assert.DoesNotMatch(@"[\u4e00-\u9fff]", english);
    }

    [Fact] public void WinReFinalizerStillProducesTheCodesTheUiLocalizes()
    {
        var source = File.ReadAllText(Path.Combine(Root(), "src", "PartitionTW.Core", "WinReFinalizer.cs"));
        foreach (var code in new[] { "\"WinRE: Enabled\"", "\"WinRE: Disabled\"", "\"WinRE: Unknown\"" }) Assert.Contains(code, source);
        Assert.Contains("lines.Select(L.T)", File.ReadAllText(Path.Combine(Root(), "src", "PartitionTW.App", "MainWindow.xaml.cs")));
    }

    private static PartitionInfo Part(int number, ulong offset, ulong size, char? letter, string gpt = DataGpt) =>
        new(0, number, offset, size, letter, "NTFS", "Data", 0, gpt, 0, false, false, false, false,
            false, false, false, false, false, false, 0, 0);
    private static StorageSnapshot Snap(params PartitionInfo[] parts) =>
        new([new DiskInfo(0, 80 * G, PartitionStyle.Gpt, "SATA", false, false, false, false, false)], parts);

    // win10-hardoff-pending.png: D fenced as Hidden + NoDefaultDriveLetter while it is moved.
    private static PartitionInfo Fenced() => Part(5, 60 * G, 16 * G, null) with
        { IsHidden = true, NoDefaultDriveLetter = true, GptAttributes = 0xC000000000000000 };

    [Fact] public void FencedBasicDataVolumeIsLabelledHiddenDataButStaysProtected()
    {
        var fenced = Fenced();
        var segment = PartitionRules.Layout(Snap(Part(3, G, 58 * G, 'C'), fenced), 0, systemDrive: 'C').Single(x => x.Offset == fenced.Offset);
        Assert.Equal("隱藏資料槽", segment.Name);
        Assert.True(segment.IsProtected);
        Assert.True(PartitionRules.IsProtected(fenced, 'C'));
        Assert.True(PartitionRules.IsProtectedForDestruction(fenced, 'C'));
        foreach (var kind in Enum.GetValues<Operation>()) Assert.False(PartitionRules.CanSelect(fenced, kind, 'C'));
        Assert.All(PartitionRules.Targets(Snap(fenced), Operation.Expand, 'C'), x => Assert.False(x.IsSelectable));
        // Each attribute alone is still a hidden data volume, still protected.
        foreach (var single in new[] { fenced with { NoDefaultDriveLetter = false }, fenced with { IsHidden = false } })
        {
            Assert.True(PartitionRules.IsProtected(single, 'C'));
            Assert.Equal("隱藏資料槽", PartitionRules.ProtectedSegmentName(single, 'C'));
        }
        L.English = true;
        Assert.Equal("Hidden data volume", L.T(segment.Name));
    }

    public static TheoryData<string> RealSystemPartitions() => new()
    {
        "efi", "msr", "recovery", "oem", "system", "system-reserved-label", "platform-required", "bios-boot", "unknown-type", "probe-error"
    };

    [Theory, MemberData(nameof(RealSystemPartitions))]
    public void RealSystemOrRecoveryPartitionsKeepTheSystemLabel(string kind)
    {
        var basic = Part(2, 59 * G, G, null) with { IsHidden = true, NoDefaultDriveLetter = true };
        var p = kind switch
        {
            "efi" => basic with { GptType = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b" },
            "msr" => basic with { GptType = "e3c9e316-0b5c-4db8-817d-f92df00215ae" },
            "recovery" => basic with { GptType = "de94bba4-06d1-4d40-a16a-bfd50179d6ac" },
            "oem" => basic with { IsOem = true },
            "system" => basic with { IsSystem = true },
            "system-reserved-label" => basic with { Label = "System Reserved" },
            "platform-required" => basic with { GptAttributes = 0x8000000000000001 },
            "bios-boot" => basic with { GptType = "21686148-6449-6e6f-744e-656564454649" },
            "unknown-type" => basic with { GptType = "0fc63daf-8483-4772-8e79-3d69d8477de4" },
            _ => basic with { ProbeError = "x" }
        };
        Assert.True(PartitionRules.IsProtected(p, 'C'));
        Assert.Equal("系統／復原", PartitionRules.Layout(Snap(Part(3, G, 58 * G, 'C'), p), 0, systemDrive: 'C').Single(x => x.Offset == p.Offset).Name);
    }

    [Fact] public void LetteredAndUnprotectedPartitionsAreUnchanged()
    {
        var layout = PartitionRules.Layout(Snap(Part(3, G, 58 * G, 'C'), Part(4, 59 * G, G, null), Part(5, 60 * G, 16 * G, 'D') with { IsHidden = true }), 0, systemDrive: 'C');
        Assert.Equal(["C", "#4", "D"], layout.Where(x => !x.IsFree).Select(x => x.Name).ToArray());
    }

    private static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "PartitionTW.slnx"))) d = d.Parent;
        return d!.FullName;
    }
}
