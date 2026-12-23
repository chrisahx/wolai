using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Wolai.Web.Proxy;

namespace Wolai.Web.Tests;

public sealed class TargetWakeCoordinatorTests
{
    internal sealed class Operations : ITargetWakeOperations
    {
        public int Checks;
        public int Wakes;
        public volatile bool Ready;
        public bool FailWake;
        public Func<CancellationToken, Task<bool>>? Check;
        public Task<bool> IsReadyAsync(WakeTarget target, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Checks);
            return Check?.Invoke(cancellationToken) ?? Task.FromResult(Ready);
        }
        public Task WakeAsync(Guid machineId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Wakes);
            return FailWake ? Task.FromException(new InvalidOperationException("private error")) : Task.CompletedTask;
        }
    }

    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stop.Token;
        public CancellationToken ApplicationStopped => _stop.Token;
        public void StopApplication() => _stop.Cancel();
        public void Dispose() => _stop.Dispose();
    }

    private sealed class Fixture : IDisposable
    {
        public Operations Operations { get; } = new();
        public FakeTimeProvider Clock { get; } = new();
        public Lifetime Lifetime { get; } = new();
        public TargetWakeCoordinator Coordinator { get; }
        public Fixture() => Coordinator = new(Operations, Clock, Lifetime, NullLogger<TargetWakeCoordinator>.Instance);
        public void Dispose() { Lifetime.StopApplication(); Coordinator.Dispose(); Lifetime.Dispose(); }
    }

    internal static WakeTarget Target(WakePolicy? policy = null, Guid? machine = null, Guid? provider = null,
        Guid? revision = null, Guid? virtualModel = null, Guid? model = null) => new()
    {
        VirtualModelId = virtualModel ?? Guid.NewGuid(), ModelId = model ?? Guid.NewGuid(),
        MachineId = machine ?? Guid.NewGuid(), ProviderId = provider ?? Guid.NewGuid(),
        ProviderRevision = revision ?? Guid.NewGuid(), HealthUri = new Uri("http://127.0.0.1:8080/health"),
        Policy = policy ?? new(true, 180, 2, 5, 120, 20, 30)
    };

    internal static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 2000; i++)
        {
            if (condition()) return;
            await Task.Delay(1);
        }
        Assert.True(condition(), "Expected asynchronous operation did not complete.");
    }

    [Fact]
    public async Task DisabledAndReadyTargetsNeverWake()
    {
        using var f = new Fixture();
        var target = Target();
        await f.Coordinator.WaitAsync(Target(target.Policy with { Enabled = false }), default);
        Assert.Equal(0, f.Operations.Checks);
        f.Operations.Ready = true;
        await f.Coordinator.WaitAsync(target, default);
        Assert.Equal(1, f.Operations.Checks);
        Assert.Equal(0, f.Operations.Wakes);
    }

    [Fact]
    public async Task ConcurrentRequestsSharePollingAndWaitThroughSixtySecondBoot()
    {
        using var f = new Fixture();
        var target = Target();
        var waits = Enumerable.Range(0, 10).Select(_ => f.Coordinator.WaitAsync(target, default)).ToArray();
        await Eventually(() => f.Operations.Wakes == 1);
        await Task.Delay(20); // Let the fake-clock timer be installed.
        f.Clock.Advance(TimeSpan.FromSeconds(60));
        await Eventually(() => f.Operations.Checks == 2);
        Assert.All(waits, task => Assert.False(task.IsCompleted));
        f.Operations.Ready = true;
        await Task.Delay(20);
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        await Task.WhenAll(waits).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, f.Operations.Wakes);
        Assert.Equal(3, f.Operations.Checks);
    }

    [Fact]
    public async Task DifferentProvidersOnSameMachineShareWakeAndUseStrictestActiveCooldown()
    {
        using var f = new Fixture();
        var first = Target(new(true, 300, 2, 5, 30, 20, 30));
        using var cancel = new CancellationTokenSource();
        var a = f.Coordinator.WaitAsync(first, cancel.Token);
        await Eventually(() => f.Operations.Wakes == 1);
        var b = f.Coordinator.WaitAsync(Target(machine: first.MachineId), cancel.Token);
        await Eventually(() => f.Operations.Checks >= 2);
        await Task.Delay(20);
        f.Clock.Advance(TimeSpan.FromSeconds(31));
        await Eventually(() => f.Operations.Checks >= 4);
        Assert.Equal(1, f.Operations.Wakes);
        await Task.Delay(20);
        f.Clock.Advance(TimeSpan.FromSeconds(90));
        await Eventually(() => f.Operations.Wakes == 2);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b);
    }

    [Fact]
    public async Task QueueLimitsAndCancellationReleaseSlotsWithoutCancellingOtherWaiters()
    {
        using var f = new Fixture();
        var target = Target(new(true, 180, 2, 5, 120, 2, 30));
        using var cancel = new CancellationTokenSource();
        var a = f.Coordinator.WaitAsync(target, cancel.Token);
        var b = f.Coordinator.WaitAsync(target, default);
        var error = await Assert.ThrowsAsync<WakeWaitException>(() => f.Coordinator.WaitAsync(target, default));
        Assert.Contains("queue is full", error.Message);
        await Eventually(() => f.Operations.Wakes == 1);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a);
        Assert.False(b.IsCompleted);
        var c = f.Coordinator.WaitAsync(target, default);
        f.Operations.Ready = true;
        await Task.Delay(20);
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        await Task.WhenAll(b, c).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, f.Operations.Wakes);
    }

    [Fact]
    public async Task IndividualDeadlinesDoNotCancelSharedReadinessSession()
    {
        using var f = new Fixture();
        var target = Target();
        var shortTarget = Target(target.Policy with { DeadlineSeconds = 10 }, target.MachineId,
            target.ProviderId, target.ProviderRevision);
        var longWait = f.Coordinator.WaitAsync(target, default);
        var shortWait = f.Coordinator.WaitAsync(shortTarget, default);
        await Eventually(() => f.Operations.Wakes == 1);
        await Task.Delay(20);
        f.Clock.Advance(TimeSpan.FromSeconds(11));
        var error = await Assert.ThrowsAsync<WakeWaitException>(() => shortWait);
        Assert.Contains("deadline", error.Message);
        Assert.False(longWait.IsCompleted);
        f.Operations.Ready = true;
        await Task.Delay(20);
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        await longWait.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task LastDisconnectStopsPollingAndShutdownCancelsWaiters()
    {
        using var f = new Fixture();
        using var cancel = new CancellationTokenSource();
        var target = Target();
        var wait = f.Coordinator.WaitAsync(target, cancel.Token);
        await Eventually(() => f.Operations.Wakes == 1);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        await Task.Delay(20);
        var checks = f.Operations.Checks;
        f.Clock.Advance(TimeSpan.FromSeconds(60));
        await Task.Delay(20);
        Assert.Equal(checks, f.Operations.Checks);
        var next = f.Coordinator.WaitAsync(target, default);
        await Eventually(() => f.Operations.Checks > checks);
        f.Lifetime.StopApplication();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
    }

    [Fact]
    public async Task FailedWakeIsSanitizedAndProbeTimeoutStillAllowsWake()
    {
        using var f = new Fixture();
        f.Operations.FailWake = true;
        f.Operations.Check = async token => { await Task.Delay(Timeout.Infinite, token); return false; };
        var wait = f.Coordinator.WaitAsync(Target(), default);
        await Eventually(() => f.Operations.Checks == 1);
        f.Clock.Advance(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<WakeWaitException>(() => wait);
        Assert.DoesNotContain("private error", error.Message);
        Assert.Equal(1, f.Operations.Wakes);
    }
}
