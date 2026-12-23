namespace PartitionTW.Core;

// ExistingOffsets lists the start of every partition on the disk right before the "Creating" stage was
// saved. If power is lost after New-Partition but before "Created" is saved, resume adopts the single
// new partition only when nothing else on the disk changed (see OperationRunner.Recover).
public sealed record PendingCreate(OperationRequest Request, ulong OriginalSize, ulong SourceOffset, char? SourceLetter, string Stage,
    int? CreatedPartition = null, string? DiskIdentity = null, IReadOnlyList<ulong>? ExistingOffsets = null);

public interface IPendingCreateStore
{
    PendingCreate? Load();
    void Save(PendingCreate pending);
    void Clear();
}
