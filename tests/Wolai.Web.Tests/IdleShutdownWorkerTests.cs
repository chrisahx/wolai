using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Wolai.Web.Data.Models;
using Wolai.Web.Proxy;
using Wolai.Web.Services;

namespace Wolai.Web.Tests;

/// <summary>
/// T006-TC01..TC09 + TC11 (added TC13/TC15): the idle auto-off evaluation seam — gates in
/// cheapest-first order (threshold set → recorded idle baseline beyond the threshold →
/// nothing in flight → no pending wake → healthy per D007) followed by the idempotent TTL'd
/// poweroff enqueue (D010 default TTL). Unit level over TestDatabase with the real activity
/// tracker, wake coordinator and health snapshot shapes; the hosted loop cadence follows the
/// MachineHealthWorker template and is disclosed as not covered by these seam tests.
/// </summary>
public sealed class IdleShutdownWorkerTests
{
    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stop.Token;
        public CancellationToken ApplicationStopped => _stop.Token;
        public void StopApplication() => _stop.Cancel();
        public void Dispose() => _stop.Dispose();
    }

    private sealed class CapturingLogger : ILogger<IdleShutdownWorker>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public TestDatabase Store { get; } = new();
        public FakeTimeProvider Clock { get; } = new();
        public MachineActivityTracker Activity { get; }
        public TargetWakeCoordinator Coordinator { get; }
        public MachineHealthState Health { get; } = new();
        public CapturingLogger Logger { get; } = new();
        public IdleShutdownWorker Worker { get; }
        private readonly Lifetime _lifetime = new();
        private readonly ServiceProvider _services;

        public Fixture()
        {
            Activity = new MachineActivityTracker(Clock);
            Coordinator = new TargetWakeCoordinator(new TargetWakeCoordinatorTests.Operations(), Clock, _lifetime,
                NullLogger<TargetWakeCoordinator>.Instance);
            var services = new ServiceCollection();
            Store.Register(services);
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<IOptions<AgentOptions>>(Options.Create(new AgentOptions()));
            services.AddScoped<MachineAgentTokenService>();
            services.AddScoped<MachineAgentCommandService>();
            _services = services.BuildServiceProvider();
            Worker = new IdleShutdownWorker(_services.GetRequiredService<IServiceScopeFactory>(), Activity,
                Coordinator, Health, Options.Create(new IdlePowerOffOptions()), Clock, Logger);
        }

        public async ValueTask DisposeAsync()
        {
            Coordinator.Dispose();
            _lifetime.StopApplication();
            await _services.DisposeAsync();
            await Store.DisposeAsync();
            _lifetime.Dispose();
        }
    }

    /// <summary>
    /// Builds a health snapshot in which each machine carries one check per listed status: a
    /// null status means the check exists but has no result yet (unprobed), and an empty
    /// status list means the machine has no checks configured (D007 healthy). Machines that
    /// are not listed are absent from the snapshot entirely.
    /// </summary>
    private static MachineHealthSnapshot SnapshotWithChecks(
        params (Machine Machine, MachineHealthStatus?[] Statuses)[] machines)
    {
        var projections = ImmutableArray.CreateBuilder<MachineHealthMachine>();
        var results = ImmutableDictionary.CreateBuilder<Guid, MachineHealthResult>();
        foreach (var (machine, statuses) in machines)
        {
            var checks = statuses.Select((status, index) =>
            {
                var check = new MachineHealthCheck(Guid.NewGuid(), machine.Name + "-check-" + index,
                    HealthCheckType.Ping, "127.0.0.1");
                if (status is { } value)
                    results.Add(check.Id, new MachineHealthResult(value, default));
                return check;
            }).ToImmutableArray();
            projections.Add(new MachineHealthMachine(machine.Id, machine.Name, machine.Description,
                machine.IpAddress, machine.MacAddress, checks));
        }
        return new MachineHealthSnapshot(true, true, false, projections.ToImmutable(), results.ToImmutable());
    }

    private static async Task<Machine> SeedMachineAsync(Fixture f, int? idleTimeoutSeconds = 60)
    {
        var machine = TestDatabase.Machine();
        machine.IdleTimeoutSeconds = idleTimeoutSeconds;
        await using var db = f.Store.Create();
        db.Machines.Add(machine);
        await db.SaveChangesAsync();
        return machine;
    }

    private static async Task<int> CountCommandsAsync(Fixture f, Guid machineId)
    {
        await using var db = f.Store.Create();
        return await db.MachineAgentCommands.CountAsync(x => x.MachineId == machineId);
    }

    // T006-TC01 (AC1): a machine idle beyond its threshold, with nothing in flight, no
    // pending wake, a healthy probe set and no outstanding command gets exactly one Pending
    // poweroff command with the D010 default TTL, logged at information level.
    [Fact]
    public async Task IdleMachineBeyondThresholdIsEnqueuedOnceWithDefaultTtl()
    {
        await using var f = new Fixture();
        var machine = await SeedMachineAsync(f);
        f.Activity.Begin(machine.Id);
        f.Activity.End(machine.Id);
        f.Clock.Advance(TimeSpan.FromSeconds(120));
        var snapshot = SnapshotWithChecks((machine, [MachineHealthStatus.Healthy]));

        await f.Worker.EvaluateAsync([machine], snapshot, default);

        await using (var db = f.Store.Create())
        {
            var command = Assert.Single(await db.MachineAgentCommands.AsNoTracking().ToListAsync());
            Assert.Equal(machine.Id, command.MachineId);
            Assert.Equal(MachineAgentCommandType.Poweroff, command.Type);
            Assert.Equal(MachineAgentCommandStatus.Pending, command.Status);
            // The configured default TTL applies; the worker never invents per-machine TTLs.
            Assert.Equal(f.Clock.GetUtcNow().UtcDateTime.AddSeconds(300), command.ExpiresAtUtc);
        }
        Assert.Contains(f.Logger.Entries,
            entry => entry.Level == LogLevel.Information && entry.Message.Contains(machine.Id.ToString()));
    }

    // T006-TC02 (AC2): an in-flight routed request blocks the enqueue even when the machine
    // is idle beyond the threshold and every other gate passes.
    [Fact]
    public async Task InFlightRequestBlocksEnqueue()
    {
        await using var f = new Fixture();
        var machine = await SeedMachineAsync(f);
        f.Activity.Begin(machine.Id);
        f.Clock.Advance(TimeSpan.FromSeconds(120)); // LastRequest ages; the request stays in flight.

        await f.Worker.EvaluateAsync([machine], SnapshotWithChecks((machine, [MachineHealthStatus.Healthy])), default);

        Assert.Equal(0, await CountCommandsAsync(f, machine.Id));
    }

    // T006-TC03 (AC2): activity within the threshold (idle 30s of 60s) blocks the enqueue.
    [Fact]
    public async Task RecentActivityBlocksEnqueue()
    {
        await using var f = new Fixture();
        var machine = await SeedMachineAsync(f);
        f.Activity.Begin(machine.Id);
        f.Activity.End(machine.Id);
        f.Clock.Advance(TimeSpan.FromSeconds(30));

        await f.Worker.EvaluateAsync([machine], SnapshotWithChecks((machine, [MachineHealthStatus.Healthy])), default);

        Assert.Equal(0, await CountCommandsAsync(f, machine.Id));
    }

    // T006-TC13 (added, boundary variant of TC03): idle exactly at the threshold is
    // eligible — the boundary is inclusive.
    [Fact]
    public async Task ActivityExactlyAtThresholdIsEligible()
    {
        await using var f = new Fixture();
        var machine = await SeedMachineAsync(f);
        f.Activity.Begin(machine.Id);
        f.Activity.End(machine.Id);
        f.Clock.Advance(TimeSpan.FromSeconds(60)); // Exactly the 60s threshold.

        await f.Worker.EvaluateAsync([machine], SnapshotWithChecks((machine, [MachineHealthStatus.Healthy])), default);

        Assert.Equal(1, await CountCommandsAsync(f, machine.Id));
    }

    // T006-TC04 (AC2): a pending wake wait for the machine blocks the enqueue. The activity
    // tracker does not cover the wake-wait window, so the worker gates on the coordinator.
    [Fact]
    public async Task PendingWakeWaitBlocksEnqueue()
    {
        await using var f = new Fixture();
        var machine = await SeedMachineAsync(f);
        f.Activity.Begin(machine.Id);
        f.Activity.End(machine.Id);
        f.Clock.Advance(TimeSpan.FromSeconds(120));
        using var cancel = new CancellationTokenSource();
        var wait = f.Coordinator.WaitAsync(TargetWakeCoordinatorTests.Target(machine: machine.Id), cancel.Token);
        Assert.True(f.Coordinator.HasPendingWake(machine.Id));

        await f.Worker.EvaluateAsync([machine], SnapshotWithChecks((machine, [MachineHealthStatus.Healthy])), default);

        Assert.Equal(0, await CountCommandsAsync(f, machine.Id));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

    // T006-TC05 (AC2): one Unhealthy health check blocks the enqueue even when the other
    // checks of the machine are Healthy.
    [Fact]
    public async Task UnhealthyCheckBlocksEnqueue()
    {
        await using var f = new Fixture();
        var machine = await SeedMachineAsync(f);
        f.Activity.Begin(machine.Id);
        f.Activity.End(machine.Id);
        f.Clock.Advance(TimeSpan.FromSeconds(120));

        await f.Worker.EvaluateAsync([machine],
            SnapshotWithChecks((machine, [MachineHealthStatus.Healthy, MachineHealthStatus.Unhealthy])), default);

        Assert.Equal(0, await CountCommandsAsync(f, machine.Id));
    }

    // T006-TC06 (AC2, D007): a machine with no recorded activity has no idle baseline and
    // is never eligible.
    [Fact]
    public async Task NoRecordedActivityIsNotEligible()
    {
        await using var f = new Fixture();
        var machine = await SeedMachineAsync(f);

        await f.Worker.EvaluateAsync([machine], SnapshotWithChecks((machine, [MachineHealthStatus.Healthy])), default);

        Assert.Equal(0, await CountCommandsAsync(f, machine.Id));
    }

    // T006-TC07 (AC3, D007): a machine with no health checks configured is healthy by
    // absence and is enqueued when the other gates pass.
    [Fact]
    public async Task MachineWithoutHealthChecksIsHealthyByAbsence()
    {
        await using var f = new Fixture();
        var machine = await SeedMachineAsync(f);
        f.Activity.Begin(machine.Id);
        f.Activity.End(machine.Id);
        f.Clock.Advance(TimeSpan.FromSeconds(120));

        await f.Worker.EvaluateAsync([machine], SnapshotWithChecks((machine, [])), default);

        Assert.Equal(1, await CountCommandsAsync(f, machine.Id));
    }

    // T006-TC08 (AC4, D007): an existing Pending poweroff is not duplicated — the idempotent
    // enqueue returns the same command and no second row is created.
    [Fact]
    public async Task ExistingPendingPoweroffIsNotDuplicated()
    {
        await using var f = new Fixture();
        var machine = await SeedMachineAsync(f);
        var now = f.Clock.GetUtcNow().UtcDateTime;
        await using (var db = f.Store.Create())
        {
            db.MachineAgentCommands.Add(new MachineAgentCommand
            {
                MachineId = machine.Id,
                Type = MachineAgentCommandType.Poweroff,
                Status = MachineAgentCommandStatus.Pending,
                CreatedAtUtc = now.AddSeconds(-60),
                ExpiresAtUtc = now.AddSeconds(240)
            });
            await db.SaveChangesAsync();
        }
        f.Activity.Begin(machine.Id);
        f.Activity.End(machine.Id);
        f.Clock.Advance(TimeSpan.FromSeconds(120));

        await f.Worker.EvaluateAsync([machine], SnapshotWithChecks((machine, [MachineHealthStatus.Healthy])), default);

        await using (var db = f.Store.Create())
        {
            var command = Assert.Single(await db.MachineAgentCommands.AsNoTracking().ToListAsync());
            Assert.Equal(MachineAgentCommandStatus.Pending, command.Status);
            // The original command remains; nothing was enqueued on top of it.
            Assert.Equal(now.AddSeconds(-60), command.CreatedAtUtc);
        }
    }

    // T006-TC09 (AC5): a machine with IdleTimeoutSeconds null (blank) is skipped entirely —
    // never evaluated or enqueued, even when it would otherwise pass every gate.
    [Fact]
    public async Task DisabledMachineIsNeverEvaluatedOrEnqueued()
    {
        await using var f = new Fixture();
        var machine = await SeedMachineAsync(f, idleTimeoutSeconds: null);
        f.Activity.Begin(machine.Id);
        f.Activity.End(machine.Id);
        f.Clock.Advance(TimeSpan.FromHours(24));

        await f.Worker.EvaluateAsync([machine], SnapshotWithChecks((machine, [MachineHealthStatus.Healthy])), default);

        Assert.Equal(0, await CountCommandsAsync(f, machine.Id));
        Assert.Empty(f.Logger.Entries);
    }

    // T006-TC11 (AC7): a machine whose evaluation throws — the concurrent-delete foreign-key
    // race on enqueue (T003 carry-forward) — is contained: the next machine is still
    // enqueued, no exception escapes the tick logic and the failure is logged by type only.
    [Fact]
    public async Task OneMachinesFailureDoesNotStopOthersOrEscape()
    {
        await using var f = new Fixture();
        var machineA = await SeedMachineAsync(f);
        var machineB = await SeedMachineAsync(f);
        foreach (var machine in new[] { machineA, machineB })
        {
            f.Activity.Begin(machine.Id);
            f.Activity.End(machine.Id);
        }
        f.Clock.Advance(TimeSpan.FromSeconds(120));
        // Machine A is deleted after the candidate list was captured: its enqueue hits the
        // foreign-key race inside its own isolated scope.
        await using (var db = f.Store.Create())
        {
            var gone = await db.Machines.SingleAsync(x => x.Id == machineA.Id);
            db.Machines.Remove(gone);
            await db.SaveChangesAsync();
        }

        await f.Worker.EvaluateAsync([machineA, machineB], SnapshotWithChecks(), default);

        Assert.Equal(1, await CountCommandsAsync(f, machineB.Id));
        Assert.Equal(0, await CountCommandsAsync(f, machineA.Id));
        var failure = Assert.Single(f.Logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.Contains(machineA.Id.ToString(), failure.Message);
        Assert.Contains(nameof(DbUpdateException), failure.Message);
        // Type-only discipline: the SQL-level detail never reaches the log.
        Assert.DoesNotContain("FOREIGN KEY", failure.Message);
    }

    // T006-TC15 (added, D007 health edges): a machine absent from a fresh snapshot has no
    // checks configured and is healthy; a machine whose checks carry no result yet is not
    // treated as healthy (unprobed health must not power a machine off).
    [Fact]
    public async Task HealthSnapshotEdgesDistinguishNoChecksFromUnprobedChecks()
    {
        await using var f = new Fixture();
        var absent = await SeedMachineAsync(f);
        var unprobed = await SeedMachineAsync(f);
        foreach (var machine in new[] { absent, unprobed })
        {
            f.Activity.Begin(machine.Id);
            f.Activity.End(machine.Id);
        }
        f.Clock.Advance(TimeSpan.FromSeconds(120));

        // The snapshot lists only the unprobed machine: its check exists but has no result.
        await f.Worker.EvaluateAsync([absent, unprobed], SnapshotWithChecks((unprobed, [null])), default);

        // Absent from the snapshot ⇒ no checks configured ⇒ healthy (D007).
        Assert.Equal(1, await CountCommandsAsync(f, absent.Id));
        // Checks present but unprobed ⇒ not healthy ⇒ blocked.
        Assert.Equal(0, await CountCommandsAsync(f, unprobed.Id));
    }
}