using System.Security.Cryptography;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.ComponentModel;

namespace PartitionTW.Core;

public sealed record CopiedChunk(ulong Source, ulong Destination, int Length, string Sha256);
public sealed record MoveJournal(string DiskIdentity, ulong Source, ulong Destination, ulong Size, int ChunkBytes,
    IReadOnlyList<CopiedChunk> Completed, CopiedChunk? Staged = null);

public sealed class MoveEngine(string journalDirectory)
{
    private string JournalPath => Path.Combine(journalDirectory, "move-journal.json");
    private string StagePath => Path.Combine(journalDirectory, "move-stage.bin");

    public MoveJournal? Load() => File.Exists(JournalPath)
        ? JsonSerializer.Deserialize<MoveJournal>(File.ReadAllText(JournalPath)) ?? throw new InvalidDataException("搬移日誌格式錯誤。")
        : null;

    private void Save(MoveJournal journal)
    {
        Directory.CreateDirectory(journalDirectory);
        var temp = JournalPath + ".new";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, journal);
            file.Flush(true);
        }
        if (OperatingSystem.IsWindows())
        {
            if (!MoveFileEx(temp, JournalPath, 0x1 | 0x8))
                throw new IOException("搬移紀錄無法更新，請重新開機後繼續。", new Win32Exception(Marshal.GetLastWin32Error()));
        }
        else File.Move(temp, JournalPath, true);
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string from, string to, uint flags);

    private static byte[] ReadAt(Stream disk, ulong offset, int length)
    {
        disk.Position = checked((long)offset);
        var data = new byte[length];
        disk.ReadExactly(data);
        return data;
    }
    private static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data));

    public MoveJournal CopyRight(Stream disk, string diskIdentity, ulong source, ulong destination, ulong size,
        int chunkBytes = 8 * 1024 * 1024, Action<ulong, ulong>? progress = null)
    {
        if (!disk.CanRead || !disk.CanWrite || !disk.CanSeek || source % PartitionRules.MiB != 0 ||
            destination <= source || destination % PartitionRules.MiB != 0 || size == 0 || size % PartitionRules.MiB != 0 ||
            chunkBytes < (int)PartitionRules.MiB || chunkBytes > 64 * (int)PartitionRules.MiB || chunkBytes % (int)PartitionRules.MiB != 0 ||
            string.IsNullOrWhiteSpace(diskIdentity) || destination > (ulong)disk.Length || size > (ulong)disk.Length - destination)
            throw new ArgumentException("搬移範圍、磁碟識別或區塊大小不符。只能將 1 MiB 對齊的分割區向右搬移。");
        var journal = Load() ?? new MoveJournal(diskIdentity, source, destination, size, chunkBytes, []);
        if (journal.Completed is null) throw new InvalidDataException("搬移日誌格式錯誤。");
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
                Hash(ReadAt(disk, expected.Destination, expected.Length)) != journal.Completed[i].Sha256)
                throw new InvalidDataException("已完成區塊的雜湊不符，已停止續做。");
        }
        while (journal.Completed.Count < count)
        {
            var chunk = Chunk(journal.Completed.Count);
            byte[] data;
            if (journal.Staged is not null)
            {
                if (journal.Staged.Source != chunk.Source || journal.Staged.Destination != chunk.Destination ||
                    journal.Staged.Length != chunk.Length || !File.Exists(StagePath))
                    throw new InvalidDataException("暫存區塊與日誌不符，已停止。");
                data = File.ReadAllBytes(StagePath);
                if (data.Length != chunk.Length || Hash(data) != journal.Staged.Sha256)
                    throw new InvalidDataException("暫存區塊雜湊不符，已停止。");
            }
            else
            {
                data = ReadAt(disk, chunk.Source, chunk.Length);
                chunk = chunk with { Sha256 = Hash(data) };
                Directory.CreateDirectory(journalDirectory);
                using (var stage = new FileStream(StagePath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    stage.Write(data);
                    stage.Flush(true);
                }
                journal = journal with { Staged = chunk };
                Save(journal);
            }
            disk.Position = checked((long)chunk.Destination);
            disk.Write(data);
            disk.Flush();
            if (disk is FileStream file) file.Flush(true);
            if (Hash(ReadAt(disk, chunk.Destination, chunk.Length)) != journal.Staged!.Sha256)
                throw new IOException("寫入後區塊雜湊不符，已停止。");
            journal = journal with { Completed = [.. journal.Completed, journal.Staged], Staged = null };
            Save(journal);
            File.Delete(StagePath);
            progress?.Invoke((ulong)journal.Completed.Count * (ulong)chunkBytes > size ? size : (ulong)journal.Completed.Count * (ulong)chunkBytes, size);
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

    public void Clear()
    {
        File.Delete(JournalPath);
        File.Delete(StagePath);
    }
}
