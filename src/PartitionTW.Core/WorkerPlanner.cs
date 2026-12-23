using System.Globalization;

namespace PartitionTW.Core;

// One line of worker-generated text: Key is a fixed format string (translated by the caller), Args are
// facts the worker read itself. No free text from the requesting process is ever shown, except an
// already validated volume label, which is quoted.
public sealed record TextLine(string Key, params object[] Args)
{
    public string Format(Func<string, string> translate) =>
        Args.Length == 0 ? translate(Key) : string.Format(CultureInfo.CurrentCulture, translate(Key), Args.Select(x => x is TextLine line ? line.Format(translate) : x).ToArray());
}

public sealed record ConfirmationText(TextLine Instruction, IReadOnlyList<TextLine> Facts, IReadOnlyList<TextLine> Details, bool Destructive);

// OtherWindowsShown: the dialog told the user that the source volume holds another Windows installation.
public sealed record WorkerPlan(WorkerTask Task, OperationRequest? Operation, MergePlan? Merge, char? RepairLetter, ConfirmationText Confirmation, bool OtherWindowsShown = false);

// Worker-side re-check (§4.5 step 4): the request is matched against what the worker read from the
// disk, every rule and the plan are computed again, and the confirmation text uses only those facts.
public static class WorkerPlanner
{
    public const string LayoutChanged = "磁碟配置已變更，請回主程式重新掃描。";
    public const string Title = "PartitionTW 系統管理員確認";

    public static string? CheckAnchors(WorkerRequest request, StorageSnapshot live, Guid? liveGptDiskId)
    {
        if (request.Disk is not { } anchor) return null;
        var disk = live.Disks.SingleOrDefault(x => x.Number == anchor.Number);
        if (disk is null || disk.ProbeError is not null) return LayoutChanged;
        if (anchor.Identity is not null && !string.Equals(anchor.Identity, disk.Identity, StringComparison.OrdinalIgnoreCase)) return LayoutChanged;
        if (anchor.GptDiskId is { } id && id != liveGptDiskId) return LayoutChanged;
        if (request.Target is { } target)
        {
            var part = live.Partitions.SingleOrDefault(x => x.DiskNumber == anchor.Number && x.Number == target.Number);
            if (part is null || part.Offset != target.Offset || part.Size != target.Size || part.ProbeError is not null ||
                target.PartitionGuid is { } guid && guid != part.PartitionGuid) return LayoutChanged;
        }
        return null;
    }

