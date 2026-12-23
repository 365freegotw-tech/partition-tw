using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PartitionTW.Core;

namespace PartitionTW.Worker.Storage;

// The raw layout buffer is preserved byte-for-byte except for the selected entry's offset,
// temporary GPT attributes and RewritePartition flag. Windows owns the on-disk GPT CRCs.
public sealed class WindowsMergeDevice : IMergeDevice
{
    public Action<string>? DiagnosticLog { get; init; }
    private const uint GetLayout = 0x00070050, SetLayout = 0x0007C054, UpdateProperties = 0x00070140;
    private const uint GetLength = 0x0007405C, LockVolume = 0x00090018, DismountVolume = 0x00090020, VolumeDiskExtents = 0x00560000;
    private const uint Read = 0x80000000, Write = 0x40000000, ShareReadWrite = 3, OpenExisting = 3;
    private const uint NoBuffering = 0x20000000, WriteThrough = 0x80000000;
    private const int HeaderBytes = 48, EntryBytes = 144;

    public DiskLayout ReadLayout(int disk)
    {
        using var handle = Open($@"\\.\PhysicalDrive{disk}", Read, 0);
        return Parse(ReadLayoutBytes(handle));
    }

    public IDisposable LockAndDismount(char letter)
    {
        SafeFileHandle? handle = null;
        try
        {
            handle = Open($@"\\.\{DriveLetter(letter)}:", Read | Write, 0);
            Control(handle, LockVolume, null, null);
            Control(handle, DismountVolume, null, null);
            return handle;
        }
        catch (Exception ex) { DiagnosticLog?.Invoke($"LOCK {letter} failed: {ex}"); handle?.Dispose(); throw; }
    }

    // Fenced partitions (Hidden + NoDefaultDriveLetter) have no drive letter, yet Windows can still mount NTFS on them
    // at boot. The device is opened by its live partition number; a volume GUID path is only a fallback. A handle is
    // locked only when its single disk extent matches the expected disk, offset and size exactly.
    public IDisposable LockAndDismountPartition(int disk, int partitionNumber, ulong expectedOffset, ulong expectedSize)
    {
        if (disk < 0 || partitionNumber < 1 || expectedSize == 0)
            throw new ArgumentOutOfRangeException(nameof(partitionNumber), "分割區位置不符合規則。");
        foreach (var path in PartitionPaths(disk, partitionNumber))
        {
            // Check the geometry on a query-only handle first, so non-matching volumes are never opened for writing.
            if (!Matches(path, disk, partitionNumber, expectedOffset, expectedSize, out _)) continue;
            SafeFileHandle handle;
            try { handle = Open(path, Read | Write, 0); }
            catch (IOException ex) { DiagnosticLog?.Invoke($"LOCK partition {disk}:{partitionNumber} open {path} failed: {ex.Message}"); continue; }
            string extent;
            try
            {
                if (!SingleExtent(handle, out var extentDisk, out var offset, out var size, out extent) ||
                    extentDisk != (uint)disk || offset != expectedOffset || size != expectedSize)
                {
                    DiagnosticLog?.Invoke($"LOCK partition {disk}:{partitionNumber} skipped {path} after reopen: {extent}");
                    handle.Dispose();
                    continue;
                }
            }
            catch { handle.Dispose(); throw; }
            try
            {
                Control(handle, LockVolume, null, null);
                Control(handle, DismountVolume, null, null);
            }
            catch (IOException ex)
            {
                DiagnosticLog?.Invoke($"LOCK partition {disk}:{partitionNumber} lock or dismount of {path} ({extent}) failed: {ex}");
                handle.Dispose();
                throw new IOException("暫時隱藏的資料槽正在被 Windows 或其他程式使用，無法鎖定。", ex);
            }
            DiagnosticLog?.Invoke($"LOCK partition {disk}:{partitionNumber} locked and dismounted {path} ({extent})");
            return handle;
        }
        DiagnosticLog?.Invoke($"LOCK partition {disk}:{partitionNumber} no volume matched disk={disk} offset={expectedOffset} size={expectedSize}");
        throw new IOException("找不到位置與大小相符的暫時隱藏資料槽。");
    }

