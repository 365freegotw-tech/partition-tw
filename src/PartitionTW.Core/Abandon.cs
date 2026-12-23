namespace PartitionTW.Core;

// The only situations in which a pending record may be discarded (design §5.6).
public enum AbandonCase
{
    None = 0,
    DiskMissing = 1,              // The recorded disk (GPT GUID or identity) is no longer present.
    NoRawWrites = 2,              // Merge: no raw byte written, every moved partition still at its original start.
    CreateNotStarted = 3,         // Create: still at ShrinkStarted/Shrunk and no new partition exists.
    CompletedWithScanIssues = 4   // Merge finished; only the final read-only scan reported problems.
}

public sealed record AbandonDecision(bool Allowed, AbandonCase Case, string Reason)
{
    public static AbandonDecision Allow(AbandonCase kind) => new(true, kind, "");
    public static AbandonDecision Deny(string reason) => new(false, AbandonCase.None, reason);
}
