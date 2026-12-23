using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PartitionTW.Core;

// Handle-based NTFS implementation. Every open uses FILE_FLAG_OPEN_REPARSE_POINT so the final
// component is never followed, and ownership/DACL/attributes are read from the opened handle
// (GetFileInformationByHandle + GetKernelObjectSecurity), so the object checked is the object used.
[SupportedOSPlatform("windows")]
public sealed class WindowsStateFileSystem : IStateFileSystem
{
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, Delete = 0x00010000, ReadControl = 0x00020000;
    private const uint Synchronize = 0x00100000, FileReadAttributes = 0x80, FileAppendData = 0x4;
    private const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4;
    private const uint CreateNew = 1, OpenExisting = 3, OpenAlways = 4;
    private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000, WriteThrough = 0x80000000;
    private const uint AttributeDirectory = 0x10, AttributeReparsePoint = 0x400;
    private const uint OwnerInformation = 1, GroupInformation = 2, DaclInformation = 4;
    private const uint MoveReplaceExisting = 0x1, MoveWriteThrough = 0x8;
    private const int ErrorFileNotFound = 2, ErrorPathNotFound = 3, ErrorAccessDenied = 5, ErrorDirNotEmpty = 145, ErrorInvalidOwner = 1307;
    // New files get an explicit owner and their own protected DACL (inheritance disabled,
    // SYSTEM and Administrators only) instead of relying on inheritance from the directory.
    private const string FileSddl = StateAclPolicy.ProtectedFileSddl;
    private readonly Action<int> delay;

    public WindowsStateFileSystem() : this(Thread.Sleep) { }

    internal WindowsStateFileSystem(Action<int> delay) => this.delay = delay;

    public StateObject? Inspect(string path)
    {
        var handle = CreateFileW(path, ReadControl | FileReadAttributes, ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        using (handle)
        {
            if (!handle.IsInvalid) return Describe(handle);
            var error = Marshal.GetLastWin32Error();
            if (error is ErrorFileNotFound or ErrorPathNotFound) return null;
            // An object whose owner denied administrators even READ_CONTROL is reported with an
            // empty descriptor; the strict policy then treats it as untrusted.
            if (error == ErrorAccessDenied) return new(true, false, "");
            throw new IOException("狀態資料無法開啟。", new Win32Exception(error));
        }
    }

    public void CreateDirectory(string path, string sddl)
    {
        if (CreateWithSecurity(path, sddl)) return;
        // Some systems do not let the elevated token assign BUILTIN\Administrators as owner at
        // creation time; fall back to the token default owner and let the strict check decide.
        var withoutOwner = sddl[sddl.IndexOf("D:", StringComparison.Ordinal)..];
        if (!CreateWithSecurity(path, withoutOwner))
            throw new IOException("無法建立受保護的狀態資料夾。", new Win32Exception(Marshal.GetLastWin32Error()));

        static bool CreateWithSecurity(string path, string sddl)
        {
            using var descriptor = SecurityDescriptor.FromSddl(sddl);
            var attributes = descriptor.Attributes();
            if (CreateDirectoryW(path, ref attributes)) return true;
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorInvalidOwner) return false;
            throw new IOException("無法建立受保護的狀態資料夾。", new Win32Exception(error));
        }
    }

