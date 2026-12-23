using System.Security.Cryptography;

namespace PartitionTW.Core;

public sealed record CopiedChunk(ulong Source, ulong Destination, int Length, string Sha256);
public sealed record MoveJournal(string DiskIdentity, ulong Source, ulong Destination, ulong Size, int ChunkBytes,
    IReadOnlyList<CopiedChunk> Completed, CopiedChunk? Staged = null);

// The journal and the staged chunk (raw disk bytes) are stored only through IStateArea, which in the
// worker is the administrator-only state directory. The journal is replaced atomically inside a
// SHA-256 envelope; the staged chunk is one fixed file rewritten in place and zeroed before deletion.
public sealed class MoveEngine(IStateArea area)
{
    public const string JournalName = "move-journal.json";
    public const string StageName = "move-stage.bin";
    public const string Schema = "partitiontw.move-journal";
    internal IFaultPoint? Faults { get; set; }

    public MoveJournal? Load()
    {
        if (area.Read(JournalName) is not { } data) return null;
        var journal = StateEnvelope.Open<MoveJournal>(data, Schema, StateValidation.Check, out var legacy);
        if (legacy) Save(journal);
        return journal;
    }

    private void Save(MoveJournal journal) => area.Write(JournalName, StateEnvelope.Seal(Schema, journal));

    private static byte[] ReadAt(Stream disk, ulong offset, int length)
    {
        disk.Position = checked((long)offset);
        var data = new byte[length];
        disk.ReadExactly(data);
        return data;
    }
    private static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data));

    // afterChunk runs at every chunk boundary (journal "Completed" already saved) with the number of
    // completed chunks; it may throw MovePausedException to stop safely before the next raw write.
    public MoveJournal CopyRight(Stream disk, string diskIdentity, ulong source, ulong destination, ulong size,
        int chunkBytes = 8 * 1024 * 1024, Action<ulong, ulong>? progress = null, Action<int>? afterChunk = null)
    {
        if (!disk.CanRead || !disk.CanWrite || !disk.CanSeek || source % PartitionRules.MiB != 0 ||
            destination <= source || destination % PartitionRules.MiB != 0 || size == 0 || size % PartitionRules.MiB != 0 ||
            chunkBytes < (int)PartitionRules.MiB || chunkBytes > 64 * (int)PartitionRules.MiB || chunkBytes % (int)PartitionRules.MiB != 0 ||
            string.IsNullOrWhiteSpace(diskIdentity) || destination > (ulong)disk.Length || size > (ulong)disk.Length - destination)
            throw new ArgumentException("搬移範圍、磁碟識別或區塊大小不符。只能將 1 MiB 對齊的分割區向右搬移。");
        var journal = Load() ?? new MoveJournal(diskIdentity, source, destination, size, chunkBytes, []);
        if (journal.DiskIdentity != diskIdentity || journal.Source != source || journal.Destination != destination ||
            journal.Size != size || journal.ChunkBytes != chunkBytes)
            throw new InvalidOperationException("搬移日誌與目前磁碟或分割區不符，已停止。");
        var count = checked((int)(size / (ulong)chunkBytes + (size % (ulong)chunkBytes == 0 ? 0UL : 1UL)));
        if (journal.Completed.Count > count) throw new InvalidDataException("搬移日誌的進度超出範圍。");
        if (journal.Completed.Count == count && journal.Staged is not null)
            throw new InvalidDataException("搬移日誌格式錯誤。");
        for (var i = 0; i < journal.Completed.Count; i++)
        {
            var expected = Chunk(i);
            if (journal.Completed[i] != expected with { Sha256 = journal.Completed[i].Sha256 } ||
                !string.Equals(Hash(ReadAt(disk, expected.Destination, expected.Length)), journal.Completed[i].Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("已完成區塊的雜湊不符，已停止續做。");
        }
        while (journal.Completed.Count < count)
        {
            var chunk = Chunk(journal.Completed.Count);
            byte[] data;
            if (journal.Staged is not null)
            {
                var staged = journal.Staged.Source == chunk.Source && journal.Staged.Destination == chunk.Destination &&
                    journal.Staged.Length == chunk.Length ? area.Read(StageName) : null;
                data = staged ?? throw new InvalidDataException("暫存區塊與日誌不符，已停止。");
                if (data.Length != chunk.Length || !string.Equals(Hash(data), journal.Staged.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("暫存區塊雜湊不符，已停止。");
            }
            else
            {
                data = ReadAt(disk, chunk.Source, chunk.Length);
                chunk = chunk with { Sha256 = Hash(data) };
                // Staged is null in the saved journal, so a torn in-place rewrite is never trusted.
                area.OverwriteInPlace(StageName, data);
                Faults?.Hit("move.after-stage-write");
                journal = journal with { Staged = chunk };
                Save(journal);
                Faults?.Hit("move.after-journal-staged");
            }
            disk.Position = checked((long)chunk.Destination);
            if (Faults is not null && data.Length >= 2 * 4096)
            {
                // Test-only path: persist the first half of the chunk, then lose power.
                var half = data.Length / 2 / 4096 * 4096;
                disk.Write(data.AsSpan(0, half));
                disk.Flush();
                Faults.Hit("move.disk-write.partial");
                disk.Write(data.AsSpan(half));
            }
            else disk.Write(data);
            disk.Flush();
            if (disk is FileStream file) file.Flush(true);
            Faults?.Hit("move.after-disk-write");
            if (!string.Equals(Hash(ReadAt(disk, chunk.Destination, chunk.Length)), journal.Staged!.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("寫入後區塊雜湊不符，已停止。");
            Faults?.Hit("move.after-verify");
            journal = journal with { Completed = [.. journal.Completed, journal.Staged], Staged = null };
            Save(journal);
            Faults?.Hit("move.after-journal-completed");
            progress?.Invoke((ulong)journal.Completed.Count * (ulong)chunkBytes > size ? size : (ulong)journal.Completed.Count * (ulong)chunkBytes, size);
            if (journal.Completed.Count < count) afterChunk?.Invoke(journal.Completed.Count);
        }
        // Keep the journal until the partition table and filesystem checks are complete.
        return journal;

        CopiedChunk Chunk(int index)
        {
            var remaining = size - (ulong)index * (ulong)chunkBytes;
            var length = (int)Math.Min((ulong)chunkBytes, remaining);
            var offset = remaining - (ulong)length;
            return new(source + offset, destination + offset, length, "");
        }
    }

    // True when no raw byte of this move has been written yet (abandon is allowed only then).
    public bool HasNoRawWrites()
    {
        var journal = Load();
        return journal is null || journal.Completed.Count == 0 && journal.Staged is null;
    }

    public void Clear()
    {
        area.ZeroAndDelete(StageName);
        area.Delete(JournalName);
    }
}
