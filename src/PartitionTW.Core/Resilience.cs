using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PartitionTW.Core;

// Fault-injection hook. Production code leaves it null (no allocation, no call); the automated tests
// set it to stop a runner at a named point exactly as a power loss would.
internal interface IFaultPoint { void Hit(string name); }

// Thrown only by test fault points. Runners let it pass through without saving failure records or
// running cleanup, because a real power loss would not run them either.
internal sealed class SimulatedPowerLossException(string point) : Exception(point)
{
    public string Point { get; } = point;
}

internal static class FaultPoints
{
    public static bool IsSimulated(Exception error) => error is SimulatedPowerLossException;
}

// Keeps Windows from sleeping while raw disk writes are in progress.
public interface ISleepGuard { IDisposable KeepAwake(); }

public sealed class NoSleepGuard : ISleepGuard
{
    public static readonly NoSleepGuard Instance = new();
    public IDisposable KeepAwake() => Empty.Instance;
    private sealed class Empty : IDisposable { public static readonly Empty Instance = new(); public void Dispose() { } }
}

// SetThreadExecutionState is per thread: KeepAwake and Dispose must run on the same thread.
[SupportedOSPlatform("windows")]
public sealed class WindowsSleepGuard : ISleepGuard
{
    private const uint Continuous = 0x80000000, SystemRequired = 0x00000001;
    public IDisposable KeepAwake()
    {
        SetThreadExecutionState(Continuous | SystemRequired);
        return new Release();
    }
    private sealed class Release : IDisposable
    {
        private bool done;
        public void Dispose() { if (done) return; done = true; SetThreadExecutionState(Continuous); }
    }
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}

// A move stopped at a chunk boundary on purpose (battery power, layout changed). The journal is complete.
public sealed class MovePausedException(string code, string message) : IOException(message)
{
    public string Code { get; } = code;
}
