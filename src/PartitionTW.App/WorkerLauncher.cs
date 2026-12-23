using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using PartitionTW.Core;

namespace PartitionTW.App;

internal sealed class WorkerLauncher
{
    private const int MaxResultBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan ProbeLifetime = TimeSpan.FromMinutes(10);
    private long probeAt;
    public WorkerResult? CachedProbe => cached is not null && Stopwatch.GetElapsedTime(probeAt) < ProbeLifetime ? cached : null;
    private WorkerResult? cached;

    public void Invalidate() => cached = null;

    public async Task<(WorkerExit Exit, WorkerResult? Result)> Run(WorkerTask task, IntPtr owner,
        DiskAnchor? disk = null, PartitionAnchor? target = null, OperationParams? parameters = null,
        MergeIntent? merge = null, string? mode = null)
    {
        if (task == WorkerTask.Probe && CachedProbe is { } prior) return (WorkerExit.Success, prior);
        if (WorkerTasks.Writes(task)) Invalidate();
        var nonce = Guid.NewGuid().ToString("N");
        var pipeName = WorkerProtocol.PipePrefix + Guid.NewGuid().ToString("N");
        var request = new WorkerRequest(WorkerProtocol.Version, WorkerTasks.Name(task), L.English ? "en" : "zh-TW",
            nonce, disk, target, parameters, merge, mode);
        if (WorkerProtocol.Validate(request, task) is not null) return (WorkerExit.BadArguments, null);
        using var pipe = CreateResultPipe(pipeName);
        var info = new ShellExecuteInfo
        {
            Size = Marshal.SizeOf<ShellExecuteInfo>(),
            Mask = 0x40 | 0x100 | 0x400, // NOCLOSEPROCESS | NOASYNC | FLAG_NO_UI
            Owner = owner,
            Verb = "runas",
            File = Path.Combine(AppContext.BaseDirectory, "PartitionTW.Worker.exe"),
            Parameters = FormattableString.Invariant($"--v {request.V} --task {request.Task} --request {WorkerProtocol.EncodeRequest(request)} --result-pipe {pipeName} --parent {Environment.ProcessId}"),
            Directory = AppContext.BaseDirectory,
            Show = 1
        };
        // The WPF dispatcher is STA and COM-initialized for the shell call.
        if (!ShellExecuteExW(ref info))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == 1223) return (WorkerExit.Cancelled, null);
            throw new Win32Exception(error);
        }

        using var process = new SafeWaitHandle(info.Process, ownsHandle: true);
        if (process.IsInvalid) throw new IOException("Worker process handle unavailable.");
        var pid = GetProcessId(process);
        using var pendingRead = new CancellationTokenSource();
        var reading = ReadResult(pipe, pid, pendingRead.Token);
        var exit = await Task.Run(() =>
        {
            if (WaitForSingleObject(process, uint.MaxValue) != 0 || !GetExitCodeProcess(process, out var code))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return Enum.IsDefined(typeof(WorkerExit), code) ? (WorkerExit)code : WorkerExit.InternalError;
        });
        pendingRead.CancelAfter(TimeSpan.FromSeconds(2));
        var result = await reading;
        if (result is null || result.V != request.V || result.Nonce != nonce || result.Exit != (int)exit) result = null;
        if (task == WorkerTask.Probe && result is { Exit: 0, Snapshot: not null })
        {
            cached = result;
            probeAt = Stopwatch.GetTimestamp();
        }
        return (exit, result);
    }

    private static async Task<WorkerResult?> ReadResult(NamedPipeServerStream pipe, uint pid, CancellationToken token)
    {
        try
        {
            await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
            if (pid == 0 || !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != pid)
            {
                pipe.Disconnect();
                return null;
            }
            using var data = new MemoryStream();
            var buffer = new byte[16384];
            while (true)
            {
                var count = await pipe.ReadAsync(buffer, token).ConfigureAwait(false);
                if (count == 0) return null;
                var newline = Array.IndexOf(buffer, (byte)'\n', 0, count);
                var length = newline >= 0 ? newline : count;
                if (data.Length + length > MaxResultBytes)
                {
                    pipe.Disconnect();
                    return null;
                }
                data.Write(buffer, 0, length);
                if (newline >= 0) return WorkerProtocol.ParseResult(data.GetBuffer().AsSpan(0, (int)data.Length));
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException) { }
        return null;
    }

    private static NamedPipeServerStream CreateResultPipe(string name)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User ?? throw new InvalidOperationException("User SID unavailable.");
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW($"D:P(A;;GA;;;{sid})(A;;GRGW;;;BA)", 1, out var descriptor, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            const uint inbound = 1, firstInstance = 0x80000, overlapped = 0x40000000, rejectRemote = 8;
            var handle = CreateNamedPipeW(@"\\.\pipe\" + name, inbound | firstInstance | overlapped, rejectRemote, 1, 0, 65536, 0, ref security);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error);
            }
            try { return new(PipeDirection.In, isAsync: true, isConnected: false, handle); }
            catch { handle.Dispose(); throw; }
        }
        finally { LocalFree(descriptor); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int Size;
        public uint Mask;
        public IntPtr Owner;
        public string Verb, File, Parameters, Directory;
        public int Show;
        public IntPtr Instance, IdList, Class, ClassKey;
        public uint HotKey;
        public IntPtr Icon, Process;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int Inherit;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo info);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out IntPtr descriptor, IntPtr size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint maxInstances,
        uint outputSize, uint inputSize, uint timeout, ref SecurityAttributes security);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetProcessId(SafeWaitHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeWaitHandle process, out int code);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
}
