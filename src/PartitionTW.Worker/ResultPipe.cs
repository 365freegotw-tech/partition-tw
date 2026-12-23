using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using PartitionTW.Core;

namespace PartitionTW.Worker;

// The worker is only a pipe client: it connects to the pipe the application created, checks that the
// server process is the declared parent, writes one JSON line and never reads anything from it.
internal sealed class ResultPipe : IDisposable
{
    private readonly NamedPipeClientStream client;
    private ResultPipe(NamedPipeClientStream client) => this.client = client;

    public static ResultPipe? Connect(string name, int parent, Action<string> log)
    {
        if (!WorkerProtocol.IsPipeName(name)) return null;
        var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        try
        {
            client.Connect(5000);
            if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out var server) || server != (uint)parent)
            {
                log($"PIPE server process does not match the parent ({server} != {parent}); result not sent");
                client.Dispose();
                return null;
            }
            return new(client);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            log($"PIPE connect failed: {ex.Message}");
            client.Dispose();
            return null;
        }
    }

    public void Send(WorkerResult result, Action<string> log)
    {
        try
        {
            var line = WorkerProtocol.SerializeResult(result);
            Array.Resize(ref line, line.Length + 1);
            line[^1] = (byte)'\n';
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            client.WriteAsync(line.AsMemory(), timeout.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { log($"PIPE write failed: {ex.Message}"); }
    }

    public void Dispose() => client.Dispose();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverProcessId);
}
