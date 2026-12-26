using System.Net;
using System.Net.Http.Headers;
using Wolai.Web.Services;

namespace Wolai.Web.Proxy;

public sealed class WakeWaitException(string message) : Exception(message);

public interface ITargetWakeOperations
{
    Task<bool> IsReadyAsync(WakeTarget target, CancellationToken cancellationToken);
    Task WakeAsync(Guid machineId, CancellationToken cancellationToken);
}

public sealed class TargetWakeOperations(HttpClient client, IServiceScopeFactory scopes) : ITargetWakeOperations
{
    public async Task<bool> IsReadyAsync(WakeTarget target, CancellationToken cancellationToken)
    {
        if (target.HealthUri is null)
            throw new WakeWaitException("The selected target requires a provider health-check path.");
        using var request = new HttpRequestMessage(HttpMethod.Get, target.HealthUri);
        if (target.HealthToken is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.HealthToken);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new WakeWaitException("The provider readiness check was not authorized. Check its authentication settings.");
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { return false; }
    }

    public async Task WakeAsync(Guid machineId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<MachineWakeService>().WakeAsync(machineId, cancellationToken);
    }
}

// One instance per web process. No request bodies or caller tokens are retained here.
public sealed class TargetWakeCoordinator : IDisposable
{
    private readonly object _gate = new();
    private readonly ITargetWakeOperations _operations;
    private readonly TimeProvider _clock;
    private readonly CancellationToken _stopping;
    private readonly ILogger<TargetWakeCoordinator> _logger;
    private readonly Dictionary<(Guid, Guid), int> _waiting = new();
    private readonly Dictionary<ProbeKey, Session> _sessions = new();
    private readonly Dictionary<Guid, MachineState> _machines = new();
    private readonly ITimer _cleanup;

    private sealed record ProbeKey(Guid ProviderId, Guid Revision, string? Uri, int Poll, int Timeout);
    private sealed class Session(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task Task { get; set; } = Task.CompletedTask;
        public int Users;
    }
    private sealed class MachineState
    {
        public readonly Dictionary<Guid, int> Cooldowns = new();
        public long? LastWake;
        public Task? WakeTask;
    }

    public TargetWakeCoordinator(ITargetWakeOperations operations, TimeProvider clock,
        IHostApplicationLifetime lifetime, ILogger<TargetWakeCoordinator> logger)
    {
        _operations = operations; _clock = clock; _stopping = lifetime.ApplicationStopping; _logger = logger;
        _cleanup = clock.CreateTimer(_ => Cleanup(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public async Task WaitAsync(WakeTarget target, CancellationToken cancellationToken)
    {
        if (!target.Policy.Enabled) return;
        cancellationToken.ThrowIfCancellationRequested();
        var policy = target.Policy;
        var queueKey = (target.VirtualModelId, target.ModelId);
        var key = new ProbeKey(target.ProviderId, target.ProviderRevision, target.HealthUri?.AbsoluteUri,
            policy.PollSeconds, policy.CheckTimeoutSeconds);
        var registration = Guid.NewGuid();
        Session session;
        lock (_gate)
        {
            _stopping.ThrowIfCancellationRequested();
            var waiting = _waiting.GetValueOrDefault(queueKey);
            if (waiting >= policy.MaxWaitingRequests)
                throw new WakeWaitException("The selected target's startup queue is full. Please try again later.");
            _waiting[queueKey] = waiting + 1;
            if (!_machines.TryGetValue(target.MachineId, out var machine))
                _machines[target.MachineId] = machine = new();
            machine.Cooldowns.Add(registration, policy.CooldownSeconds);
            if (!_sessions.TryGetValue(key, out session!))
            {
                session = new(CancellationTokenSource.CreateLinkedTokenSource(_stopping));
                _sessions.Add(key, session);
                session.Task = RunAsync(target, session.Cancellation.Token);
                // Observe failures even when every waiting client disconnects.
                _ = session.Task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            session.Users++;
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(policy.DeadlineSeconds), _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token, _stopping);
        try
        {
            await session.Task.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested && !_stopping.IsCancellationRequested)
        {
            throw new WakeWaitException("The selected target did not become ready before its startup deadline.");
        }
        finally
        {
            lock (_gate)
            {
                if (--_waiting[queueKey] == 0) _waiting.Remove(queueKey);
                _machines[target.MachineId].Cooldowns.Remove(registration);
                if (--session.Users == 0)
                {
                    _sessions.Remove(key);
                    session.Cancellation.Cancel();
                    _ = session.Task.ContinueWith(_ => session.Cancellation.Dispose(), CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }
    }

    // Idle power-off gate (T006): true while this machine has a registered wake waiter or an
    // in-flight wake request. Read-only query over the existing per-machine state; never mutates it.
    public bool HasPendingWake(Guid machineId)
    {
        lock (_gate)
        {
            return _machines.TryGetValue(machineId, out var state) &&
                (state.WakeTask is { IsCompleted: false } || state.Cooldowns.Count > 0);
        }
    }

    private async Task RunAsync(WakeTarget target, CancellationToken cancellationToken)
    {
        // Do not execute operations while the registration lock is held.
        await Task.Yield();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var check = new CancellationTokenSource(TimeSpan.FromSeconds(target.Policy.CheckTimeoutSeconds), _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(check.Token, cancellationToken);
            try
            {
                if (await _operations.IsReadyAsync(target, linked.Token)) return;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            cancellationToken.ThrowIfCancellationRequested();
            await EnsureWakeAsync(target.MachineId, cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(target.Policy.PollSeconds), _clock, cancellationToken);
        }
    }

    private async Task EnsureWakeAsync(Guid machineId, CancellationToken cancellationToken)
    {
        Task? wake;
        lock (_gate)
        {
            var state = _machines[machineId];
            if (state.WakeTask is { IsCompleted: false }) wake = state.WakeTask;
            else if (state.Cooldowns.Count == 0) return;
            else if (state.LastWake is { } last &&
                _clock.GetElapsedTime(last).TotalSeconds < state.Cooldowns.Values.Max())
            {
                // Share a failed attempt too, rather than silently polling through a
                // gateway failure until each concurrent request's deadline expires.
                if (state.WakeTask is { IsFaulted: true }) wake = state.WakeTask;
                else return;
            }
            else
            {
                state.LastWake = _clock.GetTimestamp();
                wake = state.WakeTask = SendWakeAsync(machineId);
                _ = wake.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        await wake.WaitAsync(cancellationToken);
    }

    private async Task SendWakeAsync(Guid machineId)
    {
        await Task.Yield();
        try { await _operations.WakeAsync(machineId, _stopping); }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // Avoid logging exception messages that could contain credentials or URLs.
            _logger.LogWarning("Wake request failed for machine {MachineId} ({ErrorType}).", machineId, ex.GetType().Name);
            throw new WakeWaitException("The machine could not be woken. Check its UniFi configuration.");
        }
    }

    private void Cleanup()
    {
        lock (_gate)
        {
            foreach (var pair in _machines.Where(x => x.Value.Cooldowns.Count == 0 &&
                x.Value.WakeTask is not { IsCompleted: false } &&
                (x.Value.LastWake is null || _clock.GetElapsedTime(x.Value.LastWake.Value).TotalSeconds >= 3600)).ToArray())
                _machines.Remove(pair.Key);
        }
    }

    public void Dispose()
    {
        _cleanup.Dispose();
        lock (_gate)
            foreach (var session in _sessions.Values) session.Cancellation.Cancel();
    }
}
