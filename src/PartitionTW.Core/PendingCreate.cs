namespace PartitionTW.Core;

public sealed record PendingCreate(OperationRequest Request, ulong OriginalSize, ulong SourceOffset, char? SourceLetter, string Stage, int? CreatedPartition = null, string? DiskIdentity = null);

public interface IPendingCreateStore
{
    PendingCreate? Load();
    void Save(PendingCreate pending);
    void Clear();
}
