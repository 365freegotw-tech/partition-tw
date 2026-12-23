namespace PartitionTW.Core;

public sealed class RecoveryRebuildRunner(IStorageProvider storage, IRecoveryProvider recovery, IPendingRecoveryStore store, char? systemDrive, IVolumeProbe? probe = null)
{
    internal IFaultPoint? Faults { get; set; }
    public Action<string>? Log { get; init; }

    // §5.6 case 1 only: a recovery rebuild in progress is never abandoned while its disk is present.
    public static AbandonDecision CheckAbandon(PendingRecovery pending, StorageSnapshot all) =>
        all.Disks.Any(x => !string.IsNullOrWhiteSpace(x.Identity) && string.Equals(x.Identity, pending.Plan.DiskIdentity, StringComparison.OrdinalIgnoreCase))
            ? AbandonDecision.Deny("復原分割區重建尚未完成，不能放棄。請按「檢查並繼續」或「只重試啟用 WinRE」。")
            : all.Disks.Any(x => x.ProbeError is not null || string.IsNullOrWhiteSpace(x.Identity))
                ? AbandonDecision.Deny("無法確認所有磁碟的識別碼，不能放棄。請重新掃描。")
                : AbandonDecision.Allow(AbandonCase.DiskMissing);

    public RunResult Abandon(PendingRecovery pending, StorageSnapshot all)
    {
        var decision = CheckAbandon(pending, all);
        if (!decision.Allowed) return new(false, decision.Reason, all, Incomplete: true);
        store.Clear();
        return new(true, "已放棄未完成的復原分割區紀錄。", all);
    }

    public RunResult Start(StorageSnapshot snapshot, OperationRequest request, Confirmation confirmation, Action<string>? progress = null)
    {
        if (!request.RebuildRecovery || !confirmation.BackedUp || store.Load() is not null)
            return new(false, "請先確認備份並處理未完成操作。", snapshot);
        if (!RecoveryRebuild.TryGeometry(snapshot, request, systemDrive, out var plan, out var reason)) return new(false, reason, snapshot);
        if (!storage.IsOnAcPower()) return new(false, "請接上電源後再繼續。", snapshot);
        ulong imageBytes;
        string? imageSha;
        try { reason = RecoveryRebuild.Preflight(snapshot, plan!, recovery, systemDrive, out imageBytes, out imageSha); }
        catch (Exception ex) when (!FaultPoints.IsSimulated(ex)) { return new(false, ex.Message, snapshot); }
        if (reason.Length > 0) return new(false, reason, snapshot);
        plan = plan! with { ImageBytes = imageBytes, ImageSha256 = imageSha };
        var pending = new PendingRecovery(plan, "Planned");
        store.Save(pending);
        Faults?.Hit("recovery.after-planned-save");
        return Continue(pending, false, progress);
    }

