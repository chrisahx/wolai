using System.Collections.Concurrent;

namespace Wolai.Web.Proxy;

// Process-local per-machine proxy activity for the idle power-off worker: the in-flight
// count of routed requests and the last counted request time. In-memory only; a restart
// resets the baseline (idle eligibility requires a recorded baseline anyway). Entries are
// never removed: the machine count is small and LastRequest must survive idle periods.
public sealed class MachineActivityTracker(TimeProvider clock)
{
    private sealed class MachineState
    {
        public int InFlight;
        public long LastRequestTicks; // UTC ticks of the last counted Begin; 0 = none yet.
    }

    private readonly ConcurrentDictionary<Guid, MachineState> _machines = new();

    public void Begin(Guid machineId)
    {
        var state = _machines.GetOrAdd(machineId, _ => new MachineState());
        Volatile.Write(ref state.LastRequestTicks, clock.GetUtcNow().UtcDateTime.Ticks);
        Interlocked.Increment(ref state.InFlight);
    }

    // Unknown machines are a safe no-op; the count never goes negative.
    public void End(Guid machineId)
    {
        if (!_machines.TryGetValue(machineId, out var state)) return;
        int current;
        while ((current = Volatile.Read(ref state.InFlight)) > 0 &&
            Interlocked.CompareExchange(ref state.InFlight, current - 1, current) != current) { }
    }

    public int InFlight(Guid machineId) =>
        _machines.TryGetValue(machineId, out var state) ? Volatile.Read(ref state.InFlight) : 0;

    public DateTime? LastRequest(Guid machineId)
    {
        if (!_machines.TryGetValue(machineId, out var state)) return null;
        var ticks = Volatile.Read(ref state.LastRequestTicks);
        return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
    }
}