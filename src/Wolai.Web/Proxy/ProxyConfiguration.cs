using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Wolai.Web.Data;
using Wolai.Web.Data.Models;
using Yarp.ReverseProxy.Configuration;

namespace Wolai.Web.Proxy;

// YARP owns immutable snapshots and handles live updates, clients and connection pools.
public sealed class ProxyConfiguration(IServiceScopeFactory scopeFactory) : IProxyConfigProvider
{
    public const string PublicName = "VirtualModel";
    public const string BackendModel = "BackendModel";
    // Credentials follow the exact routing snapshot, but never enter YARP metadata.
    private readonly ConditionalWeakTable<ClusterConfig, Dictionary<string, string?>> _credentials = new();
    internal IReadOnlyDictionary<string, string?> CredentialsFor(ClusterConfig cluster) =>
        _credentials.TryGetValue(cluster, out var credentials)
            ? credentials : throw new InvalidOperationException("Unknown proxy configuration snapshot.");
    private readonly ConditionalWeakTable<ClusterConfig, Dictionary<string, WakeTarget>> _wakeTargets = new();
    internal IReadOnlyDictionary<string, WakeTarget> WakeTargetsFor(ClusterConfig cluster) => _wakeTargets.GetValue(cluster,
        _ => throw new InvalidOperationException("Unknown proxy configuration snapshot."));
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private static readonly RouteConfig[] Routes =
    [
        new() { RouteId = "openai", ClusterId = "entry", Match = new() { Path = "/v1/{**remainder}" } }
    ];
    private readonly InMemoryConfigProvider _provider = new(Routes, [new() { ClusterId = "entry" }]);

    public IProxyConfig GetConfig() => _provider.GetConfig();

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WolaiDbContext>();
            var models = await db.VirtualModels.AsNoTracking()
                .Where(x => x.Enabled).Include(x => x.Targets)
                .ThenInclude(x => x.Model).ThenInclude(x => x.InferenceProvider).ThenInclude(x => x.Machine)
                .AsSplitQuery().ToListAsync(cancellationToken);

            var clusters = new List<ClusterConfig> { new() { ClusterId = "entry" } };
            foreach (var model in models)
            {
                // DestinationState.Model is mutable in YARP. Use new IDs per snapshot so a
                // configuration refresh cannot change the address/model of a waiting request.
                var revision = Guid.NewGuid().ToString("N");
                string DestinationId(VirtualModelTarget target) => $"{target.ModelId}:{revision}";
                var cluster = new ClusterConfig
                {
                    ClusterId = model.Id.ToString(),
                    LoadBalancingPolicy = "RoundRobin",
                    // Force a new runtime snapshot even for token-only or no-op refreshes.
                    Metadata = new Dictionary<string, string>
                    {
                        [PublicName] = model.Name, ["ConfigurationRevision"] = revision
                    },
                    Destinations = model.Targets.ToDictionary(DestinationId,
                        target => new DestinationConfig
                        {
                            Address = target.Model.InferenceProvider.BaseUri.AbsoluteUri,
                            Metadata = new Dictionary<string, string> { [BackendModel] = target.Model.Name }
                        })
                };
                _credentials.Add(cluster, model.Targets.ToDictionary(DestinationId,
                    t => t.Model.InferenceProvider.AuthenticationType == ProviderAuthenticationType.Bearer
                        ? t.Model.InferenceProvider.BearerToken : null));
                _wakeTargets.Add(cluster, model.Targets.ToDictionary(DestinationId, t =>
                {
                    var provider = t.Model.InferenceProvider;
                    return new WakeTarget
                    {
                        VirtualModelId = model.Id, ModelId = t.ModelId, MachineId = provider.MachineId,
                        ProviderId = provider.Id, ProviderRevision = provider.Revision, Policy = WakePolicy.From(t),
                        HealthUri = string.IsNullOrWhiteSpace(provider.HealthCheckPath) ? null : new Uri(provider.BaseUri, provider.HealthCheckPath),
                        HealthToken = provider.HealthCheckUseAuthentication && provider.AuthenticationType == ProviderAuthenticationType.Bearer
                            ? provider.BearerToken : null
                    };
                }));
                clusters.Add(cluster);
            }
            _provider.Update(Routes, clusters);
        }
        finally
        {
            _refreshLock.Release();
        }
    }
}
