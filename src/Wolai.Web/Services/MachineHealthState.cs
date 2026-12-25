using System.Collections.Immutable;
using System.Threading.Channels;
using Wolai.Web.Data.Models;

namespace Wolai.Web.Services;

public enum MachineHealthStatus { Unknown, Healthy, Unhealthy, Error }

public sealed record MachineHealthCheck(Guid Id, string Name, HealthCheckType Type, string Target,
    Guid? ProviderId = null, Guid? Revision = null);
/// <summary>Machine card projection. Secret-free by contract: the agent token is carried only as
/// the HasAgentToken configured-state bool (T004-TC07/AC5).</summary>
public sealed record MachineHealthMachine(Guid Id, string Name, string? Description,
    string IpAddress, string MacAddress, ImmutableArray<MachineHealthCheck> HealthChecks,
    DateTime? LastSeenAt = null, bool HasAgentToken = false);
public sealed record MachineHealthResult(MachineHealthStatus Status, DateTimeOffset CheckedAt);
public sealed record MachineHealthSnapshot(
    bool HasConfiguration,
    bool HasCredentials,
    bool MonitoringError,
    ImmutableArray<MachineHealthMachine> Machines,
    ImmutableDictionary<Guid, MachineHealthResult> Results);

/// <summary>Process-local state. Subscribers receive their own bounded, latest-snapshot channel.</summary>
public sealed class MachineHealthState
{
    private readonly object _gate = new();
    private readonly HashSet<Subscription> _subscribers = [];
    private MachineHealthSnapshot _snapshot = new(false, false, false, [],
        ImmutableDictionary<Guid, MachineHealthResult>.Empty);

    public MachineHealthSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    public Subscription Subscribe()
    {
        lock (_gate)
        {
            var subscription = new Subscription(this);
            _subscribers.Add(subscription);
            subscription.Channel.Writer.TryWrite(_snapshot);
            return subscription;
        }
    }

    public void Reconcile(ImmutableArray<MachineHealthMachine> machines, bool hasCredentials)
    {
        lock (_gate)
        {
            var previous = _snapshot.Machines.SelectMany(x => x.HealthChecks).ToDictionary(x => x.Id);
            var results = _snapshot.Results.ToBuilder();
            var checks = machines.SelectMany(x => x.HealthChecks).ToDictionary(x => x.Id);
            foreach (var id in results.Keys.ToArray())
            {
                if (!checks.TryGetValue(id, out var check) || !previous.TryGetValue(id, out var old) || check != old)
                    results.Remove(id);
            }
            Publish(_snapshot with
            {
                HasConfiguration = true, HasCredentials = hasCredentials, MonitoringError = false,
                Machines = machines, Results = results.ToImmutable()
            });
        }
    }

    public void SetResult(MachineHealthCheck check, MachineHealthResult result)
    {
        lock (_gate)
        {
            // Never attach an old result to a changed/deleted configuration.
            if (!_snapshot.Machines.SelectMany(x => x.HealthChecks).Contains(check))
                return;
            Publish(_snapshot with { Results = _snapshot.Results.SetItem(check.Id, result) });
        }
    }

    public void SetMonitoringError()
    {
        lock (_gate) Publish(_snapshot with { MonitoringError = true });
    }

    private void Publish(MachineHealthSnapshot snapshot)
    {
        _snapshot = snapshot;
        foreach (var subscriber in _subscribers)
            subscriber.Channel.Writer.TryWrite(snapshot);
    }

    public sealed class Subscription : IDisposable
    {
        private readonly MachineHealthState _owner;
        internal Channel<MachineHealthSnapshot> Channel { get; } =
            System.Threading.Channels.Channel.CreateBounded<MachineHealthSnapshot>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                AllowSynchronousContinuations = false
            });

        internal Subscription(MachineHealthState owner) => _owner = owner;
        public ChannelReader<MachineHealthSnapshot> Reader => Channel.Reader;

        public void Dispose()
        {
            lock (_owner._gate)
            {
                _owner._subscribers.Remove(this);
                Channel.Writer.TryComplete();
            }
        }
    }
}
