using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Wolai.Web.Proxy;

namespace Wolai.Web.Tests;

/// <summary>
/// T006-TC14 (added case, AC2 gate support): the read-only pending-wake query the idle
/// power-off worker gates on (T005 deliberately does not count the wake-wait window as
/// activity). Mirrors the TargetWakeCoordinatorTests wiring and verifies the query maps to
/// real coordinator state — registered wake waiters and in-flight wake requests — without
/// changing any wake behaviour.
/// </summary>
public sealed class TargetWakePendingQueryTests
{
    private sealed class Operations : ITargetWakeOperations
    {
        public volatile bool Ready;
        /// <summary>When set, wake requests stay in flight until the gate is completed.</summary>
        public TaskCompletionSource? WakeGate;
        public int Wakes;
        public Task<bool> IsReadyAsync(WakeTarget target, CancellationToken cancellationToken) =>
            Task.FromResult(Ready);
        public Task WakeAsync(Guid machineId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Wakes);
            return WakeGate?.Task ?? Task.CompletedTask;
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

    // T006-TC14a: a machine with no wake state has no pending wake.
    [Fact]
    public void MachineWithoutWakeStateHasNoPendingWake()
    {
        using var f = new Fixture();
        Assert.False(f.Coordinator.HasPendingWake(Guid.NewGuid()));
    }

    // T006-TC14b: a registered waiter makes the wake pending for its machine only, and the
    // pending state clears once the waiter's readiness wait completes.
    [Fact]
    public async Task RegisteredWaiterIsPendingForItsMachineOnlyUntilItCompletes()
    {
        using var f = new Fixture();
        var machine = Guid.NewGuid();
        var wait = f.Coordinator.WaitAsync(TargetWakeCoordinatorTests.Target(machine: machine), default);
        Assert.True(f.Coordinator.HasPendingWake(machine));
        Assert.False(f.Coordinator.HasPendingWake(Guid.NewGuid()));
        // Let the wake fire and the poll-delay timer be installed before flipping readiness and
        // advancing the fake clock (TargetWakeCoordinatorTests precedent): the first readiness
        // check must observe not-ready so the wake happens, and the recheck must not stall on a
        // timer installed after the advance.
        await TargetWakeCoordinatorTests.Eventually(() => f.Operations.Wakes == 1);
        await Task.Delay(20);
        f.Operations.Ready = true;
        f.Clock.Advance(TimeSpan.FromSeconds(3)); // The poll interval elapses; readiness is rechecked.
        await wait.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(f.Coordinator.HasPendingWake(machine));
    }

    // T006-TC14c: an in-flight wake request counts as pending even after its waiter leaves,
    // until the wake request itself completes.
    [Fact]
    public async Task InFlightWakeRequestCountsAsPendingUntilItCompletes()
    {
        using var f = new Fixture();
        f.Operations.WakeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var machine = Guid.NewGuid();
        using var cancel = new CancellationTokenSource();
        var wait = f.Coordinator.WaitAsync(TargetWakeCoordinatorTests.Target(machine: machine), cancel.Token);
        await TargetWakeCoordinatorTests.Eventually(() => f.Operations.Wakes == 1);
        // The waiter leaves while its shared wake request is still in flight.
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.True(f.Coordinator.HasPendingWake(machine));
        f.Operations.WakeGate.SetResult();
        await TargetWakeCoordinatorTests.Eventually(() => !f.Coordinator.HasPendingWake(machine));
    }
}