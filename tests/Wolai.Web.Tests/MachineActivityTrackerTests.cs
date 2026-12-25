using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Time.Testing;
using Wolai.Web.Proxy;

namespace Wolai.Web.Tests;

public sealed class MachineActivityTrackerTests
{
    // T005-TC01: Begin/End balance; extra End and unknown-machine End are safe no-ops.
    [Fact]
    public void BeginAndEndBalanceAndExtraEndIsSafe()
    {
        var tracker = new MachineActivityTracker(TimeProvider.System);
        var machine = Guid.NewGuid();
        Assert.Equal(0, tracker.InFlight(machine));
        tracker.Begin(machine);
        Assert.Equal(1, tracker.InFlight(machine));
        tracker.End(machine);
        Assert.Equal(0, tracker.InFlight(machine));
        tracker.End(machine);
        tracker.End(machine);
        Assert.Equal(0, tracker.InFlight(machine));
        tracker.End(Guid.NewGuid());
        Assert.Equal(0, tracker.InFlight(machine));
    }

    // T005-TC02: LastRequest is null until the first Begin, then equals the Begin time.
    [Fact]
    public void LastRequestIsNullUntilFirstBeginThenTracksBeginTime()
    {
        var clock = new FakeTimeProvider();
        var tracker = new MachineActivityTracker(clock);
        var machine = Guid.NewGuid();
        Assert.Null(tracker.LastRequest(machine));
        clock.Advance(TimeSpan.FromMinutes(5));
        var first = clock.GetUtcNow().UtcDateTime;
        tracker.Begin(machine);
        Assert.Equal(first, tracker.LastRequest(machine));
        clock.Advance(TimeSpan.FromMinutes(10));
        var second = clock.GetUtcNow().UtcDateTime;
        tracker.Begin(machine);
        Assert.Equal(second, tracker.LastRequest(machine));
    }

    // T005-TC05: 50 parallel Begin/End pairs leave the count at 0, never negative.
    [Fact]
    public async Task ParallelBeginEndPairsLeaveNoInFlightAndNeverNegative()
    {
        var tracker = new MachineActivityTracker(TimeProvider.System);
        var machine = Guid.NewGuid();
        await Task.WhenAll(Enumerable.Range(0, 50).Select(async _ =>
        {
            tracker.Begin(machine);
            Assert.True(tracker.InFlight(machine) >= 0);
            await Task.Yield();
            tracker.End(machine);
            Assert.True(tracker.InFlight(machine) >= 0);
        }));
        Assert.Equal(0, tracker.InFlight(machine));
    }

    // T005-TC03: a routed request is in-flight for its resolved machine while the
    // backend is handling it, then back to 0 with LastRequest set to the request time.
    [Fact]
    public async Task RoutedRequestIsInFlightDuringHandlingAndClearedAfterwards()
    {
        var clock = new FakeTimeProvider();
        await using var host = await ProxyRoutingTests.ProxyHost.StartAsync(clock: clock);
        clock.Advance(TimeSpan.FromHours(1));
        var requestTime = clock.GetUtcNow().UtcDateTime;
        var pending = host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "public", hold = true });
        await TargetWakeCoordinatorTests.Eventually(() => host.Tracker.InFlight(host.MachineId) >= 1);
        Assert.Equal(requestTime, host.Tracker.LastRequest(host.MachineId));
        host.Gate.SetResult();
        using var response = await pending;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await TargetWakeCoordinatorTests.Eventually(() => host.Tracker.InFlight(host.MachineId) == 0);
        Assert.Equal(requestTime, host.Tracker.LastRequest(host.MachineId));
    }

    // T005-TC04: a request that fails model resolution never reaches a machine and
    // creates no tracker state.
    [Fact]
    public async Task UnroutedRequestCreatesNoTrackerState()
    {
        await using var host = await ProxyRoutingTests.ProxyHost.StartAsync();
        using var response = await host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "missing" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, host.Tracker.InFlight(host.MachineId));
        Assert.Null(host.Tracker.LastRequest(host.MachineId));
    }
}