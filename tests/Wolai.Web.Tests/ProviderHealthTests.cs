using System.Collections.Immutable;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wolai.Web.Data.Models;
using Wolai.Web.Services;

namespace Wolai.Web.Tests;

public sealed class ProviderHealthTests
{
    [Fact]
    public async Task AuthenticationIsPerRequestAndHttpFailuresAreUnhealthy()
    {
        var observed = new List<string?>();
        using var client = new HttpClient(new Handler(request =>
        {
            observed.Add(request.Headers.Authorization?.ToString());
            return new HttpResponseMessage(observed.Count == 3 ? HttpStatusCode.Found : HttpStatusCode.OK);
        }));
        var service = new MachineHealthService(client);
        var check = new HealthCheck { Name = "provider", Type = HealthCheckType.Http, Target = "https://example.test/health" };
        Assert.True(await service.IsHealthyAsync(check, bearerToken: "token-a"));
        Assert.True(await service.IsHealthyAsync(check));
        Assert.False(await service.IsHealthyAsync(check, bearerToken: "token-b"));
        Assert.Equal(new string?[] { "Bearer token-a", null, "Bearer token-b" }, observed);
        Assert.Null(client.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public void ChangedOrDeletedProviderChecksDiscardResultsAndRejectLateResults()
    {
        var state = new MachineHealthState();
        var check = new MachineHealthCheck(Guid.NewGuid(), "provider", HealthCheckType.Http, "http://host/health", Guid.NewGuid(), Guid.NewGuid());
        MachineHealthMachine Machine(MachineHealthCheck c) => new(Guid.NewGuid(), "machine", null, "127.0.0.1", "00:11:22:33:44:55", [c]);
        state.Reconcile([Machine(check)], false);
        state.SetResult(check, new(MachineHealthStatus.Healthy, DateTimeOffset.UtcNow));
        Assert.Single(state.Snapshot.Results);
        var changed = check with { Revision = Guid.NewGuid() };
        state.Reconcile([Machine(changed)], false);
        Assert.Empty(state.Snapshot.Results);
        state.SetResult(check, new(MachineHealthStatus.Healthy, DateTimeOffset.UtcNow));
        Assert.Empty(state.Snapshot.Results);
        state.SetResult(changed, new(MachineHealthStatus.Unhealthy, DateTimeOffset.UtcNow));
        state.Reconcile([], false);
        Assert.Empty(state.Snapshot.Results);
    }

    [Fact]
    public async Task WorkerPublishesProviderChecksWithoutSecretsAndRefreshesAfterTokenRotation()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        var provider = TestDatabase.Provider(machine, token: "worker-secret");
        provider.HealthCheckPath = "/health";
        await using (var db = store.Create()) { db.Machines.Add(machine); await db.SaveChangesAsync(); }
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        using var client = new HttpClient(new Handler(request =>
        {
            seen.Enqueue(request.Headers.Authorization?.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var services = new ServiceCollection();
        store.Register(services); services.AddSingleton(new MachineHealthService(client));
        using var root = services.BuildServiceProvider();
        var state = new MachineHealthState();
        using var worker = new MachineHealthWorker(root.GetRequiredService<IServiceScopeFactory>(), state,
            Options.Create(new MachineHealthOptions { IntervalSeconds = 1, MaxConcurrency = 2, StaleAfterSeconds = 3 }),
            TimeProvider.System, NullLogger<MachineHealthWorker>.Instance);
        await worker.StartAsync(default);
        try
        {
            await WaitFor(() => state.Snapshot.Results.Count == 1);
            Assert.Contains("Bearer worker-secret", seen);
            Assert.DoesNotContain("worker-secret", System.Text.Json.JsonSerializer.Serialize(state.Snapshot));
            var oldCheck = Assert.Single(Assert.Single(state.Snapshot.Machines).HealthChecks);
            await using (var db = store.Create())
            {
                var saved = await db.InferenceProviders.SingleAsync();
                saved.BearerToken = "rotated-worker-secret";
                await db.SaveChangesAsync();
            }
            await WaitFor(() => seen.Contains("Bearer rotated-worker-secret"));
            var newCheck = Assert.Single(Assert.Single(state.Snapshot.Machines).HealthChecks);
            Assert.NotEqual(oldCheck.Revision, newCheck.Revision);
            Assert.Equal(MachineHealthStatus.Healthy, state.Snapshot.Results[newCheck.Id].Status);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task TimeoutIsUnhealthyButCallerCancellationPropagates()
    {
        using var client = new HttpClient(new BlockingHandler()) { Timeout = TimeSpan.FromMilliseconds(30) };
        var service = new MachineHealthService(client);
        var check = new HealthCheck { Name = "timeout", Type = HealthCheckType.Http, Target = "http://example.test/health" };
        Assert.False(await service.IsHealthyAsync(check));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.IsHealthyAsync(check, cancellation.Token));
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 300; i++) { if (condition()) return; await Task.Delay(20); }
        Assert.Fail("Timed out waiting for health monitoring.");
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(handle(request));
    }
}
