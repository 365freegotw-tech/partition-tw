namespace PartitionTW.Core;

public sealed record LayoutPartition(int Number, ulong Offset, ulong Size, Guid Id, Guid Type, ulong Attributes, string Name, char? Letter = null);
public sealed record DiskLayout(Guid Id, IReadOnlyList<LayoutPartition> Partitions);
public sealed record PendingMerge(MergePlan Plan, Guid DiskId, IReadOnlyList<LayoutPartition> Moves,
    int StepIndex, ulong RecoveryImageBytes = 0, string? Failure = null, string? RecoveryImageSha256 = null, string? FailureCode = null);

// Short machine-readable pause reasons. They appear in the status beacon; never in place of the plain-language message.
public static class MergeFailure
{
    public const string PausedOnBattery = "MOVE_PAUSED_AC";
    public const string VerifyFailed = "MOVE_VERIFY_FAILED";
    public const string DiskChanged = "DISK_CHANGED";
    public const string WinReImageMismatch = "WINRE_HASH_MISMATCH";
    public const string ScanIssues = "COMPLETED_WITH_SCAN_ISSUES";
    public const string Stopped = "STOPPED";
}

public interface IMergeDevice
{
    DiskLayout ReadLayout(int disk);
    IDisposable LockAndDismount(char letter);
    // A fenced partition has no drive letter, but Windows may still mount its file system at boot.
    // Opens the partition by its live number, checks disk/offset/size, then locks and dismounts it.
    IDisposable LockAndDismountPartition(int disk, int partitionNumber, ulong expectedOffset, ulong expectedSize);
    Stream OpenDisk(int disk);
    // Expected is checked against the live layout; only the specified offset/attributes may change.
    void SetPartition(int disk, LayoutPartition expected, ulong offset, ulong attributes);
    string LockFailureDetails(char letter);
}

public interface IPendingMergeStore
{
    PendingMerge? Load();
    void Save(PendingMerge pending);
    void Clear();
}

