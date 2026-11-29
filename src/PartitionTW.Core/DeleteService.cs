namespace PartitionTW.Core;

public static class ConfirmationRules
{
    public static bool MatchesTarget(Confirmation confirmation, PartitionInfo target) =>
        confirmation.BackedUp && !string.IsNullOrWhiteSpace(confirmation.TargetText) &&
        (string.Equals(confirmation.TargetText.Trim().TrimEnd(':'), target.Letter?.ToString(), StringComparison.OrdinalIgnoreCase) ||
         !string.IsNullOrWhiteSpace(target.Label) && string.Equals(confirmation.TargetText.Trim(), target.Label, StringComparison.OrdinalIgnoreCase));
}

internal sealed class DeleteService(IStorageProvider provider, char? systemDrive)
{
    public RunResult Execute(StorageSnapshot current, OperationRequest request, IReadOnlyList<ScanResult> scans, Func<StorageSnapshot> readTarget, Action<string>? progress = null)
    {
        var check = PartitionRules.Check(current, request, systemDrive);
        if (request.Kind != Operation.Delete || !check.Allowed) return new(false, check.Reason, current);
        progress?.Invoke("刪除分割區");
        provider.Delete(request.DiskNumber, request.SourcePartition);
        var after = readTarget();
        if (after.Disks.SingleOrDefault(x => x.Number == request.DiskNumber) is not { ProbeError: null })
            return new(false, "刪除後讀回狀態無法確認，請重新整理。", after, scans);
        if (after.Partitions.Any(x => x.DiskNumber == request.DiskNumber && x.Number == request.SourcePartition))
            return new(false, "刪除後讀回仍有該分割區，請重新整理。", after, scans);
        return new(true, "刪除完成。", after, scans);
    }
}
