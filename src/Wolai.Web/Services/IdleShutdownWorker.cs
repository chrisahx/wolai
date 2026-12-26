using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wolai.Web.Data;
using Wolai.Web.Data.Models;
using Wolai.Web.Proxy;

namespace Wolai.Web.Services;

/// <summary>
/// Per-machine opt-in idle auto-off (T006, D007): each tick, every machine with an
/// IdleTimeoutSeconds threshold and no outstanding Pending/Delivered poweroff command is
/// evaluated through the safety gates — a recorded idle baseline beyond the threshold, no
/// in-flight routed requests, no pending wake wait and a healthy probe set (no checks
/// configured counts as healthy) — and eligible machines get one idempotent TTL'd poweroff
/// command via MachineAgentCommandService (D010 default TTL; the worker never invents
/// per-machine TTLs and never powers off based on the agent heartbeat).
/// </summary>
public sealed class IdleShutdownWorker(
    IServiceScopeFactory scopeFactory,
    MachineActivityTracker activity,
    TargetWakeCoordinator coordinator,
    MachineHealthState health,
    IOptions<IdlePowerOffOptions> options,
    TimeProvider timeProvider,
    ILogger<IdleShutdownWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(options.Value.IntervalSeconds);
        var origin = timeProvider.GetTimestamp();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await TickAsync(stoppingToken);

                // Stay on a fixed cadence, skipping missed ticks rather than overlapping or catching up.
                var elapsed = timeProvider.GetElapsedTime(origin);
                var nextTick = TimeSpan.FromTicks((elapsed.Ticks / interval.Ticks + 1) * interval.Ticks);
                await Task.Delay(nextTick - elapsed, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown.
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WolaiDbContext>();
            // Machines with idle power-off enabled and no outstanding poweroff command, in one
            // round-trip; TryEnqueuePoweroffAsync stays idempotent regardless (D007).
            var machines = await db.Machines.AsNoTracking()
                .Where(x => x.IdleTimeoutSeconds != null && !x.AgentCommands.Any(command =>
                    command.Status == MachineAgentCommandStatus.Pending ||
                    command.Status == MachineAgentCommandStatus.Delivered))
                .OrderBy(x => x.Name)
                .ToListAsync(cancellationToken);
            await EvaluateAsync(machines, health.Snapshot, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError("Could not run idle power-off evaluation: {ErrorType}.", ex.GetType().Name);
        }
    }

    /// <summary>
    /// T006 evaluation seam: evaluates each candidate machine against the health snapshot
    /// captured for this tick, in isolation — one machine's failure never stops the others
    /// and never escapes the hosted loop (AC7). Each eligible machine's enqueue runs in its
    /// own scope so a failure (e.g. the concurrent-delete foreign-key race) cannot poison
    /// another machine's save in the same tick.
    /// </summary>
    public async Task EvaluateAsync(IReadOnlyList<Machine> machines, MachineHealthSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        foreach (var machine in machines)
        {
            try
            {
                if (!IsEligible(machine, snapshot)) continue;
                await using var scope = scopeFactory.CreateAsyncScope();
                var commands = scope.ServiceProvider.GetRequiredService<MachineAgentCommandService>();
                var command = await commands.TryEnqueuePoweroffAsync(machine.Id, cancellationToken: cancellationToken);
                logger.LogInformation("Idle power-off queued for machine {MachineId} (command {CommandId}).",
                    machine.Id, command.Id);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Log IDs and the error type only: exception messages could contain connection strings.
                logger.LogError("Idle power-off evaluation failed for machine {MachineId} ({ErrorType}).",
                    machine.Id, ex.GetType().Name);
            }
        }
    }

    // Gates, cheapest first (T006): threshold set → recorded idle baseline beyond the
    // threshold (boundary inclusive) → nothing in flight → no pending wake → healthy.
    private bool IsEligible(Machine machine, MachineHealthSnapshot snapshot)
    {
        if (machine.IdleTimeoutSeconds is not { } idleTimeoutSeconds) return false;
        if (activity.LastRequest(machine.Id) is not { } lastRequest) return false;
        if (timeProvider.GetUtcNow().UtcDateTime - lastRequest < TimeSpan.FromSeconds(idleTimeoutSeconds)) return false;
        if (activity.InFlight(machine.Id) != 0) return false;
        if (coordinator.HasPendingWake(machine.Id)) return false;
        return IsHealthy(snapshot, machine.Id);
    }

    // D007: no configured checks (or a machine absent from the snapshot) means no probe
    // exists, so the machine is healthy. Otherwise every check must carry a Healthy result;
    // Unhealthy, Error or not-yet-probed checks are not healthy.
    private static bool IsHealthy(MachineHealthSnapshot snapshot, Guid machineId)
    {
        var machine = snapshot.Machines.FirstOrDefault(x => x.Id == machineId);
        if (machine is null || machine.HealthChecks.IsEmpty) return true;
        return machine.HealthChecks.All(check => snapshot.Results.TryGetValue(check.Id, out var result)
            && result.Status == MachineHealthStatus.Healthy);
    }
}