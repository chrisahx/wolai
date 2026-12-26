namespace Wolai.Web.Services;

/// <summary>Derived agent connectivity for a machine card (D006): never stored, derived from the
/// persisted heartbeat.</summary>
public enum MachineAgentConnectivity
{
    Unknown,
    Online,
    Offline
}

/// <summary>
/// Derives agent connectivity from the persisted heartbeat (D006): Online iff LastSeenAt is
/// within MissThreshold × PollIntervalSeconds of now (boundary inclusive); never seen → Unknown.
/// Pure over (LastSeenAt, now, options) so the dashboard derivation is independently testable,
/// and maps each state to the shared health-dot vocabulary for the machine cards.
/// </summary>
public static class MachineAgentStatus
{
    /// <summary>Card tooltip: separates heartbeat liveness from the health-check results.</summary>
    public const string Tooltip =
        "Agent heartbeat liveness, derived from recent agent polls — not from the health checks below.";

    public static MachineAgentConnectivity Derive(DateTime? lastSeenAtUtc, DateTimeOffset nowUtc, AgentOptions options)
    {
        if (lastSeenAtUtc is null) return MachineAgentConnectivity.Unknown;

        // Heartbeats persist as UtcDateTime; treat the timestamp as UTC regardless of Kind.
        var lastSeen = new DateTimeOffset(DateTime.SpecifyKind(lastSeenAtUtc.Value, DateTimeKind.Utc), TimeSpan.Zero);
        var window = TimeSpan.FromSeconds(options.PollIntervalSeconds * (double)options.MissThreshold);
        return nowUtc - lastSeen <= window ? MachineAgentConnectivity.Online : MachineAgentConnectivity.Offline;
    }

    public static string DotClass(MachineAgentConnectivity status) => status switch
    {
        MachineAgentConnectivity.Online => "healthy",
        MachineAgentConnectivity.Offline => "unhealthy",
        _ => "unknown"
    };

    public static string Label(MachineAgentConnectivity status) => status switch
    {
        MachineAgentConnectivity.Online => "Agent online",
        MachineAgentConnectivity.Offline => "Agent offline",
        _ => "Agent status unknown"
    };
}
