using Wolai.Web.Services;

namespace Wolai.Web.Tests;

/// <summary>
/// T004 (AC4): D006 derived agent connectivity for the dashboard machine cards. Pure unit
/// coverage of the derivation — default window, boundary inclusivity, custom options and UTC
/// discipline — plus the card display mapping (health-dot class + accessible label). The repo
/// has no browser-level UI infra, so the rendered-card side of T004-TC06 is covered as a
/// source-structure contract in <see cref="DashboardPowerOffTests"/> (disclosed there).
/// </summary>
public sealed class MachineAgentStatusTests
{
    // Defaults: 10s poll interval x 3 misses = 30s online window (D006).
    private static readonly AgentOptions Defaults = new();

    /// <summary>T004-TC01: a machine that was never seen derives Unknown.</summary>
    [Fact]
    public void NeverSeenHeartbeatDerivesUnknown()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(MachineAgentConnectivity.Unknown, MachineAgentStatus.Derive(null, now, Defaults));
    }

    /// <summary>T004-TC01: a heartbeat within the default 30s window derives Online, including the
    /// exact threshold boundary (inclusive per the task spec).</summary>
    [Fact]
    public void HeartbeatWithinWindowDerivesOnlineIncludingBoundary()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(MachineAgentConnectivity.Online,
            MachineAgentStatus.Derive(now.UtcDateTime.AddSeconds(-10), now, Defaults));
        Assert.Equal(MachineAgentConnectivity.Online,
            MachineAgentStatus.Derive(now.UtcDateTime.AddSeconds(-30), now, Defaults));
    }

    /// <summary>T004-TC01: a heartbeat older than the default 30s window derives Offline.</summary>
    [Fact]
    public void StaleHeartbeatDerivesOffline()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(MachineAgentConnectivity.Offline,
            MachineAgentStatus.Derive(now.UtcDateTime.AddSeconds(-45), now, Defaults));
    }

    /// <summary>T004-TC02: custom options scale the window (15s x 2 misses = 30s: 29s Online,
    /// 31s Offline).</summary>
    [Fact]
    public void CustomOptionsScaleTheOnlineWindow()
    {
        var options = new AgentOptions { PollIntervalSeconds = 15, MissThreshold = 2 };
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(MachineAgentConnectivity.Online,
            MachineAgentStatus.Derive(now.UtcDateTime.AddSeconds(-29), now, options));
        Assert.Equal(MachineAgentConnectivity.Offline,
            MachineAgentStatus.Derive(now.UtcDateTime.AddSeconds(-31), now, options));
    }

    /// <summary>UTC discipline (T004 carry-forward): persisted heartbeats are UtcDateTime values;
    /// the derivation treats the timestamp as UTC regardless of DateTime.Kind.</summary>
    [Fact]
    public void HeartbeatTimestampsAreTreatedAsUtcRegardlessOfKind()
    {
        var now = DateTimeOffset.UtcNow;
        var recent = new DateTime(now.UtcDateTime.AddSeconds(-10).Ticks, DateTimeKind.Local);
        Assert.Equal(MachineAgentConnectivity.Online, MachineAgentStatus.Derive(recent, now, Defaults));
    }

    /// <summary>Display mapping backing T004-TC06: every connectivity state maps to a shared
    /// health-dot class and an accessible label; the tooltip explains the heartbeat-vs-health-check
    /// distinction briefly.</summary>
    [Fact]
    public void EachStateMapsToADotClassAndAccessibleLabel()
    {
        Assert.Equal("healthy", MachineAgentStatus.DotClass(MachineAgentConnectivity.Online));
        Assert.Equal("unhealthy", MachineAgentStatus.DotClass(MachineAgentConnectivity.Offline));
        Assert.Equal("unknown", MachineAgentStatus.DotClass(MachineAgentConnectivity.Unknown));

        Assert.Equal("Agent online", MachineAgentStatus.Label(MachineAgentConnectivity.Online));
        Assert.Equal("Agent offline", MachineAgentStatus.Label(MachineAgentConnectivity.Offline));
        Assert.Equal("Agent status unknown", MachineAgentStatus.Label(MachineAgentConnectivity.Unknown));

        // The tooltip must convey heartbeat liveness and separate it from health-check results.
        Assert.Contains("heartbeat", MachineAgentStatus.Tooltip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("health", MachineAgentStatus.Tooltip, StringComparison.OrdinalIgnoreCase);
    }
}
