using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wolai.Web.Data;
using Wolai.Web.Data.Models;

namespace Wolai.Web.Services;

public sealed class MachineHealthWorker(
    IServiceScopeFactory scopeFactory,
    MachineHealthState state,
    IOptions<MachineHealthOptions> options,
    TimeProvider timeProvider,
    ILogger<MachineHealthWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(options.Value.IntervalSeconds);
        var origin = timeProvider.GetTimestamp();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await CheckAllAsync(stoppingToken);

                // Stay on a fixed cadence, skipping missed ticks rather than overlapping or catching up.
                var elapsed = timeProvider.GetElapsedTime(origin);
                var nextTick = TimeSpan.FromTicks((elapsed.Ticks / interval.Ticks + 1) * interval.Ticks);
                await Task.Delay(nextTick - elapsed, timeProvider, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown, including in-flight network checks.
        }
    }

    private async Task CheckAllAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WolaiDbContext>();
            var machines = await db.Machines.AsNoTracking().Include(x => x.HealthChecks).Include(x => x.Providers)
                .AsSplitQuery().OrderBy(x => x.Name).ToListAsync(cancellationToken);
            var hasCredentials = await db.UnifiCredentials.AnyAsync(cancellationToken);
            var configuration = machines.Select(machine => new MachineHealthMachine(
                machine.Id, machine.Name, machine.Description, machine.IpAddress, machine.MacAddress,
                machine.HealthChecks.OrderBy(x => x.Name).Select(check => new MachineHealthCheck(
                    check.Id, check.Name, check.Type, check.Target))
                    .Concat(machine.Providers.Where(p => !string.IsNullOrEmpty(p.HealthCheckPath)).Select(p =>
                        new MachineHealthCheck(p.Id, p.Name, HealthCheckType.Http,
                            new Uri(p.BaseUri, p.HealthCheckPath).AbsoluteUri, p.Id, p.Revision)))
                    .ToImmutableArray(),
                // Agent card state (T004): heartbeat plus the token configured-state bool only —
                // stored tokens never enter the dashboard projection.
                machine.LastSeenAt, machine.AgentToken != null)).ToImmutableArray();
            var providers = machines.SelectMany(m => m.Providers).ToDictionary(p => p.Id);
            state.Reconcile(configuration, hasCredentials);

            var health = scope.ServiceProvider.GetRequiredService<MachineHealthService>();
            await Parallel.ForEachAsync(configuration.SelectMany(x => x.HealthChecks), new ParallelOptions
            {
                MaxDegreeOfParallelism = options.Value.MaxConcurrency,
                CancellationToken = cancellationToken
            }, async (check, token) =>
            {
                MachineHealthStatus status;
                try
                {
                    var healthy = await health.IsHealthyAsync(new HealthCheck
                    {
                        Id = check.Id, Name = check.Name, Type = check.Type, Target = check.Target
                    }, token, check.ProviderId is Guid providerId &&
                        providers[providerId].HealthCheckUseAuthentication &&
                        providers[providerId].AuthenticationType == ProviderAuthenticationType.Bearer
                            ? providers[providerId].BearerToken : null);
                    status = healthy ? MachineHealthStatus.Healthy : MachineHealthStatus.Unhealthy;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Log IDs, not URLs which could contain credentials or tokens.
                    logger.LogWarning("Health check {CheckId} failed with {ErrorType}.", check.Id, ex.GetType().Name);
                    status = MachineHealthStatus.Error;
                }
                state.SetResult(check, new MachineHealthResult(status, timeProvider.GetUtcNow()));
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError("Could not refresh machine health monitoring: {ErrorType}.", ex.GetType().Name);
            state.SetMonitoringError();
        }
    }
}
