using Microsoft.EntityFrameworkCore;
using Wolai.Web.Data;
using Yarp.ReverseProxy.Configuration;

namespace Wolai.Web.Proxy;

// YARP owns immutable snapshots and handles live updates, clients and connection pools.
public sealed class ProxyConfiguration(IServiceScopeFactory scopeFactory) : IProxyConfigProvider
{
    public const string PublicName = "VirtualModel";
    public const string BackendModel = "BackendModel";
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
                .ThenInclude(x => x.Model).ThenInclude(x => x.Machine)
                .AsSplitQuery().ToListAsync(cancellationToken);

            var clusters = new List<ClusterConfig> { new() { ClusterId = "entry" } };
            clusters.AddRange(models.Select(model => new ClusterConfig
            {
                ClusterId = model.Id.ToString(),
                LoadBalancingPolicy = "RoundRobin",
                Metadata = new Dictionary<string, string> { [PublicName] = model.Name },
                Destinations = model.Targets.ToDictionary(target => target.ModelId.ToString(),
                    target => new DestinationConfig
                    {
                        Address = new UriBuilder("http", target.Model.Machine.IpAddress, target.Model.Port).Uri.AbsoluteUri,
                        Metadata = new Dictionary<string, string> { [BackendModel] = target.Model.Name }
                    })
            }));
            _provider.Update(Routes, clusters);
        }
        finally
        {
            _refreshLock.Release();
        }
    }
}
