using Wolai.Web.Data.Models;

namespace Wolai.Web.Proxy;

public sealed record WakePolicy(bool Enabled, int DeadlineSeconds, int PollSeconds, int CheckTimeoutSeconds,
    int CooldownSeconds, int MaxWaitingRequests, int RetryAfterSeconds)
{
    public static WakePolicy From(VirtualModelTarget target) => new(target.WakeOnRequest,
        target.WakeDeadlineSeconds, target.ReadinessPollSeconds, target.ReadinessTimeoutSeconds,
        target.WakeCooldownSeconds, target.MaxWaitingRequests, target.RetryAfterSeconds);
}

// Private routing-snapshot data, never YARP metadata or dashboard data.
public sealed class WakeTarget
{
    public required Guid VirtualModelId { get; init; }
    public required Guid ModelId { get; init; }
    public required Guid MachineId { get; init; }
    public required Guid ProviderId { get; init; }
    public required Guid ProviderRevision { get; init; }
    public required WakePolicy Policy { get; init; }
    public Uri? HealthUri { get; init; }
    public string? HealthToken { get; init; }
}
