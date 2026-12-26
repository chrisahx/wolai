using Wolai.Web.Services;

namespace Wolai.Web.Components.Pages;

public sealed class WakeProgress(TimeProvider clock)
{
    private readonly Dictionary<Guid, DateTimeOffset> _started = new();

    public void Start(Guid machineId) => _started[machineId] = clock.GetUtcNow();
    public DateTimeOffset? StartedAt(Guid machineId) => _started.TryGetValue(machineId, out var time) ? time : null;
    public bool IsActive(Guid machineId) => _started.ContainsKey(machineId);
    public void Evaluate(MachineHealthSnapshot snapshot, int staleAfterSeconds)
    {
        var now = clock.GetUtcNow();
        foreach (var (id, started) in _started.ToArray())
        {
            var machine = snapshot.Machines.FirstOrDefault(m => m.Id == id);
            var healthy = !snapshot.MonitoringError && machine is not null &&
                machine.HealthChecks.Any(check => snapshot.Results.TryGetValue(check.Id, out var result) &&
                    result.Status == MachineHealthStatus.Healthy &&
                    now - result.CheckedAt <= TimeSpan.FromSeconds(staleAfterSeconds));
            if (healthy || now - started >= TimeSpan.FromSeconds(300))
                _started.Remove(id);
        }
    }
}
