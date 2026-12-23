using System.IO;
using PartitionTW.App;
using PartitionTW.Worker.Storage;
using PartitionTW.Core;

namespace PartitionTW.Worker;

// Runs exactly one whitelisted task. Write tasks never trust data from the caller: the disk is re-read,
// every rule and plan is recomputed, and the user confirms the worker's own description first.
internal sealed class WorkerHost(WorkerCommandLine command, string version)
{
    public static readonly SecureStateDirectory StatusArea = new(AppState.FileSystem,
        Path.Combine(AppState.ProgramData, "PartitionTWStatus"), null, StatePolicy.Status);

    private readonly StatusBeacon beacon = new(StatusArea, version);
    private static void Log(string message) => AppState.Log(message);
    private void Refresh() => beacon.TryRefresh(AppState.Root, Log);
    private static PendingSummary? Summary() => PendingSummary.Read(AppState.Root, DateTimeOffset.Now);

    public (WorkerExit Exit, string Code, string Message, RunResult? Result, PendingSummary? Pending) Run()
    {
        var task = command.Task;
        var request = command.Request;
        var systemDrive = AppState.SystemDrive;
        using var storage = new WindowsStorageProvider { ReadLog = Log };
        var device = new WindowsMergeDevice { DiagnosticLog = Log };
        var createStore = new PendingCreateStateStore(AppState.Root, Refresh);
        var recoveryStore = new PendingRecoveryStateStore(AppState.Root, Refresh);
        var mergeStore = new PendingMergeStateStore(AppState.Root, Refresh);
        MergeRunner Merge() => new(storage, storage, device, mergeStore, AppState.Root, systemDrive) { SleepGuard = new WindowsSleepGuard(), Log = Log };

        if (task == WorkerTask.Probe)
        {
            // Read-only: no confirmation, no write handle on any disk. Only the status hint is rewritten.
            var snapshot = WithGptIds(device, storage.Read());
            var now = DateTimeOffset.Now;
            var summary = PendingSummary.Read(AppState.Root, now);
            try { beacon.Write(summary, now); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log($"STATUS write failed: {ex.Message}"); }
            if (summary?.FailureCode == PendingSummary.StateInvalid)
                return InvalidRecord(summary);
            return (WorkerExit.Success, "probe-ok", L.T("完整掃描完成。"), new(true, "", snapshot), summary);
        }

        PendingMerge? merge; PendingRecovery? recovery; PendingCreate? create;
        try { merge = mergeStore.Load(); recovery = recoveryStore.Load(); create = createStore.Load(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            Log($"STATE record rejected: {ex.Message}");
            Refresh();
            return InvalidRecord(Summary());
        }
        var hasPending = merge is not null || recovery is not null || create is not null;

        switch (task)
        {
            case WorkerTask.Execute:
            case WorkerTask.Repair:
            case WorkerTask.ScheduleChkdsk:
            {
                if (hasPending && task == WorkerTask.Execute)
                    return (WorkerExit.SafeStop, "pending-exists", L.T("有未完成的操作，請先按「檢查並繼續」或放棄紀錄。"), null, Summary());
                var live = storage.Read();
                if (request.Disk!.GptDiskId.HasValue || request.Target?.PartitionGuid is not null)
                    live = WithGptIds(device, live, request.Disk.Number);
                var plan = WorkerPlanner.Plan(request, task, live, live.Disks.SingleOrDefault(d => d.Number == request.Disk.Number)?.GptDiskId, systemDrive, out var reason);
                if (plan is null)
                    return (WorkerExit.SafeStop, reason == WorkerPlanner.LayoutChanged ? "layout-changed" : "rejected", L.T(reason), new(false, reason, live), Summary());
                if (!ConfirmDialog.Show(plan.Confirmation, Log)) return Cancelled();
                var result = ProgressWindow.Run((progress, copy) =>
                {
                    if (plan.RepairLetter is char letter)
                    {
                        var schedule = task == WorkerTask.ScheduleChkdsk || letter == systemDrive;
                        Log($"REPAIR {letter} schedule={schedule} {storage.Repair(letter, schedule)}");
                        return new(true, schedule ? L.F("已排程在下次開機時檢查 {0} 槽。", letter) : L.F("{0} 槽的檢查與修復已完成。", letter), storage.Read());
                    }
                    if (plan.Merge is { } mergePlan) return Merge().Start(live, mergePlan, new(true), progress, copy);
                    return new OperationRunner(storage, systemDrive, storage, createStore, recoveryStore) { Log = Log }
                        .Execute(live, plan.Operation!, new(true, OtherSystemConfirmed: plan.OtherWindowsShown), progress);
                }, new WindowsSleepGuard(), Log);
                return Finish(result);
            }
            case WorkerTask.Resume:
            {
                var now = DateTimeOffset.Now;
                if (request.Mode == "restore-original" && (merge is not null || recovery is not null || create is null))
                    return (WorkerExit.SafeStop, "rejected", L.T("目前的紀錄無法把空間併回原槽。請重新掃描。"), null, Summary());
                if (merge is not null)
                {
                    if (!ConfirmDialog.Show(WorkerPlanner.Pending(task, PendingSummary.From(merge, now), DiskInfo(storage, merge.Plan.Disk)), Log)) return Cancelled();
                    return Finish(ProgressWindow.Run((progress, copy) => Merge().Continue(merge, progress, copy), new WindowsSleepGuard(), Log));
                }
                if (recovery is not null)
                {
                    if (!ConfirmDialog.Show(WorkerPlanner.Pending(task, PendingSummary.From(recovery, now), DiskInfo(storage, recovery.Plan.Request.DiskNumber)), Log)) return Cancelled();
                    return Finish(ProgressWindow.Run((progress, _) => new RecoveryRebuildRunner(storage, storage, recoveryStore, systemDrive, storage) { Log = Log }
                        .Continue(recovery, false, progress), new WindowsSleepGuard(), Log));
                }
                if (create is not null)
                {
                    var restore = request.Mode == "restore-original";
                    if (!ConfirmDialog.Show(WorkerPlanner.Pending(task, PendingSummary.From(create, now), DiskInfo(storage, create.Request.DiskNumber), restoreOriginal: restore), Log)) return Cancelled();
                    return Finish(ProgressWindow.Run((progress, _) => new OperationRunner(storage, systemDrive, storage, createStore, recoveryStore) { Log = Log }
                        .Recover(create, restore, progress), new WindowsSleepGuard(), Log));
                }
                return NoPending();
            }
            case WorkerTask.RetryWinRe:
            {
                var now = DateTimeOffset.Now;
                if (merge is not null)
                {
                    if (!ConfirmDialog.Show(WorkerPlanner.Pending(task, PendingSummary.From(merge, now), DiskInfo(storage, merge.Plan.Disk)), Log)) return Cancelled();
                    return Finish(ProgressWindow.Run((progress, _) => Merge().RetryWinRe(merge, progress), new WindowsSleepGuard(), Log));
                }
                if (recovery is not null)
                {
                    if (!ConfirmDialog.Show(WorkerPlanner.Pending(task, PendingSummary.From(recovery, now), DiskInfo(storage, recovery.Plan.Request.DiskNumber)), Log)) return Cancelled();
                    return Finish(ProgressWindow.Run((progress, _) => new RecoveryRebuildRunner(storage, storage, recoveryStore, systemDrive, storage) { Log = Log }
                        .Continue(recovery, true, progress), new WindowsSleepGuard(), Log));
                }
                return NoPending();
            }
            case WorkerTask.Abandon:
            {
                var now = DateTimeOffset.Now;
                var live = storage.Read();
                if (merge is not null)
                {
                    var runner = Merge();
                    var locate = Locator(device, live);
                    var decision = runner.CheckAbandon(merge, locate);
                    if (!decision.Allowed) return Denied(decision);
                    if (!ConfirmDialog.Show(WorkerPlanner.Pending(task, PendingSummary.From(merge, now), DiskInfo(live, merge.Plan.Disk), decision.Case), Log)) return Cancelled();
                    return Finish(ProgressWindow.Run((progress, _) => runner.Abandon(merge, locate, progress), new WindowsSleepGuard(), Log));
                }
                if (recovery is not null)
                {
                    var decision = RecoveryRebuildRunner.CheckAbandon(recovery, live);
                    if (!decision.Allowed) return Denied(decision);
                    if (!ConfirmDialog.Show(WorkerPlanner.Pending(task, PendingSummary.From(recovery, now), null, decision.Case), Log)) return Cancelled();
                    return Finish(new RecoveryRebuildRunner(storage, storage, recoveryStore, systemDrive, storage).Abandon(recovery, live));
                }
                if (create is not null)
                {
                    var decision = OperationRunner.CheckAbandon(create, live);
                    if (!decision.Allowed) return Denied(decision);
                    if (!ConfirmDialog.Show(WorkerPlanner.Pending(task, PendingSummary.From(create, now), DiskInfo(live, create.Request.DiskNumber), decision.Case), Log)) return Cancelled();
                    return Finish(new OperationRunner(storage, systemDrive, storage, createStore, recoveryStore).Abandon(create, live));
                }
                return NoPending();
            }
            default:
                return (WorkerExit.BadArguments, "bad-arguments", L.T("執行請求不完整"), null, null);
        }

        (WorkerExit, string, string, RunResult?, PendingSummary?) Finish(RunResult result)
        {
            Refresh();
            var exit = WorkerProtocol.ExitFor(result);
            var code = exit switch { WorkerExit.Success => "done", WorkerExit.PendingSaved => "pending-kept", _ => "stopped" };
            Log($"RESULT {code} {result.Message}");
            return (exit, code, L.T(result.Message), result.Checks?.Count > 0
                ? result with { Current = WithGptIds(device, result.Current) } : result, Summary());
        }
        (WorkerExit, string, string, RunResult?, PendingSummary?) Cancelled() =>
            (WorkerExit.Cancelled, "cancelled", L.T("已取消，磁碟沒有變更。"), null, Summary());
        (WorkerExit, string, string, RunResult?, PendingSummary?) NoPending() =>
            (WorkerExit.SafeStop, "no-pending", L.T("沒有未完成的操作。"), null, null);
        (WorkerExit, string, string, RunResult?, PendingSummary?) Denied(AbandonDecision decision) =>
            (WorkerExit.SafeStop, "abandon-denied", L.T(decision.Reason), null, Summary());
    }

    private static (WorkerExit, string, string, RunResult?, PendingSummary?) InvalidRecord(PendingSummary? pending) =>
        (WorkerExit.SafeStop, "state-invalid", L.T("續做紀錄無法驗證，已停止操作。請匯出紀錄後聯絡支援。"), null, pending);

    private static StorageSnapshot WithGptIds(WindowsMergeDevice device, StorageSnapshot live, int? onlyDisk = null)
    {
        var layouts = new Dictionary<int, DiskLayout>();
        foreach (var disk in live.Disks.Where(d => d.Style == PartitionStyle.Gpt && d.ProbeError is null && (onlyDisk is null || onlyDisk == d.Number)))
        {
            try { layouts.Add(disk.Number, device.ReadLayout(disk.Number)); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or System.ComponentModel.Win32Exception)
            { Log($"LAYOUT disk={disk.Number} unreadable: {ex.Message}"); }
        }
        return live with
        {
            Disks = live.Disks.Select(d => layouts.TryGetValue(d.Number, out var layout) ? d with { GptDiskId = layout.Id } : d).ToArray(),
            Partitions = live.Partitions.Select(p => layouts.TryGetValue(p.DiskNumber, out var layout) &&
                layout.Partitions.SingleOrDefault(x => x.Number == p.Number && x.Offset == p.Offset && x.Size == p.Size) is { } entry
                ? p with { PartitionGuid = entry.Id, GptAttributes = entry.Attributes } : p).ToArray()
        };
    }

    // Finds the recorded GPT disk among all disks. If any GPT disk cannot be read, "missing" cannot be
    // proven, so the lookup fails instead of reporting the disk as gone.
    private static Func<Guid, DiskLayout?> Locator(WindowsMergeDevice device, StorageSnapshot live) => id =>
    {
        var unknown = live.Disks.Any(x => x.ProbeError is not null);
        foreach (var disk in live.Disks.Where(x => x.Style == PartitionStyle.Gpt))
        {
            try { if (device.ReadLayout(disk.Number) is { } layout && layout.Id == id) return layout; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or System.ComponentModel.Win32Exception) { unknown = true; }
        }
        if (unknown) throw new InvalidOperationException("無法確認所有磁碟的識別碼，不能放棄。請重新掃描。");
        return null;
    };

    private static DiskInfo? DiskInfo(StorageSnapshot live, int disk) => live.Disks.SingleOrDefault(x => x.Number == disk);

    private static DiskInfo? DiskInfo(WindowsStorageProvider storage, int disk)
    {
        try { return storage.ReadDisk(disk).Disks.SingleOrDefault(x => x.Number == disk); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException) { Log($"DISK {disk} unreadable for confirmation: {ex.Message}"); return null; }
    }
}