public sealed class MergeRunner(IStorageProvider storage, IRecoveryProvider recovery, IMergeDevice device,
    IPendingMergeStore store, IStateArea journalArea, char? systemDrive)
{
    public const ulong Hidden = 0x4000000000000000;
    public const ulong NoDefaultLetter = 0x8000000000000000;
    // G2: while a partition's data is being moved, it is marked hidden with no drive letter so Windows
    // does not mount the half-moved volume after a crash. The final layout write restores the original attributes.
    public const ulong Fence = Hidden | NoDefaultLetter;
    public bool UseFence { get; init; } = true;
    public ISleepGuard SleepGuard { get; init; } = NoSleepGuard.Instance;
    // G8: re-read the layout every N chunks (8 MiB each) during a move.
    public int LayoutCheckInterval { get; init; } = 64;
    public Action<string>? Log { get; init; }
    internal IFaultPoint? Faults { get; set; }

    public static string MoveDirectory(int step) => $"move-{step}";

    public RunResult Start(StorageSnapshot snapshot, MergePlan plan, Confirmation confirmation, Action<string>? progress = null,
        Action<ulong, ulong>? copyProgress = null)
    {
        if (!confirmation.BackedUp || store.Load() is not null)
            return new(false, "請先確認備份並處理未完成操作。", snapshot);
        var checkedPlan = MergePlanner.Plan(snapshot, plan.Disk, plan.TargetPartition,
            plan.Selected.Select(x => x.Offset).ToArray(), systemDrive);
        if (!checkedPlan.Allowed || checkedPlan.Plan != plan && !SamePlan(checkedPlan.Plan!, plan))
            return new(false, checkedPlan.Reason.Length > 0 ? checkedPlan.Reason : "分割區配置已變更。", snapshot);
        if (!storage.IsOnAcPower()) return new(false, "請接上電源後再繼續。", snapshot);
        var layout = device.ReadLayout(plan.Disk);
        if (layout.Id == Guid.Empty || layout.Partitions.Where(x => x.Id != Guid.Empty).Select(x => x.Id).Distinct().Count() != layout.Partitions.Count(x => x.Id != Guid.Empty))
            return new(false, "磁碟或分割區識別碼無法確認。", snapshot);
        var observed = snapshot.Partitions.Where(x => x.DiskNumber == plan.Disk).ToArray();
        if (layout.Partitions.Count != observed.Length || layout.Partitions.Any(x =>
            !observed.Any(p => p.Number == x.Number && p.Offset == x.Offset && p.Size == x.Size &&
                string.Equals(p.GptType.Trim('{', '}'), x.Type.ToString("D"), StringComparison.OrdinalIgnoreCase))))
            return new(false, "Windows 原始分割表與掃描結果不符。", snapshot);
        var moves = new List<LayoutPartition>();
        foreach (var step in plan.Steps.Where(x => x.Kind == MergeStepKind.Move))
        {
            var part = layout.Partitions.SingleOrDefault(x => x.Number == step.Partition && x.Offset == step.SourceOffset && x.Size == step.Size);
            if (part is null || part.Id == Guid.Empty || part.Type == Guid.Empty || (part.Attributes & Fence) != 0)
                return new(false, "待搬移分割區與 Windows 磁碟布局不符。", snapshot);
            moves.Add(part with { Letter = snapshot.Partitions.Single(x => x.DiskNumber == plan.Disk && x.Number == step.Partition).Letter });
        }
        ulong imageBytes = 0;
        string? imageSha = null;
        var recoveryStep = plan.Steps.FirstOrDefault(x => x.Kind == MergeStepKind.DeleteRecovery);
        if (recoveryStep is not null)
        {
            var old = snapshot.Partitions.Single(x => x.DiskNumber == plan.Disk && x.Number == recoveryStep.Partition);
            var winre = WinReInfo.Parse(recovery.WinReInfo());
            if (!winre.Enabled || !winre.PointsTo(plan.Disk, old.Number) || !recovery.StandardRecoveryOnly(plan.Disk, old.Number))
                return new(false, "WinRE 不在選取的標準復原分割區，或其中含有其他檔案。", snapshot);
            imageBytes = recovery.WinReImageSize(winre.Location);
            var reserve = plan.Steps.Single(x => x.Kind == MergeStepKind.RebuildRecovery).Size;
            var system = snapshot.Partitions.SingleOrDefault(x => x.Letter == systemDrive && PartitionRules.IsWindows(x, systemDrive));
            if (imageBytes == 0 || imageBytes + 128 * PartitionRules.MiB > reserve || system is null || system.FreeBytes < imageBytes + 100 * PartitionRules.MiB)
                return new(false, "winre.wim 或 C 槽暫存空間不符合重建條件。", snapshot);
            imageSha = WinReImage.Normalize(recovery.WinReImageSha256(winre.Location));
            if (imageSha is null) return new(false, "無法計算 winre.wim 的雜湊，已停止。", snapshot);
        }
        var pending = new PendingMerge(plan, layout.Id, moves, 0, imageBytes, RecoveryImageSha256: imageSha);
        store.Save(pending);
        Faults?.Hit("merge.after-pending-save");
        return Continue(pending, progress, copyProgress);
    }

    public RunResult Continue(PendingMerge pending, Action<string>? progress = null, Action<ulong, ulong>? copyProgress = null)
    {
        var plan = pending.Plan;
        StorageSnapshot current = new([], []);
        var hasRecovery = plan.Steps.Any(x => x.Kind == MergeStepKind.DeleteRecovery);
        var restoreWinRe = hasRecovery && pending.RecoveryImageBytes > 0;
        using var awake = SleepGuard.KeepAwake();
        try
        {
            if (pending.DiskId == Guid.Empty || plan.Steps.Count == 0 || pending.StepIndex < 0 || pending.StepIndex > plan.Steps.Count ||
                !storage.IsOnAcPower()) throw new InvalidOperationException("未完成紀錄無效，或尚未接上電源。");
            void CheckDisk()
            {
                if (device.ReadLayout(plan.Disk).Id != pending.DiskId)
                    throw new InvalidOperationException("磁碟識別碼與未完成紀錄不符。");
            }
            void Next() { pending = pending with { StepIndex = pending.StepIndex + 1, Failure = null, FailureCode = null }; store.Save(pending); }
            CheckDisk();
            for (; pending.StepIndex < plan.Steps.Count;)
            {
                var step = plan.Steps[pending.StepIndex];
                var stepName = step.Kind switch
                {
                    MergeStepKind.DeleteRecovery => "整理復原分割區",
                    MergeStepKind.Move => "搬移資料槽",
                    MergeStepKind.RebuildRecovery => "重建復原分割區",
                    MergeStepKind.Expand => "擴大目標槽",
                    _ => "處理磁碟"
                };
                progress?.Invoke($"步驟 {pending.StepIndex + 1}/{plan.Steps.Count}：{stepName}");
                switch (step.Kind)
                {
                    case MergeStepKind.DeleteRecovery:
                    {
                        var found = device.ReadLayout(plan.Disk).Partitions.SingleOrDefault(x => x.Offset == step.SourceOffset);
                        if (found is not null)
                        {
                            var info = WinReInfo.Parse(recovery.WinReInfo());
                            if (info.Enabled)
                            {
                                if (!info.PointsTo(plan.Disk, step.Partition)) throw new InvalidOperationException("WinRE 指向其他分割區。");
                                restoreWinRe = true;
                                recovery.DisableWinRe();
                            }
                            restoreWinRe = true;
                            Faults?.Hit("recovery.after-disable");
                            if (WinReInfo.Parse(recovery.WinReInfo()).Enabled)
                                throw new InvalidOperationException("Windows 復原環境仍處於啟用狀態。");
                            recovery.StageWinReImage(plan.Disk, step.Partition);
                            Faults?.Hit("recovery.after-stage");
                            // G4: the staged copy must match the image measured before anything changed.
                            WinReImage.VerifyStaged(recovery, pending.RecoveryImageBytes, pending.RecoveryImageSha256, plan.Disk, step.Partition, Log, originalRecoveryIntact: true);
                            if (!recovery.StandardRecoveryOnly(plan.Disk, step.Partition))
                                throw new InvalidOperationException("原復原分割區含有其他檔案。");
                            // The staged copy must be on disk before its only other copy is deleted (fail-closed).
                            WinReImage.FlushStaged(recovery, Log);
                            recovery.DeleteRecovery(plan.Disk, step.Partition, step.SourceOffset, step.Size, plan.DiskIdentity);
                            Faults?.Hit("recovery.after-delete");
                            if (device.ReadLayout(plan.Disk).Partitions.Any(x => x.Offset == step.SourceOffset))
                                throw new InvalidOperationException("復原分割區刪除後讀回不符。");
                        }
                        Next(); break;
                    }
                    case MergeStepKind.Move:
                    {
                        var original = pending.Moves.Single(x => x.Number == step.Partition && x.Offset == step.SourceOffset);
                        var fenced = original.Attributes | Fence;
                        var live = device.ReadLayout(plan.Disk).Partitions.SingleOrDefault(x => x.Id == original.Id)
                            ?? throw new InvalidOperationException("找不到待搬移分割區 GUID。");
                        if (live.Size != original.Size || live.Type != original.Type || live.Name != original.Name ||
                            live.Offset != original.Offset && live.Offset != step.DestinationOffset)
                            throw new InvalidOperationException("待搬移分割區欄位已變更。");
                        var directory = MoveDirectory(pending.StepIndex);
                        var journal = new MoveEngine(journalArea.Child(directory)) { Faults = Faults };
                        if (live.Offset == step.DestinationOffset)
                        {
                            if (live.Attributes != original.Attributes) throw new InvalidOperationException("搬移後屬性讀回不符。");
                        }
                        else
                        {
                            if (live.Attributes != original.Attributes && live.Attributes != fenced)
                                throw new InvalidOperationException("待搬移分割區欄位已變更。");
                            if (device.ReadLayout(plan.Disk).Partitions.Any(x => x.Id != original.Id &&
                                x.Offset < step.DestinationOffset + step.Size && x.Offset + x.Size > step.DestinationOffset))
                                throw new InvalidOperationException("搬移目的位置已有其他分割區，已停止。");
                            var wasFenced = live.Attributes == fenced;
                            var source = storage.ReadDisk(plan.Disk).Partitions.SingleOrDefault(x => x.Offset == original.Offset && x.Letter.HasValue);
                            IDisposable held;
                            if (source?.Letter is char letter)
                            {
                                try { held = device.LockAndDismount(letter); }
                                catch (IOException ex)
                                {
                                    var names = device.LockFailureDetails(letter);
                                    throw new IOException($"{letter} 槽正在被其他程式使用，請關閉後再試。" +
                                        (string.IsNullOrWhiteSpace(names) ? "" : $"\n使用中的程式：{names}"), ex);
                                }
                            }
                            else if (wasFenced)
                            {
                                // Hidden since an earlier run. The fence removes the drive letter and mount point, but Windows
                                // can still mount NTFS on the hidden volume at boot, and raw writes into a mounted volume are
                                // refused. Lock and dismount it by its live partition number (numbers shift once the
                                // recovery partition is deleted), after the device checks the disk, offset and size.
                                try { held = device.LockAndDismountPartition(plan.Disk, live.Number, original.Offset, original.Size); }
                                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                                {
                                    Log?.Invoke($"FENCE present step={pending.StepIndex} livePartition={live.Number}; lock or dismount of hidden volume failed: {ex}");
                                    throw new IOException("暫時隱藏的資料槽無法安全鎖定，已停止，這次沒有寫入磁碟。請重新開機後按「檢查並繼續」。", ex);
                                }
                                Log?.Invoke($"FENCE present step={pending.StepIndex} livePartition={live.Number} originalPartition={original.Number}; locked and dismounted hidden volume");
                            }
                            else throw new InvalidOperationException("找不到待搬移資料槽代號。");
                            // The lock is held through the copy and the final layout write that clears the fence.
                            using (held) CopyAndCommit(wasFenced);
                        }
                        journal.Clear();
                        journalArea.DeleteEmptyDirectory(directory);
                        var moved = device.ReadLayout(plan.Disk).Partitions.Single(x => x.Id == original.Id);
                        if (moved.Offset != step.DestinationOffset || moved.Attributes != original.Attributes || moved.Type != original.Type ||
                            moved.Name != original.Name || moved.Size != original.Size)
                            throw new InvalidOperationException("分割表讀回欄位不符。");
                        Faults?.Hit("move.before-letter");
                        if (original.Letter is char oldLetter)
                        {
                            var observed = storage.ReadDisk(plan.Disk).Partitions.Single(x => x.Offset == moved.Offset);
                            if (observed.Letter is null) storage.SetLetter(plan.Disk, observed.Number, oldLetter);
                            else if (observed.Letter != oldLetter) throw new InvalidOperationException("搬移後磁碟代號被其他卷佔用。");
                        }
                        Next();
                        break;

                        void CopyAndCommit(bool alreadyFenced)
                        {
                            if (UseFence && !alreadyFenced)
                            {
                                var before = device.ReadLayout(plan.Disk).Partitions.Single(x => x.Id == original.Id);
                                device.SetPartition(plan.Disk, before, before.Offset, fenced);
                                var check = device.ReadLayout(plan.Disk).Partitions.SingleOrDefault(x => x.Id == original.Id);
                                if (check is null || check.Offset != original.Offset || check.Attributes != fenced)
                                    throw new InvalidOperationException("待搬移槽的暫時隱藏狀態不符，已停止。");
                                Log?.Invoke($"FENCE set step={pending.StepIndex} partition={original.Number} attributes=0x{fenced:X16}");
                                Faults?.Hit("move.after-fence");
                            }
                            else if (!UseFence) Log?.Invoke($"FENCE disabled step={pending.StepIndex}");
                            using (var disk = device.OpenDisk(plan.Disk))
                                journal.CopyRight(disk, pending.DiskId.ToString("D"), step.SourceOffset, step.DestinationOffset, step.Size,
                                    progress: (done, total) =>
                                    {
                                        progress?.Invoke($"搬移 {done / (double)PartitionRules.GiB:F1}/{total / (double)PartitionRules.GiB:F1} GiB");
                                        copyProgress?.Invoke(done, total);
                                    },
                                    afterChunk: completed =>
                                    {
                                        // G3: stop at a chunk boundary as soon as the PC runs on battery.
                                        if (!storage.IsOnAcPower())
                                        {
                                            Faults?.Hit("move.ac-lost");
                                            throw new MovePausedException(MergeFailure.PausedOnBattery, "偵測到改用電池，已安全暫停。接上電源後按「檢查並繼續」。");
                                        }
                                        if (LayoutCheckInterval > 0 && completed % LayoutCheckInterval == 0) CheckLayout();
                                    });
                            CheckDisk();
                            CheckLayout();
                            var protectedPart = device.ReadLayout(plan.Disk).Partitions.Single(x => x.Id == original.Id);
                            Faults?.Hit("move.before-setlayout");
                            // One layout write: new start offset and the original attributes (clears the fence).
                            device.SetPartition(plan.Disk, protectedPart, step.DestinationOffset, original.Attributes);
                            Log?.Invoke($"FENCE cleared step={pending.StepIndex} partition={original.Number} offset={step.DestinationOffset}");
                            Faults?.Hit("move.after-setlayout");
                        }

                        void CheckLayout()
                        {
                            var layout = device.ReadLayout(plan.Disk);
                            var part = layout.Partitions.SingleOrDefault(x => x.Id == original.Id);
                            if (layout.Id != pending.DiskId || part is null || part.Offset != original.Offset || part.Size != original.Size ||
                                part.Attributes != original.Attributes && part.Attributes != fenced)
                            {
                                Faults?.Hit("move.disk-changed");
                                throw new MovePausedException(MergeFailure.DiskChanged, "磁碟配置被其他程式改變，已暫停。搬移期間請勿用其他工具修改這顆磁碟。");
                            }
                        }
                    }
                    case MergeStepKind.RebuildRecovery:
                    {
                        var created = device.ReadLayout(plan.Disk).Partitions.SingleOrDefault(x => x.Offset == step.DestinationOffset);
                        if (created is null)
                        {
                            recovery.CreateRecovery(plan.Disk, step.DestinationOffset, step.Size);
                            Faults?.Hit("recovery.after-create");
                            created = device.ReadLayout(plan.Disk).Partitions.SingleOrDefault(x => x.Offset == step.DestinationOffset);
                        }
                        if (created is null || created.Size != step.Size) throw new InvalidOperationException("新復原分割區讀回不符。");
                        var info = WinReInfo.Parse(recovery.WinReInfo());
                        if (info.Enabled && !info.PointsTo(plan.Disk, created.Number))
                        {
                            // An earlier abort may have restored WinRE on the Windows volume.
                            var windows = storage.ReadDisk(plan.Disk).Partitions.SingleOrDefault(x => PartitionRules.IsWindows(x, systemDrive));
                            if (windows is null || !info.PointsTo(plan.Disk, windows.Number))
                                throw new InvalidOperationException("WinRE 指向其他分割區。");
                            recovery.DisableWinRe();
                            info = WinReInfo.Parse(recovery.WinReInfo());
                            if (info.Enabled) throw new InvalidOperationException("Windows 復原環境仍處於啟用狀態。");
                        }
                        if (!info.Enabled)
                        {
                            restoreWinRe = true;
                            // The old recovery partition is gone: copy and enable the staged image only if it still matches.
                            WinReImage.VerifyStagedBeforeUse(recovery, pending.RecoveryImageBytes, pending.RecoveryImageSha256);
                            var observed = storage.ReadDisk(plan.Disk).Partitions.Single(x => x.Offset == step.DestinationOffset);
                            if (!PartitionRules.IsRecovery(observed) || observed.FileSystem != "NTFS" || observed.Label != "Recovery")
                                recovery.PrepareRecovery(plan.Disk, created.Number);
                            Faults?.Hit("recovery.after-prepare");
                            recovery.RegisterRecovery(plan.Disk, created.Number);
                            WinReImage.VerifyCopy(recovery, pending.RecoveryImageSha256, plan.Disk, created.Number);
                            Faults?.Hit("recovery.after-register");
                            recovery.EnableWinRe();
                        }
                        info = WinReInfo.Parse(recovery.WinReInfo());
                        if (!info.Enabled || !info.PointsTo(plan.Disk, created.Number))
                            throw new InvalidOperationException("WinRE 未指向新復原分割區。");
                        Next(); break;
                    }
                    case MergeStepKind.Expand:
                    {
                        var state = storage.ReadDisk(plan.Disk);
                        var target = state.Partitions.SingleOrDefault(x => x.Offset == plan.TargetOffset);
                        if (target is null || target.Size != plan.TargetSize && target.Size != step.Size)
                            throw new InvalidOperationException("目標槽位置或大小已變更。");
                        if (target.Size == plan.TargetSize) storage.Resize(plan.Disk, target.Number, step.Size);
                        Faults?.Hit("merge.after-expand");
                        var checkedTarget = storage.ReadDisk(plan.Disk).Partitions.Single(x => x.Offset == plan.TargetOffset);
                        if (checkedTarget.Size != step.Size) throw new InvalidOperationException("擴大後讀回大小不符。");
                        Next(); break;
                    }
                }
            }
            current = storage.ReadDisk(plan.Disk);
            foreach (var original in pending.Moves)
            {
                var moved = device.ReadLayout(plan.Disk).Partitions.Single(x => x.Id == original.Id);
                if (moved.Type != original.Type || moved.Attributes != original.Attributes || moved.Name != original.Name || moved.Size != original.Size)
                    throw new InvalidOperationException("搬移後分割表欄位不符。");
                var letter = current.Partitions.SingleOrDefault(x => x.Offset == moved.Offset)?.Letter;
                if (letter is null) throw new InvalidOperationException("搬移後磁碟代號未恢復，請續做。");
            }
            var checks = pending.Moves.Select(x =>
            {
                var moved = device.ReadLayout(plan.Disk).Partitions.Single(p => p.Id == x.Id);
                return storage.Scan(plan.Disk, moved.Number);
            }).ToArray();
            RemoveMoveDirectories(plan);
            var winreStatus = hasRecovery ? " " + WinReFinalizer.Finish(recovery, false, progress) : "";
            if (checks.Any(x => x.HasErrors))
            {
                // M20: the merge itself is complete. Keep a record so the user can repair or abandon it.
                pending = pending with { Failure = "唯讀 chkdsk 發現錯誤，請檢查紀錄。", FailureCode = MergeFailure.ScanIssues };
                store.Save(pending);
                return new(false, "合併已完成，但唯讀檢查發現需要修復的項目。請選擇修復，或放棄這筆紀錄。" + winreStatus, current, checks, true);
            }
            store.Clear();
            return new(true, "合併完成；搬移槽大小與資料已讀回確認。" + winreStatus, current, checks);
        }
        catch (Exception ex) when (!FaultPoints.IsSimulated(ex))
        {
            // A hash mismatch after the old recovery partition is gone must never be "fixed" by reagentc /enable.
            var keepDisabled = ex is WinReImageMismatchException { OriginalRecoveryIntact: false };
            if (keepDisabled && hasRecovery) Log?.Invoke($"WINRE not re-enabled after image hash mismatch: {ex.Message}");
            var finalStatus = hasRecovery ? WinReFinalizer.Finish(recovery, restoreWinRe && !keepDisabled, progress) : "";
            if (pending.StepIndex == 0 && plan.Steps[0].Kind == MergeStepKind.Move &&
                ex.Message.Contains("槽正在被其他程式使用，請關閉後再試。", StringComparison.Ordinal) &&
                pending.Moves.All(x => device.ReadLayout(plan.Disk).Partitions.Any(p => p.Id == x.Id && p.Offset == x.Offset && p.Attributes == x.Attributes)) &&
                new MoveEngine(journalArea.Child(MoveDirectory(0))).HasNoRawWrites())
            {
                try { RemoveMoveDirectories(plan); } catch (Exception cleanup) when (!FaultPoints.IsSimulated(cleanup)) { Log?.Invoke($"MOVE cleanup failed: {cleanup.Message}"); }
                store.Clear();
                return new(false, ex.Message, current);
            }
            var message = ex.Message;
            var code = ex switch
            {
                MovePausedException paused => paused.Code,
                WinReImageMismatchException => MergeFailure.WinReImageMismatch,
                _ when message.Contains("雜湊不符", StringComparison.Ordinal) => MergeFailure.VerifyFailed,
                _ when message.Contains("磁碟識別碼與未完成紀錄不符", StringComparison.Ordinal) => MergeFailure.DiskChanged,
                _ => MergeFailure.Stopped
            };
            if (code == MergeFailure.VerifyFailed && pending.StepIndex < plan.Steps.Count && plan.Steps[pending.StepIndex] is { Kind: MergeStepKind.Move } moveStep &&
                pending.Moves.All(x => device.ReadLayout(plan.Disk).Partitions.Any(p => p.Id == x.Id && p.Offset == x.Offset)))
                // G7: when source and destination overlap, the original position is already partly overwritten.
                message += moveStep.DestinationOffset - moveStep.SourceOffset < moveStep.Size
                    ? " 資料尚未完成搬移，請勿開啟或修復此槽；請按「檢查並繼續」。"
                    : " 分割表未更新，D 槽仍在原位置。";
            if (finalStatus.Length > 0) message += " " + finalStatus;
            pending = pending with { Failure = message, FailureCode = code };
            try { store.Save(pending); } catch (Exception saveError) { message += " " + saveError.Message; }
            try { progress?.Invoke($"合併暫停：{message}"); } catch { }
            return new(false, message, current, Incomplete: true);
        }
    }

    private void RemoveMoveDirectories(MergePlan plan)
    {
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            if (plan.Steps[i].Kind != MergeStepKind.Move) continue;
            var directory = MoveDirectory(i);
            new MoveEngine(journalArea.Child(directory)).Clear();
            journalArea.DeleteEmptyDirectory(directory);
        }
    }

    // §5.6 abandon: only when Worker-side checks find one of the safe situations. The disk is not
    // touched except to remove an unfinished fence and to re-enable WinRE if it was disabled.
    public AbandonDecision CheckAbandon(PendingMerge pending, Func<Guid, DiskLayout?> locate)
    {
        var plan = pending.Plan;
        DiskLayout? layout;
        try { layout = locate(pending.DiskId); }
        catch (InvalidOperationException ex) { return AbandonDecision.Deny(ex.Message); }
        if (layout is null) return AbandonDecision.Allow(AbandonCase.DiskMissing);
        if (pending.FailureCode == MergeFailure.ScanIssues && pending.StepIndex == plan.Steps.Count)
            return AbandonDecision.Allow(AbandonCase.CompletedWithScanIssues);
        if (pending.StepIndex != 0) return AbandonDecision.Deny("搬移或復原分割區整理已經開始，不能放棄。請按「檢查並繼續」。");
        foreach (var original in pending.Moves)
        {
            var live = layout.Partitions.SingleOrDefault(x => x.Id == original.Id);
            if (live is null || live.Offset != original.Offset || live.Size != original.Size ||
                live.Attributes != original.Attributes && live.Attributes != (original.Attributes | Fence))
                return AbandonDecision.Deny("搬移或復原分割區整理已經開始，不能放棄。請按「檢查並繼續」。");
        }
        for (var i = 0; i < plan.Steps.Count; i++)
            if (plan.Steps[i].Kind == MergeStepKind.Move && !new MoveEngine(journalArea.Child(MoveDirectory(i))).HasNoRawWrites())
                return AbandonDecision.Deny("搬移或復原分割區整理已經開始，不能放棄。請按「檢查並繼續」。");
        if (plan.Steps.FirstOrDefault(x => x.Kind == MergeStepKind.DeleteRecovery) is { } recoveryStep &&
            layout.Partitions.All(x => x.Offset != recoveryStep.SourceOffset))
            return AbandonDecision.Deny("搬移或復原分割區整理已經開始，不能放棄。請按「檢查並繼續」。");
        return AbandonDecision.Allow(AbandonCase.NoRawWrites);
    }

    public RunResult Abandon(PendingMerge pending, Func<Guid, DiskLayout?> locate, Action<string>? progress = null)
    {
        var plan = pending.Plan;
        var decision = CheckAbandon(pending, locate);
        if (!decision.Allowed) return new(false, decision.Reason, new([], []), Incomplete: true);
        var notes = new List<string>();
        if (decision.Case == AbandonCase.NoRawWrites)
        {
            if (device.ReadLayout(plan.Disk).Id != pending.DiskId)
                return new(false, "磁碟識別碼與未完成紀錄不符。", new([], []), Incomplete: true);
            foreach (var original in pending.Moves)
            {
                var live = device.ReadLayout(plan.Disk).Partitions.Single(x => x.Id == original.Id);
                if (live.Attributes == original.Attributes) continue;
                device.SetPartition(plan.Disk, live, live.Offset, original.Attributes);
                var check = device.ReadLayout(plan.Disk).Partitions.Single(x => x.Id == original.Id);
                if (check.Attributes != original.Attributes || check.Offset != original.Offset)
                    return new(false, "解除暫時隱藏狀態後讀回不符，紀錄已保留。", new([], []), Incomplete: true);
                Log?.Invoke($"FENCE cleared on abandon partition={original.Number}");
                if (original.Letter is char letter)
                {
                    var observed = storage.ReadDisk(plan.Disk).Partitions.SingleOrDefault(x => x.Offset == original.Offset);
                    if (observed is { Letter: null }) storage.SetLetter(plan.Disk, observed.Number, letter);
                }
            }
            if (plan.Steps.Any(x => x.Kind == MergeStepKind.DeleteRecovery))
                notes.Add(WinReFinalizer.Finish(recovery, true, progress));
        }
        RemoveMoveDirectories(plan);
        store.Clear();
        return new(true, ("已放棄未完成的合併紀錄。" + " " + string.Join(" ", notes)).Trim(), new([], []));
    }

    // §5.4 "retry enabling WinRE only": never moves data, never deletes the staged winre.wim.
    public RunResult RetryWinRe(PendingMerge pending, Action<string>? progress = null)
    {
        var plan = pending.Plan;
        var rebuild = plan.Steps.FirstOrDefault(x => x.Kind == MergeStepKind.RebuildRecovery);
        if (rebuild is null) return new(false, "這筆合併沒有需要重建的復原分割區。", new([], []), Incomplete: true);
        var current = new StorageSnapshot([], []);
        try
        {
            if (device.ReadLayout(plan.Disk).Id != pending.DiskId) throw new InvalidOperationException("磁碟識別碼與未完成紀錄不符。");
            var info = WinReInfo.Parse(recovery.WinReInfo());
            WinReImageMismatchException? mismatch = null;
            if (!info.Enabled)
            {
                current = storage.ReadDisk(plan.Disk);
                var layout = device.ReadLayout(plan.Disk);
                // Once the old recovery partition is deleted, the staged copy is the only image left; never enable it
                // (or a copy of it) when its hash differs from the image measured before anything changed.
                if (plan.Steps.FirstOrDefault(x => x.Kind == MergeStepKind.DeleteRecovery) is { } deleteStep &&
                    layout.Partitions.All(x => x.Offset != deleteStep.SourceOffset))
                {
                    try { WinReImage.VerifyStagedBeforeUse(recovery, pending.RecoveryImageBytes, pending.RecoveryImageSha256); }
                    catch (WinReImageMismatchException ex) { mismatch = ex; }
                    catch (Exception ex) when (!FaultPoints.IsSimulated(ex)) { Log?.Invoke($"WINRE retry: staged image check failed: {ex.Message}"); }
                }
                var created = layout.Partitions.SingleOrDefault(x => x.Offset == rebuild.DestinationOffset && x.Size == rebuild.Size);
                var observed = created is null ? null : current.Partitions.SingleOrDefault(x => x.Offset == created.Offset);
                if (mismatch is null && created is not null && observed is not null && PartitionRules.IsRecovery(observed) && observed.FileSystem == "NTFS" && observed.Letter is null)
                {
                    try
                    {
                        recovery.RegisterRecovery(plan.Disk, created.Number);
                        WinReImage.VerifyCopy(recovery, pending.RecoveryImageSha256, plan.Disk, created.Number);
                        recovery.EnableWinRe();
                    }
                    catch (WinReImageMismatchException ex) { mismatch = ex; }
                    catch (Exception ex) when (!FaultPoints.IsSimulated(ex)) { Log?.Invoke($"WINRE retry on new partition failed: {ex.Message}"); }
                }
                if (mismatch is not null)
                {
                    Log?.Invoke($"WINRE retry: not enabled after image hash mismatch: {mismatch.Message}");
                    return new(false, mismatch.Message + " " + WinReFinalizer.Finish(recovery, false, progress), current, Incomplete: true);
                }
                if (!WinReInfo.Parse(recovery.WinReInfo()).Enabled)
                {
                    try { recovery.EnableWinRe(); }
                    catch (Exception ex) when (!FaultPoints.IsSimulated(ex)) { Log?.Invoke($"WINRE retry on Windows volume failed: {ex.Message}"); }
                }
            }
            info = WinReInfo.Parse(recovery.WinReInfo());
            var status = WinReFinalizer.Finish(recovery, false, progress);
            if (!info.Enabled)
                return new(false, WinReImage.Guidance + " " + status, current, Incomplete: true);
            if (pending.StepIndex >= plan.Steps.Count && pending.FailureCode != MergeFailure.ScanIssues)
            {
                store.Clear();
                return new(true, "Windows 復原環境已重新啟用。" + " " + status, current);
            }
            return new(true, "Windows 復原環境已重新啟用。合併尚未完成，請按「檢查並繼續」。" + " " + status, current, Incomplete: true);
        }
        catch (Exception ex) when (!FaultPoints.IsSimulated(ex))
        {
            return new(false, ex.Message + " " + WinReImage.Guidance, current, Incomplete: true);
        }
    }

    private static bool SamePlan(MergePlan a, MergePlan b) => a.Disk == b.Disk && a.DiskIdentity == b.DiskIdentity &&
        a.TargetPartition == b.TargetPartition && a.TargetOffset == b.TargetOffset && a.TargetSize == b.TargetSize &&
        a.AddedBytes == b.AddedBytes && a.Steps.SequenceEqual(b.Steps) && a.Selected.SequenceEqual(b.Selected);
}
