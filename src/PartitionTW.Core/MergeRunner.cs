namespace PartitionTW.Core;

public sealed record LayoutPartition(int Number, ulong Offset, ulong Size, Guid Id, Guid Type, ulong Attributes, string Name, char? Letter = null);
public sealed record DiskLayout(Guid Id, IReadOnlyList<LayoutPartition> Partitions);
public sealed record PendingMerge(MergePlan Plan, Guid DiskId, IReadOnlyList<LayoutPartition> Moves,
    int StepIndex, ulong RecoveryImageBytes = 0, string? Failure = null);

public interface IMergeDevice
{
    DiskLayout ReadLayout(int disk);
    IDisposable LockAndDismount(char letter);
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
    IPendingMergeStore store, string journalDirectory, char? systemDrive)
{
    public const ulong Hidden = 0x4000000000000000;
    public const ulong NoDefaultLetter = 0x8000000000000000;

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
            if (part is null || part.Id == Guid.Empty || part.Type == Guid.Empty)
                return new(false, "待搬移分割區與 Windows 磁碟布局不符。", snapshot);
            moves.Add(part with { Letter = snapshot.Partitions.Single(x => x.DiskNumber == plan.Disk && x.Number == step.Partition).Letter });
        }
        ulong imageBytes = 0;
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
        }
        var pending = new PendingMerge(plan, layout.Id, moves, 0, imageBytes);
        store.Save(pending);
        return Continue(pending, progress, copyProgress);
    }

    public RunResult Continue(PendingMerge pending, Action<string>? progress = null, Action<ulong, ulong>? copyProgress = null)
    {
        var plan = pending.Plan;
        StorageSnapshot current = new([], []);
        var hasRecovery = plan.Steps.Any(x => x.Kind == MergeStepKind.DeleteRecovery);
        var restoreWinRe = hasRecovery && pending.RecoveryImageBytes > 0;
        try
        {
            if (pending.DiskId == Guid.Empty || plan.Steps.Count == 0 || pending.StepIndex < 0 || pending.StepIndex > plan.Steps.Count ||
                !storage.IsOnAcPower()) throw new InvalidOperationException("未完成紀錄無效，或尚未接上電源。");
            void CheckDisk()
            {
                if (device.ReadLayout(plan.Disk).Id != pending.DiskId)
                    throw new InvalidOperationException("磁碟識別碼與未完成紀錄不符。");
            }
            void Next() { pending = pending with { StepIndex = pending.StepIndex + 1, Failure = null }; store.Save(pending); }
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
                            if (WinReInfo.Parse(recovery.WinReInfo()).Enabled)
                                throw new InvalidOperationException("Windows 復原環境仍處於啟用狀態。");
                            recovery.StageWinReImage(plan.Disk, step.Partition);
                            if (recovery.WinReImageSize("") != pending.RecoveryImageBytes)
                                throw new InvalidOperationException("C 槽暫放的 winre.wim 大小不符。");
                            if (!recovery.StandardRecoveryOnly(plan.Disk, step.Partition))
                                throw new InvalidOperationException("原復原分割區含有其他檔案。");
                            recovery.DeleteRecovery(plan.Disk, step.Partition, step.SourceOffset, step.Size, plan.DiskIdentity);
                            if (device.ReadLayout(plan.Disk).Partitions.Any(x => x.Offset == step.SourceOffset))
                                throw new InvalidOperationException("復原分割區刪除後讀回不符。");
                        }
                        Next(); break;
                    }
                    case MergeStepKind.Move:
                    {
                        var original = pending.Moves.Single(x => x.Number == step.Partition && x.Offset == step.SourceOffset);
                        var live = device.ReadLayout(plan.Disk).Partitions.SingleOrDefault(x => x.Id == original.Id)
                            ?? throw new InvalidOperationException("找不到待搬移分割區 GUID。");
                        if (live.Size != original.Size || live.Type != original.Type || live.Name != original.Name ||
                            live.Offset != original.Offset && live.Offset != step.DestinationOffset)
                            throw new InvalidOperationException("待搬移分割區欄位已變更。");
                        var journal = new MoveEngine(Path.Combine(journalDirectory, $"move-{pending.StepIndex}"));
                        if (live.Offset == step.DestinationOffset)
                        {
                            if (live.Attributes != original.Attributes) throw new InvalidOperationException("搬移後屬性讀回不符。");
                        }
                        else
                        {
                            if (live.Attributes != original.Attributes) throw new InvalidOperationException("待搬移分割區欄位已變更。");
                            if (device.ReadLayout(plan.Disk).Partitions.Any(x => x.Id != original.Id &&
                                x.Offset < step.DestinationOffset + step.Size && x.Offset + x.Size > step.DestinationOffset))
                                throw new InvalidOperationException("搬移目的位置已有其他分割區，已停止。");
                            var source = storage.ReadDisk(plan.Disk).Partitions.SingleOrDefault(x => x.Offset == original.Offset && x.Letter.HasValue);
                            if (source?.Letter is not char letter) throw new InvalidOperationException("找不到待搬移資料槽代號。");
                            IDisposable held;
                            try { held = device.LockAndDismount(letter); }
                            catch (IOException ex)
                            {
                                var names = device.LockFailureDetails(letter);
                                throw new IOException($"{letter} 槽正在被其他程式使用，請關閉後再試。" +
                                    (string.IsNullOrWhiteSpace(names) ? "" : $"\n使用中的程式：{names}"), ex);
                            }
                            using (held) CopyAndCommit();
                        }
                        journal.Clear();
                        var moved = device.ReadLayout(plan.Disk).Partitions.Single(x => x.Id == original.Id);
                        if (moved.Offset != step.DestinationOffset || moved.Attributes != original.Attributes || moved.Type != original.Type ||
                            moved.Name != original.Name || moved.Size != original.Size)
                            throw new InvalidOperationException("分割表讀回欄位不符。");
                        if (original.Letter is char oldLetter)
                        {
                            var observed = storage.ReadDisk(plan.Disk).Partitions.Single(x => x.Offset == moved.Offset);
                            if (observed.Letter is null) storage.SetLetter(plan.Disk, observed.Number, oldLetter);
                            else if (observed.Letter != oldLetter) throw new InvalidOperationException("搬移後磁碟代號被其他卷佔用。");
                        }
                        Next();
                        break;

                        void CopyAndCommit()
                        {
                            using (var disk = device.OpenDisk(plan.Disk))
                                journal.CopyRight(disk, pending.DiskId.ToString("D"), step.SourceOffset, step.DestinationOffset, step.Size,
                                    progress: (done, total) =>
                                    {
                                        progress?.Invoke($"搬移 {done / (double)PartitionRules.GiB:F1}/{total / (double)PartitionRules.GiB:F1} GiB");
                                        copyProgress?.Invoke(done, total);
                                    });
                            CheckDisk();
                            var protectedPart = device.ReadLayout(plan.Disk).Partitions.Single(x => x.Id == original.Id);
                            device.SetPartition(plan.Disk, protectedPart, step.DestinationOffset, original.Attributes);
                        }
                    }
                    case MergeStepKind.RebuildRecovery:
                    {
                        var created = device.ReadLayout(plan.Disk).Partitions.SingleOrDefault(x => x.Offset == step.DestinationOffset);
                        if (created is null)
                        {
                            recovery.CreateRecovery(plan.Disk, step.DestinationOffset, step.Size);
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
                            var observed = storage.ReadDisk(plan.Disk).Partitions.Single(x => x.Offset == step.DestinationOffset);
                            if (!PartitionRules.IsRecovery(observed) || observed.FileSystem != "NTFS" || observed.Label != "Recovery")
                                recovery.PrepareRecovery(plan.Disk, created.Number);
                            recovery.RegisterRecovery(plan.Disk, created.Number);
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
            if (checks.Any(x => x.HasErrors)) throw new InvalidOperationException("唯讀 chkdsk 發現錯誤，請檢查紀錄。");
            store.Clear();
            return new(true, "合併完成；搬移槽大小與資料已讀回確認。" + (hasRecovery ? " " + WinReFinalizer.Finish(recovery, false, progress) : ""), current, checks);
        }
        catch (Exception ex)
        {
            var finalStatus = hasRecovery ? WinReFinalizer.Finish(recovery, restoreWinRe, progress) : "";
            if (pending.StepIndex == 0 && plan.Steps[0].Kind == MergeStepKind.Move &&
                ex.Message.Contains("槽正在被其他程式使用，請關閉後再試。", StringComparison.Ordinal) &&
                pending.Moves.All(x => device.ReadLayout(plan.Disk).Partitions.Any(p => p.Id == x.Id && p.Offset == x.Offset)))
            {
                store.Clear();
                return new(false, ex.Message, current);
            }
            var message = ex.Message;
            if (message.Contains("雜湊不符", StringComparison.Ordinal) &&
                pending.Moves.All(x => device.ReadLayout(plan.Disk).Partitions.Any(p => p.Id == x.Id && p.Offset == x.Offset)))
                message += " 分割表未更新，D 槽仍在原位置。";
            if (finalStatus.Length > 0) message += " " + finalStatus;
            pending = pending with { Failure = message };
            try { store.Save(pending); } catch (Exception saveError) { message += " " + saveError.Message; }
            try { progress?.Invoke($"合併暫停：{message}"); } catch { }
            return new(false, message, current, Incomplete: true);
        }
    }

    private static bool SamePlan(MergePlan a, MergePlan b) => a.Disk == b.Disk && a.DiskIdentity == b.DiskIdentity &&
        a.TargetPartition == b.TargetPartition && a.TargetOffset == b.TargetOffset && a.TargetSize == b.TargetSize &&
        a.AddedBytes == b.AddedBytes && a.Steps.SequenceEqual(b.Steps) && a.Selected.SequenceEqual(b.Selected);
}