    public static WorkerPlan? Plan(WorkerRequest request, WorkerTask task, StorageSnapshot live, Guid? liveGptDiskId, char? systemDrive, out string reason)
    {
        reason = WorkerProtocol.Validate(request, task) ?? CheckAnchors(request, live, liveGptDiskId) ?? "";
        if (reason.Length > 0) return null;
        var disk = live.Disks.Single(x => x.Number == request.Disk!.Number);
        var facts = new List<TextLine> { DiskLine(disk) };
        switch (task)
        {
            case WorkerTask.Execute when request.Merge is { } merge:
            {
                var result = MergePlanner.Plan(live, disk.Number, merge.TargetPartition, merge.SelectedFreeOffsets.ToArray(), systemDrive);
                if (!result.Allowed) { reason = result.Reason; return null; }
                var plan = result.Plan!;
                var target = live.Partitions.Single(x => x.DiskNumber == disk.Number && x.Number == plan.TargetPartition);
                facts.Add(PartitionLine(target));
                facts.Add(new("執行後：#{0} 大小 {1}", target.Number, Size(target.Size + plan.AddedBytes)));
                var details = new List<TextLine>();
                foreach (var step in plan.Steps)
                {
                    var part = live.Partitions.SingleOrDefault(x => x.DiskNumber == disk.Number && x.Number == step.Partition);
                    details.Add(step.Kind switch
                    {
                        MergeStepKind.DeleteRecovery => new("停用 WinRE，備存 winre.wim 並刪除復原分割區 #{0}", step.Partition),
                        MergeStepKind.Move => new("搬移 #{0} {1}：起點 {2} MiB → {3} MiB（{4}）", step.Partition, Letter(part), step.SourceOffset / PartitionRules.MiB,
                            step.DestinationOffset / PartitionRules.MiB, Size(step.Size)),
                        MergeStepKind.RebuildRecovery => new("在起點 {0} MiB 重建 {1} 復原分割區並重新啟用 WinRE", step.DestinationOffset / PartitionRules.MiB, Size(step.Size)),
                        _ => new("擴大 #{0} 到 {1}", step.Partition, Size(step.Size))
                    });
                }
                var moved = plan.Steps.Where(x => x.Kind == MergeStepKind.Move).Aggregate(0UL, (sum, x) => sum + x.Size);
                facts.Add(new("預估搬移量：{0}", Size(moved)));
                if (plan.Steps.Any(x => x.Kind == MergeStepKind.DeleteRecovery)) facts.Add(new("會停用並重建 Windows 復原環境（WinRE）。"));
                return new(task, null, plan, null, new(new("將合併未配置空間到磁碟 {0} 的 {1}，增加 {2}", disk.Number, Letter(target), Size(plan.AddedBytes)),
                    facts, details, false));
            }
            case WorkerTask.Execute:
            {
                var operation = WorkerProtocol.ToOperation(request);
                var source = live.Partitions.SingleOrDefault(x => x.DiskNumber == disk.Number && x.Number == operation.SourcePartition);
                if (source is not null) facts.Add(PartitionLine(source));
                var other = source is { OtherWindows: true } && !PartitionRules.IsWindows(source, systemDrive);
                if (other) facts.Add(new("注意：{0} 裝有另一個 Windows，請先進入該系統完整關機。", Letter(source)));
                if (operation.RebuildRecovery)
                {
                    if (!RecoveryRebuild.TryGeometry(live, operation, systemDrive, out var recoveryPlan, out reason)) return null;
                    facts.Add(new("執行後：#{0} 大小 {1}", source!.Number, Size(source.Size + operation.Bytes)));
                    facts.Add(new("會停用並重建 Windows 復原環境（WinRE）。"));
                    return new(task, recoveryPlan!.Request, null, null, new(new("將擴大磁碟 {0} 的 {1} {2}，並在右側重建復原分割區", disk.Number, Letter(source), Size(operation.Bytes)),
                        facts, [new("新復原分割區：起點 {0} MiB，大小 {1}", recoveryPlan.NewRecoveryOffset / PartitionRules.MiB, Size(recoveryPlan.NewRecoverySize))], false), other);
                }
                var check = PartitionRules.Check(live, operation, systemDrive);
                if (!check.Allowed) { reason = check.Reason; return null; }
                switch (operation.Kind)
                {
                    case Operation.Create:
                        var label = operation.Label.Length == 0 ? new TextLine("（無標籤）") : new TextLine("「{0}」", operation.Label);
                        if (source is not null) facts.Add(new("執行後：#{0} 大小 {1}", source.Number, Size(source.Size - operation.Bytes)));
                        facts.Add(new("新槽：起點 {0} MiB，大小 {1}，{2}，標籤 {3}", check.TargetOffset / PartitionRules.MiB, Size(operation.Bytes),
                            operation.FileSystem == FileSystemKind.Ntfs ? "NTFS" : "exFAT", label));
                        return new(task, operation, null, null, source is null
                            ? new(new("將在磁碟 {0} 的未配置空間建立 {1} 新槽 {2}", disk.Number, Size(operation.Bytes), operation.Letter!.Value), facts, [], false)
                            : new(new("將壓縮磁碟 {0} 的 {1}，並建立 {2} 新槽 {3}", disk.Number, Letter(source), Size(operation.Bytes), operation.Letter!.Value), facts, [], false), other);
                    case Operation.Expand:
                        facts.Add(new("執行後：#{0} 大小 {1}", source!.Number, Size(source.Size + operation.Bytes)));
                        return new(task, operation, null, null, new(new("將擴大磁碟 {0} 的 {1} {2}", disk.Number, Letter(source), Size(operation.Bytes)), facts, [], false), other);
                    case Operation.Format:
                        return new(task, operation, null, null, new(new("將格式化磁碟 {0} 的 {1}，裡面的資料會全部清除", disk.Number, Letter(source)), facts, [], true));
                    default:
                        return new(task, operation, null, null, new(new("將刪除磁碟 {0} 的 {1}，裡面的資料會全部清除", disk.Number, Letter(source)), facts, [], true));
                }
            }
            case WorkerTask.Repair:
            case WorkerTask.ScheduleChkdsk:
            {
                var part = live.Partitions.Single(x => x.DiskNumber == disk.Number && x.Number == request.Target!.Number);
                if (part.Letter is not char letter || PartitionRules.IsEfi(part) || PartitionRules.IsMsr(part) || PartitionRules.IsRecovery(part) ||
                    !part.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) && !part.FileSystem.Equals("exFAT", StringComparison.OrdinalIgnoreCase))
                { reason = "只能修復有磁碟代號的 NTFS 或 exFAT 槽。"; return null; }
                facts.Add(PartitionLine(part));
                var schedule = task == WorkerTask.ScheduleChkdsk || systemDrive is char sys && char.ToUpperInvariant(sys) == char.ToUpperInvariant(letter);
                return new(task, null, null, char.ToUpperInvariant(letter), new(schedule
                    ? new("將排程在下次開機時檢查並修復 {0} 槽", letter)
                    : new("將檢查並修復 {0} 槽；修復期間這個槽會暫時無法使用", letter), facts, [], false));
            }
            default:
                reason = "執行請求不完整";
                return null;
        }
    }

    // Confirmation for resume / abandon / retry-winre, built from the worker's own reading of the protected record.
    public static ConfirmationText Pending(WorkerTask task, PendingSummary pending, DiskInfo? disk, AbandonCase abandonCase = AbandonCase.None, bool restoreOriginal = false)
    {
        var facts = new List<TextLine>();
        if (disk is not null) facts.Add(DiskLine(disk));
        facts.Add(new("未完成的操作：{0}，步驟 {1}／{2}（{3}）", KindLine(pending.Kind), pending.Step, pending.Of,
            new TextLine(PendingSummary.StageName(pending.Kind, pending.Stage))));
        return task switch
        {
            WorkerTask.Abandon => new(new("將放棄未完成操作的紀錄；之後不能再自動續做"), [.. facts, abandonCase switch
            {
                AbandonCase.DiskMissing => new TextLine("紀錄中的磁碟已不在這台電腦上；磁碟不會被變更。"),
                AbandonCase.NoRawWrites => new TextLine("尚未搬移任何資料；會解除暫時隱藏狀態並保留目前的分割區。"),
                AbandonCase.CreateNotStarted => new TextLine("新槽尚未建立；壓縮出的未配置空間會保留。"),
                AbandonCase.CompletedWithScanIssues => new TextLine("合併已完成；只清除紀錄，建議之後修復該槽。"),
                _ => new TextLine("不允許放棄。")
            }], [], true),
            WorkerTask.RetryWinRe => new(new("將只重試啟用 Windows 復原環境（WinRE），不會搬移資料"), facts, [], false),
            _ when restoreOriginal => new(new("將把壓縮出的空間併回原槽，不建立新槽"), facts, [], false),
            _ => new(new("將繼續未完成的{0}", KindLine(pending.Kind)), facts, [], false)
        };
    }

    private static TextLine KindLine(string kind) => kind switch
    {
        PendingSummary.Create => new("建立新槽"),
        PendingSummary.Recovery => new("重建復原分割區"),
        PendingSummary.Merge => new("合併未配置空間"),
        _ => new("磁碟操作")
    };

    public static TextLine DiskLine(DiskInfo disk) => new("實體磁碟 {0}：{1}，{2}，識別碼 {3}", disk.Number,
        string.IsNullOrWhiteSpace(disk.Model) ? new TextLine("未知型號") : disk.Model.Trim(), Size(disk.Size),
        string.IsNullOrWhiteSpace(disk.Identity) ? new TextLine("無法取得") : disk.Identity.Trim());

    public static TextLine PartitionLine(PartitionInfo part) => new("分割區 #{0} {1}：起點 {2} MiB，大小 {3}，{4}", part.Number, Letter(part),
        part.Offset / PartitionRules.MiB, Size(part.Size), part.Label.Length == 0 ? new TextLine("（無標籤）") : new TextLine("「{0}」", part.Label));

    private static object Letter(PartitionInfo? part) => part?.Letter is char letter ? $"{letter}:" : new TextLine("（無代號）");
    private static string Size(ulong bytes) => PartitionRules.FormatSize(bytes);
}