    public RunResult Continue(PendingRecovery pending, bool enableOnly, Action<string>? progress = null)
    {
        var plan = pending.Plan;
        var request = plan.Request;
        StorageSnapshot current = new([], []);
        var scans = new List<ScanResult>();
        var restoreWinRe = pending.Stage != "Planned";
        void ScanSource(int partition, char? letter)
        {
            try { scans.Add(storage.Scan(request.DiskNumber, partition)); }
            catch (Exception ex) { scans.Add(new(request.DiskNumber, partition, letter, false, $"唯讀檢查無法完成：{ex.Message}")); }
        }
        void Save(string stage, int? number = null) { pending = pending with { Stage = stage, CreatedPartition = number ?? pending.CreatedPartition, Failure = null, FailureCode = null }; store.Save(pending); progress?.Invoke(stage); }
        StorageSnapshot Read()
        {
            var state = storage.ReadDisk(request.DiskNumber);
            var disk = state.Disks.SingleOrDefault(x => x.Number == request.DiskNumber);
            if (disk is null || disk.Identity != plan.DiskIdentity || disk.ProbeError is not null || disk.IsDynamic || disk.IsStorageSpaces || disk.IsRaid || disk.IsOffline || disk.IsReadOnly)
                throw new InvalidOperationException("目標磁碟識別或安全狀態已變更。");
            return state;
        }
        PartitionInfo Source(StorageSnapshot state)
        {
            var source = state.Partitions.SingleOrDefault(x => x.DiskNumber == request.DiskNumber && x.Number == request.SourcePartition);
            if (source is null || source.Offset != plan.SourceOffset || source.Size != plan.SourceSize && source.Size != plan.SourceSize + request.Bytes ||
                source.IsEncrypted || source.IsDirty || source.ProbeError is not null || source.DirtyError is not null ||
                !source.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) || !source.Letter.HasValue)
                throw new InvalidOperationException("目標槽位置、大小或安全狀態已變更。");
            return source;
        }
        PartitionInfo? Old(StorageSnapshot state)
        {
            var old = state.Partitions.SingleOrDefault(x => x.DiskNumber == request.DiskNumber && x.Offset == plan.RecoveryOffset);
            if (old is not null && (old.Number != plan.RecoveryPartition || old.Size != plan.RecoverySize || !PartitionRules.IsRecovery(old) || old.Letter.HasValue))
                throw new InvalidOperationException("原復原分割區身分已變更。");
            return old;
        }
        PartitionInfo? New(StorageSnapshot state)
        {
            var created = state.Partitions.SingleOrDefault(x => x.DiskNumber == request.DiskNumber && x.Offset == plan.NewRecoveryOffset);
            if (created is not null && (created.Size != plan.NewRecoverySize || created.Letter.HasValue || created.IsEncrypted || created.ProbeError is not null ||
                created.FileSystem is not ("" or "RAW" or "Unknown" or "NTFS") ||
                (!PartitionRules.IsRecovery(created) && !string.Equals(created.GptType.Trim('{', '}'), "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7", StringComparison.OrdinalIgnoreCase) && created.MbrType != 0x07)))
                throw new InvalidOperationException("新復原分割區身分無法確認。");
            return created;
        }
        try
        {
            if (!request.RebuildRecovery || request.Kind != Operation.Expand || request.Bytes == 0 ||
                plan.SourceOffset + plan.SourceSize != plan.RecoveryOffset || plan.NewRecoveryOffset < plan.RecoveryOffset + request.Bytes ||
                plan.NewRecoverySize < Math.Max(plan.RecoverySize, PartitionRules.GiB) || plan.ImageBytes == 0 || string.IsNullOrWhiteSpace(plan.DiskIdentity))
                throw new InvalidOperationException("未完成復原分割區紀錄無效。");
            current = Read();
            var source = Source(current);
            if (!PartitionRules.IsWindows(source, systemDrive) && source.Letter is char sourceLetter &&
                probe?.Probe(sourceLetter).Hibernation == HibernationState.Active)
                throw new InvalidOperationException("來源槽處於休眠狀態，無法繼續。");
            var old = Old(current);
            var created = New(current);
            if (current.Partitions.Any(x => x.DiskNumber == request.DiskNumber && x.Offset < plan.NewRecoveryOffset + plan.NewRecoverySize &&
                x.Offset + x.Size > plan.RecoveryOffset && x != old && x != created && x != source))
                throw new InvalidOperationException("預定空間已有其他分割區，停止避免覆寫。");
            if (!storage.IsOnAcPower()) throw new InvalidOperationException("請接上電源後再繼續。");
            if (enableOnly)
            {
                var before = WinReInfo.Parse(recovery.WinReInfo());
                if (!before.Enabled)
                {
                    // Without the old recovery partition, the staged copy is the image reagentc would enable.
                    if (old is null) WinReImage.VerifyStagedBeforeUse(recovery, plan.ImageBytes, plan.ImageSha256);
                    recovery.EnableWinRe(); Save("EnableOnly");
                }
                var after = WinReInfo.Parse(recovery.WinReInfo());
                if (!after.Enabled) throw new InvalidOperationException("無法重新啟用 Windows 復原環境。");
                if (old is not null && after.PointsTo(request.DiskNumber, old.Number))
                { store.Clear(); return new(true, "原復原環境已重新啟用。" + " " + WinReFinalizer.Finish(recovery, false, progress), current); }
                if (created is not null && source.Size == plan.SourceSize + request.Bytes &&
                    PartitionRules.IsRecovery(created) && after.PointsTo(request.DiskNumber, created.Number))
                { ScanSource(source.Number, source.Letter); store.Clear(); return new(true, "復原分割區重建與擴大完成。" + " " + WinReFinalizer.Finish(recovery, false, progress), current, scans); }
                return new(false, "Windows 復原環境已在 C 槽啟用；分割區重建尚未完成，可稍後繼續。" + " " + WinReFinalizer.Finish(recovery, false, progress), current, Incomplete: true);
            }
            var info = WinReInfo.Parse(recovery.WinReInfo());
            if (created is not null && PartitionRules.IsRecovery(created) && info.Enabled && info.PointsTo(request.DiskNumber, created.Number))
            { ScanSource(source.Number, source.Letter); store.Clear(); return new(true, "復原分割區重建與擴大完成。" + " " + WinReFinalizer.Finish(recovery, false, progress), current, scans); }
            if (info.Enabled)
            {
                if (info.Location.Length > 0 &&
                    !(old is not null && info.PointsTo(request.DiskNumber, old.Number)) &&
                    !(created is not null && info.PointsTo(request.DiskNumber, created.Number)) &&
                    !info.PointsTo(plan.WindowsDisk, plan.WindowsPartition))
                    throw new InvalidOperationException("目前 WinRE 指向其他分割區，不能繼續。");
                restoreWinRe = true;
                Save("Disabling"); recovery.DisableWinRe();
                Faults?.Hit("recovery.after-disable");
                info = WinReInfo.Parse(recovery.WinReInfo());
                if (info.Enabled) throw new InvalidOperationException("Windows 復原環境仍處於啟用狀態。");
            }
            restoreWinRe = true;
            // Windows may leave winre.wim on the recovery volume after /disable.
            // Copy it explicitly before the deletion whitelist verifies the staged image.
            if (old is not null)
            {
                Save("Staging");
                recovery.StageWinReImage(request.DiskNumber, old.Number);
                Faults?.Hit("recovery.after-stage");
            }
            // G4: SHA-256 of the staged copy must match the image measured before anything changed.
            WinReImage.VerifyStaged(recovery, plan.ImageBytes, plan.ImageSha256, request.DiskNumber, old?.Number ?? plan.RecoveryPartition, Log,
                originalRecoveryIntact: old is not null);
            Save("Disabled");
            if (old is not null)
            {
                if (!recovery.StandardRecoveryOnly(request.DiskNumber, old.Number)) throw new InvalidOperationException("原復原分割區含其他檔案，不能刪除。");
                // The staged copy must be on disk before its only other copy is deleted (fail-closed).
                WinReImage.FlushStaged(recovery, Log);
                Save("Deleting");
                new DeleteService(storage, systemDrive).DeleteRecovery(current, plan, recovery);
                Faults?.Hit("recovery.after-delete");
                current = Read(); Source(current);
                if (Old(current) is not null) throw new InvalidOperationException("刪除後仍找到原復原分割區。");
                Save("Deleted");
            }
            if (source.Size == plan.SourceSize)
            {
                current = Read(); source = Source(current);
                var max = source.SupportedMax >= plan.SourceSize + request.Bytes;
                if (!max) throw new InvalidOperationException("Windows 可擴大上限不足。");
                if (!PartitionRules.FreeSpaces(current, request.DiskNumber).Any(x => x.Offset == source.Offset + source.Size && x.Size >= request.Bytes))
                    throw new InvalidOperationException("目標右側未配置空間不符。");
                Save("Expanding"); storage.Resize(request.DiskNumber, source.Number, plan.SourceSize + request.Bytes);
                Faults?.Hit("recovery.after-expand");
                current = Read(); source = Source(current);
                if (source.Size != plan.SourceSize + request.Bytes) throw new InvalidOperationException("擴大後讀回大小不符。");
                Save("Expanded");
            }
            current = Read(); source = Source(current); created = New(current);
            if (created is null)
            {
                if (!PartitionRules.FreeSpaces(current, request.DiskNumber).Any(x => x.Offset <= plan.NewRecoveryOffset &&
                    plan.NewRecoveryOffset + plan.NewRecoverySize <= x.Offset + x.Size))
                    throw new InvalidOperationException("新復原分割區預定空間已變更。");
                Save("Creating");
                var number = recovery.CreateRecovery(request.DiskNumber, plan.NewRecoveryOffset, plan.NewRecoverySize);
                Faults?.Hit("recovery.after-create");
                Save("Created", number);
                current = Read(); created = New(current);
                if (created is null || created.Number != number) throw new InvalidOperationException("新復原分割區讀回不符。");
            }
            if (pending.CreatedPartition.HasValue && created.Number != pending.CreatedPartition.Value)
                throw new InvalidOperationException("新復原分割區編號已變更。");
            if (!PartitionRules.IsRecovery(created) || created.FileSystem != "NTFS" || created.Label != "Recovery")
            {
                Save("Preparing", created.Number); recovery.PrepareRecovery(request.DiskNumber, created.Number);
                Faults?.Hit("recovery.after-prepare");
                current = Read(); created = New(current);
                if (created is null || !PartitionRules.IsRecovery(created) || created.FileSystem != "NTFS" || created.Label != "Recovery")
                    throw new InvalidOperationException("新復原分割區格式或類型讀回不符。");
            }
            Save("Prepared", created.Number);
            // Check the staged copy again before copying it: a power loss after the old partition was deleted can corrupt it.
            WinReImage.VerifyStagedBeforeUse(recovery, plan.ImageBytes, plan.ImageSha256);
            Save("Registering"); recovery.RegisterRecovery(request.DiskNumber, created.Number);
            Faults?.Hit("recovery.after-register");
            WinReImage.VerifyCopy(recovery, plan.ImageSha256, request.DiskNumber, created.Number);
            Save("Registered");
            Faults?.Hit("recovery.enable.before");
            recovery.EnableWinRe(); Save("Enabling");
            Faults?.Hit("recovery.after-enable");
            info = WinReInfo.Parse(recovery.WinReInfo());
            if (!info.Enabled || !info.PointsTo(request.DiskNumber, created.Number))
                throw new InvalidOperationException("WinRE 未啟用於新的復原分割區。");
            current = Read(); source = Source(current); created = New(current);
            if (source.Size != plan.SourceSize + request.Bytes || created is null || !PartitionRules.IsRecovery(created))
                throw new InvalidOperationException("最後磁碟配置讀回不符。");
            ScanSource(source.Number, source.Letter);
            store.Clear();
            return new(true, "復原分割區重建與擴大完成。" + " " + WinReFinalizer.Finish(recovery, false, progress), current, scans);
        }
        catch (Exception ex) when (!FaultPoints.IsSimulated(ex))
        {
            // A hash mismatch after the old recovery partition is gone must never be "fixed" by reagentc /enable.
            var keepDisabled = ex is WinReImageMismatchException { OriginalRecoveryIntact: false };
            if (keepDisabled) Log?.Invoke($"WINRE not re-enabled after image hash mismatch: {ex.Message}");
            var finalStatus = WinReFinalizer.Finish(recovery, restoreWinRe && !keepDisabled, progress);
            pending = pending with { Failure = ex.Message, FailureCode = ex is WinReImageMismatchException ? MergeFailure.WinReImageMismatch : MergeFailure.Stopped };
            try { store.Save(pending); } catch (Exception saveError) { finalStatus += $"; {saveError.Message}"; }
            try { progress?.Invoke($"RECOVERY STOP stage={pending.Stage} reason={ex.Message} {finalStatus}"); } catch { }
            return new(false, $"復原分割區重建停在 {PendingSummary.StageName(PendingSummary.Recovery, pending.Stage)}：{ex.Message}。可選擇繼續或重新啟用復原環境；{finalStatus}。", current, scans, true);
        }
    }
}