    private bool Matches(string path, int disk, int partitionNumber, ulong expectedOffset, ulong expectedSize, out string extent)
    {
        SafeFileHandle handle;
        try { handle = Open(path, 0, 0); }
        catch (IOException ex) { extent = ""; DiagnosticLog?.Invoke($"LOCK partition {disk}:{partitionNumber} query {path} failed: {ex.Message}"); return false; }
        using (handle)
        {
            if (SingleExtent(handle, out var extentDisk, out var offset, out var size, out extent) &&
                extentDisk == (uint)disk && offset == expectedOffset && size == expectedSize) return true;
        }
        DiagnosticLog?.Invoke($"LOCK partition {disk}:{partitionNumber} skipped {path}: {extent}; expected disk={disk} offset={expectedOffset} size={expectedSize}");
        return false;
    }

    private IEnumerable<string> PartitionPaths(int disk, int partitionNumber)
    {
        yield return $@"\\?\GLOBALROOT\Device\Harddisk{disk}\Partition{partitionNumber}";
        var name = new char[1024];
        var find = FindFirstVolume(name, name.Length);
        if (find == new IntPtr(-1)) { DiagnosticLog?.Invoke($"LOCK partition volume enumeration failed: {Marshal.GetLastWin32Error()}"); yield break; }
        try
        {
            do
            {
                var volume = new string(name, 0, Array.IndexOf(name, '\0') is var end and >= 0 ? end : name.Length).TrimEnd('\\');
                if (volume.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) yield return volume;
            } while (FindNextVolume(find, name, name.Length));
        }
        finally { FindVolumeClose(find); }
    }

    // VOLUME_DISK_EXTENTS: DWORD count, padding, then DISK_EXTENT { DWORD disk; padding; INT64 offset; INT64 length }.
    private static bool SingleExtent(SafeFileHandle handle, out uint disk, out ulong offset, out ulong size, out string description)
    {
        disk = 0; offset = 0; size = 0;
        var buffer = new byte[8 + 24 * 16];
        if (!DeviceIoControl(handle, VolumeDiskExtents, null, 0, buffer, buffer.Length, out var returned, IntPtr.Zero))
        {
            description = $"extents unavailable error={Marshal.GetLastWin32Error()}";
            return false;
        }
        var count = BitConverter.ToUInt32(buffer, 0);
        if (returned < 32 || count != 1) { description = $"extents count={count} bytes={returned}"; return false; }
        disk = BitConverter.ToUInt32(buffer, 8);
        var start = BitConverter.ToInt64(buffer, 16);
        var length = BitConverter.ToInt64(buffer, 24);
        if (start < 0 || length <= 0) { description = $"extent disk={disk} offset={start} size={length}"; return false; }
        offset = (ulong)start; size = (ulong)length;
        description = $"extent disk={disk} offset={offset} size={size}";
        return true;
    }

    public Stream OpenDisk(int disk)
    {
        var handle = Open($@"\\.\PhysicalDrive{disk}", Read | Write, NoBuffering | WriteThrough);
        try
        {
            var bytes = new byte[8];
            Control(handle, GetLength, null, bytes);
            return new AlignedDiskStream(handle, BitConverter.ToInt64(bytes));
        }
        catch { handle.Dispose(); throw; }
    }

    public void SetPartition(int disk, LayoutPartition expected, ulong offset, ulong attributes)
    {
        using var handle = Open($@"\\.\PhysicalDrive{disk}", Read | Write, 0);
        var raw = ReadLayoutBytes(handle);
        var before = Parse(raw);
        var found = before.Partitions.SingleOrDefault(x => x.Id == expected.Id);
        if (found is null || found.Number != expected.Number || found.Offset != expected.Offset || found.Size != expected.Size ||
            found.Type != expected.Type || found.Attributes != expected.Attributes || found.Name != expected.Name)
            throw new InvalidOperationException("寫入前分割表欄位與預期不符。");
        var index = Enumerable.Range(0, BitConverter.ToInt32(raw, 4))
            .Single(i => new Guid(raw.AsSpan(HeaderBytes + i * EntryBytes + 48, 16)) == expected.Id);
        var position = HeaderBytes + index * EntryBytes;
        BitConverter.GetBytes(checked((long)offset)).CopyTo(raw, position + 8);
        BitConverter.GetBytes(attributes).CopyTo(raw, position + 64);
        raw[position + 28] = 1;
        Control(handle, SetLayout, raw, null);
        Control(handle, UpdateProperties, null, null);
        var after = Parse(ReadLayoutBytes(handle));
        var changed = after.Partitions.SingleOrDefault(x => x.Id == expected.Id);
        if (changed is null || changed.Offset != offset || changed.Size != expected.Size || changed.Type != expected.Type ||
            changed.Attributes != attributes || changed.Name != expected.Name ||
            !after.Partitions.Where(x => x.Id != expected.Id).Select(x => x with { Number = 0 })
                .SequenceEqual(before.Partitions.Where(x => x.Id != expected.Id).Select(x => x with { Number = 0 })))
            throw new IOException("分割表更新後讀回欄位不符，已停止。");
    }