    public byte[]? ReadFile(string path, Func<StateObject, string?> verify)
    {
        using var handle = Open(path, GenericRead | ReadControl, ShareRead, OpenExisting, OpenReparsePoint, null, allowMissing: true);
        if (handle is null) return null;
        if (verify(Describe(handle)) is not null) return null;
        using var stream = new FileStream(handle, FileAccess.Read, 1, false);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    public void WriteFileAtomic(string path, ReadOnlySpan<byte> data, string? fileSddl = null)
    {
        const string updateError = "狀態檔無法更新，請重新開機後繼續。";
        var temporary = path + ".new";
        DeleteFile(temporary);
        using (var handle = Open(temporary, GenericWrite | ReadControl, 0, CreateNew, WriteThrough | OpenReparsePoint, fileSddl ?? FileSddl, allowMissing: false)!)
        using (var stream = new FileStream(handle, FileAccess.Write, 1, false))
        {
            stream.Write(data);
            stream.Flush(true);
        }
        StateRetry.Run(retrying =>
        {
            // Recheck the destination after yielding to another process during backoff.
            if (retrying)
            {
                SafeFileHandle? destination;
                try
                {
                    destination = Open(path, ReadControl | FileReadAttributes, ShareRead | ShareWrite | ShareDelete, OpenExisting, BackupSemantics | OpenReparsePoint, null, allowMissing: true);
                }
                catch (IOException error) when (error.InnerException is Win32Exception win32)
                {
                    return new IOException(updateError, win32);
                }
                using (destination)
                {
                    if (destination is not null && (fileSddl == StatusAcl.FileSddl ? StateAclPolicy.CheckStatus(Describe(destination), false) : StateAclPolicy.Check(Describe(destination), false)) is { } problem)
                        throw new StateSecurityException($"狀態檔安全檢查未通過（{problem}），已拒絕覆寫。");
                }
            }
            return MoveFileExW(temporary, path, MoveReplaceExisting | MoveWriteThrough) ? null
                : new IOException(updateError, new Win32Exception(Marshal.GetLastWin32Error()));
        }, delay);
    }

    public void AppendFile(string path, ReadOnlySpan<byte> data, Func<StateObject, string?> verify, string fileSddl)
    {
        // OPEN_ALWAYS: fileSddl is applied only when the file is created; an existing file is checked by handle.
        using var handle = Open(path, FileAppendData | ReadControl | FileReadAttributes | Synchronize, ShareRead, OpenAlways, WriteThrough | OpenReparsePoint, fileSddl, allowMissing: false)!;
        if (verify(Describe(handle)) is not null) return;
        var bytes = data.ToArray();
        if (!WriteFile(handle, bytes, bytes.Length, out var written, IntPtr.Zero) || written != bytes.Length)
            throw new IOException("狀態檔無法寫入。", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    public void DeleteFile(string path, Func<StateObject, string?>? verify = null)
    {
        SafeFileHandle? handle = null;
        try
        {
            StateRetry.Run(_ =>
            {
                try
                {
                    handle ??= Open(path, Delete | ReadControl | FileReadAttributes, ShareRead | ShareWrite | ShareDelete, OpenExisting, BackupSemantics | OpenReparsePoint, null, allowMissing: true);
                }
                catch (IOException error) { return error; }
                if (handle is null) return null;

                // Keep checking and deleting the same opened object across disposition retries.
                var entry = Describe(handle);
                if (entry.IsDirectory || verify?.Invoke(entry) is not null) return null;
                var disposition = new FileDispositionInfo { DeleteFile = 1 };
                return SetFileInformationByHandle(handle, 4, ref disposition, Marshal.SizeOf<FileDispositionInfo>()) ? null
                    : new IOException("狀態檔無法刪除。", new Win32Exception(Marshal.GetLastWin32Error()));
            }, delay);
        }
        finally { handle?.Dispose(); }
    }

    public void OverwriteFile(string path, ReadOnlySpan<byte> data, Func<StateObject, string?> verify, string fileSddl)
    {
        // OPEN_ALWAYS: the descriptor is applied only when the file is created; an existing file is checked by handle.
        using var handle = Open(path, GenericWrite | ReadControl | FileReadAttributes, 0, OpenAlways, WriteThrough | OpenReparsePoint, fileSddl, allowMissing: false)!;
        if (verify(Describe(handle)) is not null) return;
        using var stream = new FileStream(handle, FileAccess.Write, 1, false);
        stream.Position = 0;
        stream.Write(data);
        stream.SetLength(data.Length);
        stream.Flush(true);
    }

    public void ZeroAndDeleteFile(string path, Func<StateObject, string?> verify)
    {
        using var handle = Open(path, GenericWrite | Delete | ReadControl | FileReadAttributes, 0, OpenExisting, WriteThrough | OpenReparsePoint, null, allowMissing: true);
        if (handle is null) return;
        var entry = Describe(handle);
        if (entry.IsDirectory || verify(entry) is not null) return;
        using var stream = new FileStream(handle, FileAccess.Write, 1, false);
        var zeros = new byte[1024 * 1024];
        var remaining = stream.Length;
        stream.Position = 0;
        while (remaining > 0)
        {
            var count = (int)Math.Min(zeros.Length, remaining);
            stream.Write(zeros, 0, count);
            remaining -= count;
        }
        stream.Flush(true);
        var disposition = new FileDispositionInfo { DeleteFile = 1 };
        if (!SetFileInformationByHandle(handle, 4, ref disposition, Marshal.SizeOf<FileDispositionInfo>()))
            throw new IOException("狀態檔無法刪除。", new Win32Exception(Marshal.GetLastWin32Error()));
        // Closing the last handle removes the (already zeroed) file.
    }

    public bool DeleteEmptyDirectory(string path, Func<StateObject, string?> verify)
    {
        using var handle = Open(path, Delete | ReadControl | FileReadAttributes, ShareRead | ShareWrite | ShareDelete, OpenExisting, BackupSemantics | OpenReparsePoint, null, allowMissing: true);
        if (handle is null) return false;
        if (verify(Describe(handle)) is not null) return false;
        var disposition = new FileDispositionInfo { DeleteFile = 1 };
        if (SetFileInformationByHandle(handle, 4, ref disposition, Marshal.SizeOf<FileDispositionInfo>())) return true;
        var error = Marshal.GetLastWin32Error();
        if (error == ErrorDirNotEmpty) return false;
        throw new IOException("狀態資料夾無法刪除。", new Win32Exception(error));
    }

    public void Rename(string from, string to)
    {
        if (!MoveFileExW(from, to, MoveWriteThrough))
            throw new IOException("狀態資料夾無法移開。", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    private static SafeFileHandle? Open(string path, uint access, uint share, uint mode, uint flags, string? sddl, bool allowMissing)
    {
        SafeFileHandle handle;
        if (sddl is null) handle = CreateFileW(path, access, share, IntPtr.Zero, mode, flags, IntPtr.Zero);
        else
        {
            handle = CreateWithSecurity(path, access, share, mode, flags, sddl);
            if (handle.IsInvalid && Marshal.GetLastWin32Error() == ErrorInvalidOwner)
            {
                // Same fallback as CreateDirectory: drop only the owner, keep the protected DACL.
                handle.Dispose();
                handle = CreateWithSecurity(path, access, share, mode, flags, sddl[sddl.IndexOf("D:", StringComparison.Ordinal)..]);
            }
        }
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        if (allowMissing && error is ErrorFileNotFound or ErrorPathNotFound) return null;
        throw new IOException("狀態資料無法開啟。", new Win32Exception(error));
    }

    private static SafeFileHandle CreateWithSecurity(string path, uint access, uint share, uint mode, uint flags, string sddl)
    {
        using var descriptor = SecurityDescriptor.FromSddl(sddl);
        var attributes = descriptor.Attributes();
        // LocalFree is imported without SetLastError, so disposing the descriptor keeps CreateFileW's error.
        return CreateFileW(path, access, share, ref attributes, mode, flags, IntPtr.Zero);
    }

    private static StateObject Describe(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException("狀態資料屬性無法讀取。", new Win32Exception(Marshal.GetLastWin32Error()));
        GetKernelObjectSecurity(handle, OwnerInformation | GroupInformation | DaclInformation, null, 0, out var needed);
        var buffer = new byte[Math.Max(needed, 20)];
        if (!GetKernelObjectSecurity(handle, OwnerInformation | GroupInformation | DaclInformation, buffer, buffer.Length, out _))
            throw new IOException("狀態資料權限無法讀取。", new Win32Exception(Marshal.GetLastWin32Error()));
        if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(buffer, 1, OwnerInformation | GroupInformation | DaclInformation, out var text, out _))
            throw new IOException("狀態資料權限無法讀取。", new Win32Exception(Marshal.GetLastWin32Error()));
        try
        {
            return new((info.FileAttributes & AttributeDirectory) != 0, (info.FileAttributes & AttributeReparsePoint) != 0,
                Marshal.PtrToStringUni(text) ?? "", info.NumberOfLinks);
        }
        finally { LocalFree(text); }
    }

    private sealed class SecurityDescriptor : IDisposable
    {
        private IntPtr pointer;
        public static SecurityDescriptor FromSddl(string sddl)
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var pointer, out _))
                throw new IOException("安全描述元無法建立。", new Win32Exception(Marshal.GetLastWin32Error()));
            return new() { pointer = pointer };
        }
        public SecurityAttributes Attributes() => new() { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = pointer, InheritHandle = 0 };
        public void Dispose() { if (pointer != IntPtr.Zero) { LocalFree(pointer); pointer = IntPtr.Zero; } }
    }

    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { public int Length; public IntPtr Descriptor; public int InheritHandle; }
    [StructLayout(LayoutKind.Sequential)] private struct FileDispositionInfo { public byte DeleteFile; }
    // Exact Win32 layout (52 bytes): FILETIME is two DWORDs with 4-byte alignment, so it must not be
    // declared as long/ulong (8-byte alignment adds padding after dwFileAttributes, 56 bytes, and
    // moves nNumberOfLinks onto nFileIndexHigh). NumberOfLinks must sit at offset 40.
    [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh, LastAccessTimeLow, LastAccessTimeHigh, LastWriteTimeLow, LastWriteTimeHigh;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, ref SecurityAttributes security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, ref SecurityAttributes security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileExW(string from, string to, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref FileDispositionInfo info, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle handle, byte[] buffer, int length, out int written, IntPtr overlapped);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetKernelObjectSecurity(SafeFileHandle handle, uint information, byte[]? descriptor, int length, out int needed);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(byte[] descriptor, int revision, uint information, out IntPtr text, out int length);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, int revision, out IntPtr descriptor, out int size);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
