using Microsoft.Extensions.Time.Testing;
using System.Collections.Immutable;
using Wolai.Web.Components.Pages;
using Wolai.Web.Data.Models;
using Wolai.Web.Services;

namespace Wolai.Web.Tests;

public sealed class WakeProgressTests
{
    // T001-TC01: accepted wake records the injected time and remains active.
    [Fact]
    public void AcceptedWakeStartsProgress()
    {
        var clock = new FakeTimeProvider();
        var progress = new WakeProgress(clock);
        var machineId = Guid.NewGuid();

        progress.Start(machineId);

        Assert.Equal(clock.GetUtcNow(), progress.StartedAt(machineId));
        Assert.True(progress.IsActive(machineId));
        Assert.False(progress.IsActive(Guid.NewGuid()));
    }

    private static MachineHealthCheck Check(Guid id, Guid? provider = null) =>
        new(id, "check", default(HealthCheckType), "target", provider);

    private static MachineHealthSnapshot Snapshot(Guid machineId, MachineHealthCheck[] checks,
        ImmutableDictionary<Guid, MachineHealthResult> results, bool error = false) =>
        new(true, true, error, [new(machineId, "machine", null, "ip", "mac", [.. checks])], results);

    // T001-TC02, TC03, TC04, TC05 and TC11 (freshness boundary and provider check).
    [Theory]
    [InlineData(MachineHealthStatus.Healthy, 30, false, true, true)]
    [InlineData(MachineHealthStatus.Healthy, 31, false, true, false)]
    [InlineData(MachineHealthStatus.Healthy, 0, true, true, false)]
    [InlineData(MachineHealthStatus.Unhealthy, 0, false, true, false)]
    [InlineData(MachineHealthStatus.Error, 0, false, true, false)]
    [InlineData(MachineHealthStatus.Unknown, 0, false, true, false)]
    [InlineData(MachineHealthStatus.Healthy, 0, false, false, false)]
    public void HealthOnlyEndsProgressForFreshOwnHealthyChecks(
        MachineHealthStatus status, int age, bool error, bool belongs, bool ends)
    {
        var clock = new FakeTimeProvider();
        var progress = new WakeProgress(clock);
        var machineId = Guid.NewGuid();
        var check = Check(Guid.NewGuid(), Guid.NewGuid());
        var result = new MachineHealthResult(status, clock.GetUtcNow().AddSeconds(-age));
        var snapshot = Snapshot(machineId, belongs ? [check] : [],
            ImmutableDictionary<Guid, MachineHealthResult>.Empty.Add(check.Id, result), error);
        progress.Start(machineId);

        progress.Evaluate(snapshot, 30);

        Assert.Equal(!ends, progress.IsActive(machineId));
    }

    // T001-TC04: a missing result does not end progress.
    [Fact]
    public void MissingResultDoesNotEndProgress()
    {
        var clock = new FakeTimeProvider();
        var progress = new WakeProgress(clock);
        var id = Guid.NewGuid();
        progress.Start(id);
        progress.Evaluate(Snapshot(id, [Check(Guid.NewGuid())], ImmutableDictionary<Guid, MachineHealthResult>.Empty), 30);
        Assert.True(progress.IsActive(id));
    }

    // T001-TC08 and TC09: component structure, as no component renderer is available.
    [Fact]
    public void WakeButtonAndFailurePathAreConnectedToProgress()
    {
        var root = Path.Combine(ThemeFoundationTests.WebProjectRoot(), "Components", "Pages");
        var razor = File.ReadAllText(Path.Combine(root, "Home.razor"));
        var code = File.ReadAllText(Path.Combine(root, "Home.razor.cs"));
        Assert.Contains("_wakeProgress.IsActive(machine.Id)", razor);
        Assert.Contains("wake-spinner", razor);
        Assert.Contains("aria-hidden=\"true\"", razor);
        Assert.Contains("Waking…", razor);
        Assert.Contains("|| _wakeProgress.IsActive(machine.Id)", razor);
        Assert.Contains("await MachineWake.WakeAsync(machineId, _cancellation.Token);\n            if (_disposed) return;\n            _wakeProgress.Start(machineId);", code);
        var catches = code[code.IndexOf("catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)", code.IndexOf("private async Task WakeAsync"))..code.IndexOf("private async Task ConfirmPowerOffAsync")];
        Assert.DoesNotContain("_wakeProgress.Start", catches);
        Assert.Contains("Could not send the wake request.", catches);
    }

    // T001-TC06 and TC07: exact expiry boundary.
    [Theory]
    [InlineData(299, true)]
    [InlineData(300, false)]
    public void ProgressExpiresAt300Seconds(int seconds, bool active)
    {
        var clock = new FakeTimeProvider();
        var progress = new WakeProgress(clock);
        var id = Guid.NewGuid();
        progress.Start(id);
        clock.Advance(TimeSpan.FromSeconds(seconds));
        progress.Evaluate(Snapshot(id, [], ImmutableDictionary<Guid, MachineHealthResult>.Empty), 30);
        Assert.Equal(active, progress.IsActive(id));
    }
}
