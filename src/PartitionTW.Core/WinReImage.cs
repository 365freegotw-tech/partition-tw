using System.Diagnostics;
using System.Text.RegularExpressions;

namespace PartitionTW.Core;

// OriginalRecoveryIntact is true only when the old recovery partition has not been deleted yet, so turning
// WinRE back on points at that intact partition. Otherwise WinRE must stay disabled: re-enabling would register
// an image whose hash does not match, and reagentc /enable then deletes the staged copy.
public sealed class WinReImageMismatchException(string message, bool originalRecoveryIntact = false) : InvalidOperationException(message)
{
    public bool OriginalRecoveryIntact { get; } = originalRecoveryIntact;
}

// G4: winre.wim is compared by SHA-256, not by size, before the old recovery partition is deleted and
// after it is copied to the new one. The staged copy in System32\Recovery is never deleted by PartitionTW.
public static class WinReImage
{
    public const string StagedCorrupt = "C 槽暫放的 winre.wim 與原始映像不符（可能因斷電而損毀）；已停止，不會複製或啟用。";
    public const string FlushFailed = "無法確認 C 槽暫放的 winre.wim 已寫入磁碟；已停止，未刪除復原分割區。";
    public const string Guidance = "你的資料不受影響。Windows 復原環境暫時停用，映像檔保存在 C:\\Windows\\System32\\Recovery\\winre.wim，請勿刪除。請先按「只重試啟用 WinRE」；若仍失敗，可用系統管理員命令提示字元執行 reagentc /enable。";
    private static readonly Regex Hex64 = new("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant);

    public static string Location(int disk, int partition) => $@"\\?\GLOBALROOT\device\harddisk{disk}\partition{partition}\Recovery\WindowsRE";

    public static string? Normalize(string? hash) => hash is not null && Hex64.IsMatch(hash.Trim()) ? hash.Trim().ToLowerInvariant() : null;

    public static bool Same(string? a, string? b) => Normalize(a) is { } x && Normalize(b) is { } y && x == y;

    // Staged copy (System32\Recovery\winre.wim) versus the image measured before WinRE was disabled.
    // originalRecoveryIntact: the old recovery partition still exists (see WinReImageMismatchException).
    public static void VerifyStaged(IRecoveryProvider recovery, ulong expectedBytes, string? expectedSha256, int disk, int oldPartition, Action<string>? log,
        bool originalRecoveryIntact)
    {
        if (recovery.WinReImageSize("") != expectedBytes)
            throw new WinReImageMismatchException("C 槽暫放的 winre.wim 大小不符；不會刪除復原分割區。", originalRecoveryIntact);
        var expected = Normalize(expectedSha256);
        if (expected is null)
        {
            // Record written by 0.3.2 (no hash): compare with the image still on the old partition when it is there.
            try { expected = Normalize(recovery.WinReImageSha256(Location(disk, oldPartition))); }
            catch (Exception ex) when (!FaultPoints.IsSimulated(ex)) { log?.Invoke($"WINRE legacy record: original image not readable ({ex.Message}); size check only"); }
        }
        if (expected is not null && !Same(recovery.WinReImageSha256(""), expected))
            throw new WinReImageMismatchException("C 槽暫放的 winre.wim 雜湊不符；不會刪除復原分割區。", originalRecoveryIntact);
    }

    // Durability barrier before the old recovery partition is deleted: the staged copy was written through the
    // file cache, and VerifyStaged may have read it back from memory. Any flush failure stops (fail-closed).
    public static void FlushStaged(IRecoveryProvider recovery, Action<string>? log)
    {
        var watch = Stopwatch.StartNew();
        string detail;
        try { detail = recovery.FlushStagedWinRe(); }
        catch (Exception ex) when (!FaultPoints.IsSimulated(ex))
        {
            log?.Invoke($"WINRE flush elapsed_ms={watch.ElapsedMilliseconds} result=failed error={ex.Message}");
            throw new IOException(FlushFailed, ex);
        }
        log?.Invoke($"WINRE flush {detail} elapsed_ms={watch.ElapsedMilliseconds} result=ok");
    }

    // Before the staged copy is copied to a new recovery partition, or enabled after the old partition is gone:
    // a power loss can leave it corrupt even though it passed VerifyStaged. Records without a hash skip this check.
    public static void VerifyStagedBeforeUse(IRecoveryProvider recovery, ulong expectedBytes, string? expectedSha256)
    {
        if (Normalize(expectedSha256) is not { } expected) return;
        if (expectedBytes > 0 && recovery.WinReImageSize("") != expectedBytes || !Same(recovery.WinReImageSha256(""), expected))
            throw new WinReImageMismatchException(StagedCorrupt);
    }

    // Copy registered on the new recovery partition versus the measured image.
    public static void VerifyCopy(IRecoveryProvider recovery, string? expectedSha256, int disk, int partition)
    {
        if (Normalize(expectedSha256) is not { } expected) return;
        if (!Same(recovery.WinReImageSha256(Location(disk, partition)), expected))
            throw new WinReImageMismatchException("新復原分割區上的 winre.wim 雜湊不符，未啟用。");
    }
}
