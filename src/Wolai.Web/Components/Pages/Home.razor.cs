using System.Net;
using Wolai.Web.Services;

namespace Wolai.Web.Components.Pages;

/// <summary>
/// Dashboard logic: health-snapshot subscription, the 5-second presentation refresh timer and
/// the wake flow with its UniFi error handling. Markup lives in Home.razor (DEC-001); this
/// logic moved verbatim from the previous @code block in T002.
/// </summary>
public partial class Home
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Dictionary<Guid, string> _wakeMessages = new();
    private readonly Dictionary<Guid, PowerOffMessage> _powerOffMessages = new();
    private MachineHealthSnapshot _snapshot = new(false, false, false, [],
        System.Collections.Immutable.ImmutableDictionary<Guid, MachineHealthResult>.Empty);
    private MachineHealthState.Subscription? _subscription;
    private Task? _watchTask;
    private Task? _ageTask;
    private readonly List<Task> _wakeExpiryTasks = [];
    private WakeProgress _wakeProgress = null!;
    private bool _disposed;
    private Guid? _wakingMachine;

    // Power-off flow (T004): the machine whose inline confirmation is open and the machine with an
    // enqueue in flight (mirrors the _wakingMachine guard; D007 idempotent enqueue is the backstop).
    private Guid? _confirmingPowerOff;
    private Guid? _poweringOff;

    protected override void OnInitialized() => _wakeProgress = new WakeProgress(Clock);

    protected override Task OnAfterRenderAsync(bool firstRender)
    {
        // Subscribe only after interactive rendering; never start checks from a browser circuit.
        if (firstRender)
        {
            _subscription = HealthState.Subscribe();
            _watchTask = WatchAsync(_subscription, _cancellation.Token);
            _ageTask = RefreshAgeAsync(_cancellation.Token);
        }
        return Task.CompletedTask;
    }

    private async Task WatchAsync(MachineHealthState.Subscription subscription, CancellationToken token)
    {
        try
        {
            await foreach (var snapshot in subscription.Reader.ReadAllAsync(token))
            {
                await InvokeAsync(() =>
                {
                    if (_disposed) return;
                    _snapshot = snapshot;
                    _wakeProgress.Evaluate(_snapshot, HealthOptions.Value.StaleAfterSeconds);
                    StateHasChanged();
                });
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task RefreshAgeAsync(CancellationToken token)
    {
        // Presentation only: stale indicators still update if the worker stops publishing.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), Clock);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
                await InvokeAsync(() => { if (!_disposed) StateHasChanged(); });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private static string StatusClass(MachineHealthResult? result) => result?.Status switch
    {
        MachineHealthStatus.Healthy => "healthy",
        MachineHealthStatus.Unhealthy => "unhealthy",
        _ => "unknown"
    };

    private static string StatusText(MachineHealthStatus status) => status switch
    {
        MachineHealthStatus.Healthy => "Healthy",
        MachineHealthStatus.Unhealthy => "Unhealthy",
        MachineHealthStatus.Error => "Check error",
        _ => "Not checked yet"
    };

    private async Task WakeAsync(Guid machineId)
    {
        if (_wakingMachine is not null || !_snapshot.HasCredentials || _wakeProgress.IsActive(machineId))
            return;

        _wakingMachine = machineId;
        _wakeMessages.Remove(machineId);
        try
        {
            await MachineWake.WakeAsync(machineId, _cancellation.Token);
            if (_disposed) return;
            _wakeProgress.Start(machineId);
            _wakeExpiryTasks.RemoveAll(task => task.IsCompleted);
            _wakeExpiryTasks.Add(ExpireWakeAsync(_cancellation.Token));
            _wakeMessages[machineId] = "Wake request accepted by UniFi. This does not confirm the machine is awake.";
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _wakeMessages[machineId] = "UniFi rejected the request. Check the saved credentials and account permissions.";
        }
        catch (Exception)
        {
            // Do not log request details that could contain credential data.
            _wakeMessages[machineId] = "Could not send the wake request. Check the saved gateway, credentials and connection.";
        }
        finally
        {
            _wakingMachine = null;
        }
    }

    private async Task ExpireWakeAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(300), Clock, token);
            await InvokeAsync(() =>
            {
                if (_disposed) return;
                _wakeProgress.Evaluate(_snapshot, HealthOptions.Value.StaleAfterSeconds);
                StateHasChanged();
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task ConfirmPowerOffAsync(Guid machineId)
    {
        if (_poweringOff is not null)
            return;

        _poweringOff = machineId;
        _powerOffMessages.Remove(machineId);
        try
        {
            var command = await MachinePower.PowerOffAsync(machineId, _cancellation.Token);
            _powerOffMessages[machineId] = PowerOffMessages.ForEnqueuedCommand(command, Clock.GetUtcNow());
            _confirmingPowerOff = null;
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            // Component disposed mid-request; nothing left to message.
        }
        catch (Exception ex)
        {
            // Fixed message only — exception details never reach the page (PowerOffMessages contract).
            _powerOffMessages[machineId] = PowerOffMessages.ForFailure(ex);
        }
        finally
        {
            _poweringOff = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _subscription?.Dispose();
        await _cancellation.CancelAsync();
        if (_watchTask is not null)
            await _watchTask;
        if (_ageTask is not null)
            await _ageTask;
        await Task.WhenAll(_wakeExpiryTasks);
        _cancellation.Dispose();
    }
}