using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PartitionTW.Worker.Storage;

// Durability barrier for the staged winre.wim (System32\Recovery) before the old recovery partition is deleted.
// reagentc /disable and the bridge copy write the 500 MB image through the file cache; reading it back for the
// SHA-256 check can be served from memory. A power loss shortly after the old partition was deleted left a
// corrupt staged image on a Windows 10 VM, so the data and NTFS metadata are forced to disk first.
//
// 1. The image itself: opened for write access and flushed with FlushFileBuffers. A read-only attribute, an ACL or
//    another program's share mode can refuse write access; that is recorded and step 2 still covers the data.
// 2. The system volume (\\.\C:): opened with GENERIC_WRITE and shared read/write, without FSCTL_LOCK_VOLUME or
//    FSCTL_DISMOUNT_VOLUME, then FlushFileBuffers. On a volume handle this flushes every file on the volume and the
//    file system metadata (administrators only). The running Windows volume stays online.
// Any FlushFileBuffers failure, or failing to open the volume, throws: the caller does not delete the partition.
internal static class StagedWinReFlush
{
    private const uint GenericWrite = 0x40000000, ShareRead = 1, ShareWrite = 2, ShareDelete = 4, OpenExisting = 3;
    private const int AccessDenied = 5, SharingViolation = 32;

    public static string Flush(string systemDirectory)
    {
        var root = Path.GetPathRoot(systemDirectory);
        if (root is not { Length: >= 2 } || root[1] != ':' || !char.IsAsciiLetter(root[0]))
            throw new IOException($"系統槽代號無法確認：{systemDirectory}");
        var drive = char.ToUpperInvariant(root[0]);
        var image = Path.Combine(systemDirectory, "Recovery", "winre.wim");
        string file;
        using (var handle = CreateFile(image, GenericWrite, ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero))
        {
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                if (error is not (AccessDenied or SharingViolation))
                    throw new IOException($"無法開啟 {image}：{new Win32Exception(error).Message} ({error})");
                file = $"open-refused({error})";
            }
            else
            {
                if (!FlushFileBuffers(handle)) Fail($"FlushFileBuffers {image}");
                file = "flushed";
            }
        }
        var path = $@"\\.\{drive}:";
        using (var volume = CreateFile(path, GenericWrite, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero))
        {
            if (volume.IsInvalid) Fail($"開啟 {path}");
            if (!FlushFileBuffers(volume)) Fail($"FlushFileBuffers {path}");
        }
        return $"volume={drive}: file={file}";
    }

    private static void Fail(string what)
    {
        var error = Marshal.GetLastWin32Error();
        throw new IOException($"{what} 失敗：{new Win32Exception(error).Message} ({error})");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushFileBuffers(SafeFileHandle handle);
}
