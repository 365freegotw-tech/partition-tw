using PartitionTW.Core;

namespace PartitionTW.Tests;

// Stops a runner at the given fault point, at its Nth hit, exactly like a power loss: no cleanup runs.
internal sealed class CrashAt(string point, int occurrence = 1) : IFaultPoint
{
    public readonly List<string> Hits = [];
    public bool Fired { get; private set; }
    public void Hit(string name)
    {
        Hits.Add(name);
        if (!Fired && name == point && Hits.Count(x => x == name) == occurrence)
        {
            Fired = true;
            throw new SimulatedPowerLossException(name);
        }
    }
}

// Records every fault point without stopping.
internal sealed class RecordPoints : IFaultPoint
{
    public readonly List<string> Hits = [];
    public void Hit(string name) => Hits.Add(name);
}

internal sealed class CountingSleepGuard : ISleepGuard
{
    public int Active, Taken, MaxActive;
    public IDisposable KeepAwake()
    {
        Taken++;
        Active++;
        MaxActive = Math.Max(MaxActive, Active);
        return new Release(this);
    }
    private sealed class Release(CountingSleepGuard owner) : IDisposable
    {
        private bool done;
        public void Dispose() { if (done) return; done = true; owner.Active--; }
    }
}

// Runs an action at a fault point without stopping, for example to corrupt a file the way a power loss would.
internal sealed class ActAt(string point, Action action) : IFaultPoint
{
    public void Hit(string name) { if (name == point) action(); }
}