    private static char DriveLetter(char letter) => char.ToUpperInvariant(letter) is var upper and >= 'A' and <= 'Z'
        ? upper : throw new ArgumentException("磁碟代號不符合規則。");

    public string LockFailureDetails(char letter)
    {
        try
        {
            var upper = DriveLetter(letter);
            var psi = AppState.PowerShell();
            psi.RedirectStandardOutput = true;
            psi.ArgumentList.Add("-NoProfile"); psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add($"Get-CimInstance Win32_Process | Where-Object {{ $_.CommandLine -like '*{upper}:\\*' }} | Select-Object -First 8 -Property Name,ProcessId | ForEach-Object {{ $_.Name + \"`t\" + $_.ProcessId }}");
            using var p = new Process { StartInfo = psi };
            if (!p.Start() || !p.WaitForExit(5000)) { try { p.Kill(); } catch { } DiagnosticLog?.Invoke($"LOCK {letter} process lookup timed out"); return ""; }
            var output = p.StandardOutput.ReadToEnd().Trim();
            DiagnosticLog?.Invoke($"LOCK {letter} process lookup exit={p.ExitCode}: {output}");
            return string.Join("、", output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Split('\t')[0].Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) { DiagnosticLog?.Invoke($"LOCK {letter} process lookup failed: {ex}"); return ""; }
    }

    private static byte[] ReadLayoutBytes(SafeFileHandle handle)
    {
        for (var size = 4096; size <= 1024 * 1024; size *= 2)
        {
            var buffer = new byte[size];
            if (DeviceIoControl(handle, GetLayout, null, 0, buffer, buffer.Length, out var returned, IntPtr.Zero))
            {
                if (returned < HeaderBytes) throw new InvalidDataException("Windows 回傳的磁碟布局過短。");
                var count = BitConverter.ToInt32(buffer, 4);
                if (count < 0 || count > 4096 || HeaderBytes + count * EntryBytes > returned)
                    throw new InvalidDataException("Windows 回傳的分割表長度不符。");
                return buffer[..returned];
            }
            var error = Marshal.GetLastWin32Error();
            if (error is not (122 or 234)) throw new Win32Exception(error, "讀取磁碟布局失敗");
        }
        throw new InvalidDataException("分割表超過允許大小。");
    }

    private static DiskLayout Parse(byte[] raw)
    {
        if (BitConverter.ToInt32(raw, 0) != 1) throw new NotSupportedException("目前搬移僅支援 GPT 基本磁碟。");
        var diskId = new Guid(raw.AsSpan(8, 16));
        var count = BitConverter.ToInt32(raw, 4);
        var parts = new List<LayoutPartition>(count);
        for (var i = 0; i < count; i++)
        {
            var at = HeaderBytes + i * EntryBytes;
            if (BitConverter.ToInt32(raw, at) != 1) continue;
            var length = BitConverter.ToInt64(raw, at + 16);
            if (length <= 0) continue;
            var name = Encoding.Unicode.GetString(raw, at + 72, 72).TrimEnd('\0');
            parts.Add(new(BitConverter.ToInt32(raw, at + 24), checked((ulong)BitConverter.ToInt64(raw, at + 8)),
                (ulong)length, new Guid(raw.AsSpan(at + 48, 16)), new Guid(raw.AsSpan(at + 32, 16)),
                BitConverter.ToUInt64(raw, at + 64), name));
        }
        return new(diskId, parts);
    }

    private static SafeFileHandle Open(string path, uint access, uint flags)
    {
        var handle = CreateFile(path, access, ShareReadWrite, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new IOException($"無法開啟 {path}：{new Win32Exception(error).Message} ({error})"); }
        return handle;
    }

    private static void Control(SafeFileHandle handle, uint code, byte[]? input, byte[]? output)
    {
        if (!DeviceIoControl(handle, code, input, input?.Length ?? 0, output, output?.Length ?? 0, out _, IntPtr.Zero))
            throw new IOException($"Windows 磁碟控制碼 0x{code:X} 失敗：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[]? input, int inputBytes, byte[]? output, int outputBytes, out int returned, IntPtr overlapped);
    [DllImport("kernel32.dll", EntryPoint = "FindFirstVolumeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstVolume(char[] name, int length);
    [DllImport("kernel32.dll", EntryPoint = "FindNextVolumeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextVolume(IntPtr find, char[] name, int length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindVolumeClose(IntPtr find);

    private sealed class AlignedDiskStream(SafeFileHandle handle, long length) : Stream
    {
        private readonly IntPtr buffer = VirtualAlloc(IntPtr.Zero, 64 * 1024 * 1024, 0x3000, 0x04);
        private long position;
        private bool disposed;
        public override bool CanRead => !disposed;
        public override bool CanSeek => !disposed;
        public override bool CanWrite => !disposed;
        public override long Length => length;
        public override long Position { get => position; set { if (value < 0 || value > length) throw new ArgumentOutOfRangeException(nameof(value)); position = value; } }
        public override int Read(byte[] bytes, int offset, int count) => Read(bytes.AsSpan(offset, count));
        public override int Read(Span<byte> bytes)
        {
            Check(bytes.Length);
            SeekNative();
            if (!ReadFile(handle, buffer, bytes.Length, out var read, IntPtr.Zero)) ThrowIo("原始磁碟讀取");
            var copy = new byte[read]; Marshal.Copy(buffer, copy, 0, read); copy.AsSpan().CopyTo(bytes);
            position += read; return read;
        }
        public override void Write(byte[] bytes, int offset, int count) => Write(bytes.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> bytes)
        {
            Check(bytes.Length);
            Marshal.Copy(bytes.ToArray(), 0, buffer, bytes.Length);
            SeekNative();
            if (!WriteFile(handle, buffer, bytes.Length, out var written, IntPtr.Zero) || written != bytes.Length) ThrowIo("原始磁碟寫入");
            position += written;
        }
        public override void Flush() { if (!FlushFileBuffers(handle)) ThrowIo("原始磁碟同步"); }
        public override long Seek(long offset, SeekOrigin origin) { Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => position + offset, _ => length + offset }; return position; }
        public override void SetLength(long value) => throw new NotSupportedException();
        private void Check(int bytes)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (buffer == IntPtr.Zero || bytes < 0 || bytes > 64 * 1024 * 1024 || position % 4096 != 0 || bytes % 4096 != 0 || position + bytes > length)
                throw new IOException("原始 I/O 必須以 4 KiB 對齊且不超出磁碟容量。");
        }
        private void SeekNative() { if (!SetFilePointerEx(handle, position, out _, 0)) ThrowIo("原始磁碟定位"); }
        protected override void Dispose(bool disposing)
        {
            if (!disposed) { disposed = true; if (buffer != IntPtr.Zero) VirtualFree(buffer, 0, 0x8000); handle.Dispose(); }
            base.Dispose(disposing);
        }
        private static void ThrowIo(string operation) => throw new IOException($"{operation}失敗：{new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr VirtualAlloc(IntPtr address, nuint size, uint allocationType, uint protect);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool VirtualFree(IntPtr address, nuint size, uint freeType);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetFilePointerEx(SafeFileHandle handle, long distance, out long newPosition, uint moveMethod);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(SafeFileHandle handle, IntPtr buffer, int length, out int read, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteFile(SafeFileHandle handle, IntPtr buffer, int length, out int written, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool FlushFileBuffers(SafeFileHandle handle);
    }
}
