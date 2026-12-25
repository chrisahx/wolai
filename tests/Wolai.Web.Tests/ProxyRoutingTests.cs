using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolai.Web.Data;
using Wolai.Web.Data.Models;
using Wolai.Web.Proxy;
using Yarp.ReverseProxy.Configuration;

namespace Wolai.Web.Tests;

public sealed class ProxyRoutingTests
{
    [Fact]
    public async Task SelectedProviderControlsAuthenticationAndModelIncludingConcurrentRequestsAndRotation()
    {
        await using var host = await ProxyHost.StartAsync();
        var expected = new Dictionary<string, string?> { ["small-a"] = "Bearer token-a", ["small-b"] = "Bearer token-a", ["big"] = "Bearer token-b", ["open"] = null };
        await Task.WhenAll(Enumerable.Range(0, 40).Select(async _ =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
            {
                Content = JsonContent.Create(new { model = "public", messages = Array.Empty<object>() })
            };
            request.Headers.Authorization = new("Bearer", "caller-secret-must-not-leak");
            using var response = await host.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(expected[body.GetProperty("model").GetString()!], body.GetProperty("authorization").GetString());
        }));
        await host.UpdateAsync(async db =>
        {
            var provider = await db.InferenceProviders.SingleAsync(p => p.Name == "A");
            provider.BearerToken = "rotated";
            var vm = await db.VirtualModels.Include(x => x.Targets).SingleAsync();
            foreach (var target in vm.Targets.Where(t => t.ModelId != host.ModelA).ToList()) db.Remove(target);
        });
        using var rotated = await host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "public" });
        var result = await rotated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Bearer rotated", result.GetProperty("authorization").GetString());
        Assert.DoesNotContain("rotated", JsonSerializer.Serialize(host.Configuration.GetConfig().Clusters));
        // Token-only and no-op updates must also replace the runtime secret snapshot.
        await host.UpdateAsync(async db => (await db.InferenceProviders.SingleAsync(p => p.Name == "A")).BearerToken = "token-only-rotation");
        await host.UpdateAsync(_ => Task.CompletedTask);
        using var tokenOnly = await host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "public" });
        var tokenOnlyResult = await tokenOnly.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Bearer token-only-rotation", tokenOnlyResult.GetProperty("authorization").GetString());
        await host.UpdateAsync(async db =>
        {
            var provider = await db.InferenceProviders.SingleAsync(p => p.Name == "A");
            provider.AuthenticationType = ProviderAuthenticationType.None; provider.BearerToken = null;
            provider.Models.Single(m => m.Id == host.ModelA).Name = "renamed";
        }, includeModels: true);
        using var final = await host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "public" });
        result = await final.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("renamed", result.GetProperty("model").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("authorization").ValueKind);
    }

    [Fact]
    public async Task CatalogValidationBackendErrorsAndStreamingArePreserved()
    {
        await using var host = await ProxyHost.StartAsync();
        var catalog = await host.Client.GetFromJsonAsync<JsonElement>("/v1/models");
        Assert.Equal("public", catalog.GetProperty("data")[0].GetProperty("id").GetString());
        using var unknown = await host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "missing" });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var malformed = await host.Client.PostAsJsonAsync("/v1/chat/completions", new { messages = new object[0] });
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        using var error = await host.Client.PostAsJsonAsync("/v1/error", new { model = "public" });
        Assert.Equal((HttpStatusCode)418, error.StatusCode);
        Assert.Equal("backend-error", await error.Content.ReadAsStringAsync());
        using var stream = await host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "public", stream = true });
        Assert.Equal("text/event-stream", stream.Content.Headers.ContentType!.MediaType);
        Assert.Equal("data: first\n\ndata: [DONE]\n\n", await stream.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WakeWaitPreservesSelectedSnapshotAuthenticationModelAndStreaming()
    {
        var operations = new TargetWakeCoordinatorTests.Operations();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        await using var host = await ProxyHost.StartAsync(operations, clock);
        await EnableWake(host);
        var pending = host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "public" });
        await TargetWakeCoordinatorTests.Eventually(() => operations.Wakes == 1);
        Assert.False(pending.IsCompleted);
        await host.UpdateAsync(async db =>
        {
            var target = await db.Set<VirtualModelTarget>().SingleAsync();
            target.WakeOnRequest = false;
            var provider = await db.InferenceProviders.Include(x => x.Models).SingleAsync(x => x.Name == "A");
            provider.BearerToken = "new-token";
            provider.Models.Single(x => x.Id == host.ModelA).Name = "new-model";
        });
        operations.Ready = true;
        await Task.Delay(20);
        clock.Advance(TimeSpan.FromSeconds(2));
        using var response = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var original = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("small-a", original.GetProperty("model").GetString());
        Assert.Equal("Bearer token-a", original.GetProperty("authorization").GetString());
        Assert.Equal(1, operations.Wakes);
        using var stream = await host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "public", stream = true });
        Assert.Equal("data: first\n\ndata: [DONE]\n\n", await stream.Content.ReadAsStringAsync());
        using var next = await host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "public" });
        var result = await next.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("new-model", result.GetProperty("model").GetString());
        Assert.Equal("Bearer new-token", result.GetProperty("authorization").GetString());
    }

    [Fact]
    public async Task StartupDeadlineAndQueueSaturationReturn503WithRetryAfter()
    {
        var operations = new TargetWakeCoordinatorTests.Operations();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        await using var host = await ProxyHost.StartAsync(operations, clock);
        await EnableWake(host, deadline: 10, maxWaiting: 1);
        var pending = host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "public" });
        await TargetWakeCoordinatorTests.Eventually(() => operations.Wakes == 1);
        using var full = await host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "public" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, full.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(30), full.Headers.RetryAfter!.Delta);
        Assert.Contains("queue is full", await full.Content.ReadAsStringAsync());
        clock.Advance(TimeSpan.FromSeconds(11));
        using var expired = await pending.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, expired.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(30), expired.Headers.RetryAfter!.Delta);
        Assert.Contains("deadline", await expired.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WakeFailureReturnsSanitized503WithRetryAfter()
    {
        var operations = new TargetWakeCoordinatorTests.Operations { FailWake = true };
        await using var host = await ProxyHost.StartAsync(operations);
        await EnableWake(host);
        using var response = await host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "public" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(30), response.Headers.RetryAfter!.Delta);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("could not be woken", body);
        Assert.DoesNotContain("private error", body);
        using var again = await host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "public" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, again.StatusCode);
        Assert.Equal(1, operations.Wakes);
    }

    [Fact]
    public async Task OversizedBodiesAreRejectedBeforeForwarding()
    {
        await using var host = await ProxyHost.StartAsync();
        using var response = await host.Client.PostAsJsonAsync("/v1/chat/completions", new { model = "public", text = new string('x', 1024 * 1024) });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    private static Task EnableWake(ProxyHost host, int deadline = 180, int maxWaiting = 20) => host.UpdateAsync(async db =>
    {
        var vm = await db.VirtualModels.Include(x => x.Targets).SingleAsync();
        foreach (var target in vm.Targets.Where(t => t.ModelId != host.ModelA).ToList()) db.Remove(target);
        var selected = vm.Targets.Single(t => t.ModelId == host.ModelA);
        selected.WakeOnRequest = true;
        selected.WakeDeadlineSeconds = deadline;
        selected.MaxWaitingRequests = maxWaiting;
        var provider = await db.InferenceProviders.SingleAsync(x => x.Name == "A");
        provider.HealthCheckPath = "/health";
    });

    internal sealed class ProxyHost : IAsyncDisposable
    {
        private readonly TestDatabase _store;
        private readonly WebApplication _backend;
        private readonly WebApplication _proxy;
        public HttpClient Client { get; }
        public Guid ModelA { get; }
        public Guid MachineId { get; }
        public ProxyConfiguration Configuration => _proxy.Services.GetRequiredService<ProxyConfiguration>();
        public MachineActivityTracker Tracker => _proxy.Services.GetRequiredService<MachineActivityTracker>();
        // Test seam: the backend holds a "hold": true request until the test releases the gate.
        public TaskCompletionSource Gate { get; }
        private ProxyHost(TestDatabase store, WebApplication backend, WebApplication proxy, Guid modelA, Guid machineId, TaskCompletionSource gate)
        {
            _store = store; _backend = backend; _proxy = proxy; ModelA = modelA; MachineId = machineId; Gate = gate;
            Client = new HttpClient { BaseAddress = Address(proxy) };
        }
        private static WebApplicationBuilder Builder()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            return builder;
        }
        private static Uri Address(WebApplication app) => new(app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        public static async Task<ProxyHost> StartAsync(ITargetWakeOperations? operations = null, TimeProvider? clock = null)
        {
            var store = new TestDatabase();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var backend = Builder().Build();
            backend.MapPost("/v1/{**path}", async context =>
            {
                if (context.Request.Path == "/v1/error")
                {
                    context.Response.StatusCode = 418; await context.Response.WriteAsync("backend-error"); return;
                }
                var body = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body);
                if (body.TryGetProperty("hold", out var hold) && hold.GetBoolean())
                    await gate.Task;
                if (body.TryGetProperty("stream", out var stream) && stream.GetBoolean())
                {
                    context.Response.ContentType = "text/event-stream";
                    await context.Response.WriteAsync("data: first\n\n");
                    await context.Response.Body.FlushAsync();
                    await context.Response.WriteAsync("data: [DONE]\n\n"); return;
                }
                await context.Response.WriteAsJsonAsync(new
                {
                    model = body.GetProperty("model").GetString(),
                    authorization = context.Request.Headers.Authorization.FirstOrDefault()
                });
            });
            await backend.StartAsync();
            var machine = TestDatabase.Machine();
            var a = TestDatabase.Provider(machine, "A", "token-a");
            var b = TestDatabase.Provider(machine, "B", "token-b");
            var c = TestDatabase.Provider(machine, "C");
            var modelA = new Model { Name = "small-a" };
            a.Models.Add(modelA); a.Models.Add(new Model { Name = "small-b" });
            b.Models.Add(new Model { Name = "big" }); c.Models.Add(new Model { Name = "open" });
            foreach (var p in machine.Providers) p.Port = Address(backend).Port;
            await using (var db = store.Create())
            {
                db.Machines.Add(machine);
                db.VirtualModels.Add(new VirtualModel { Name = "public", Targets = machine.Providers.SelectMany(p => p.Models)
                    .Select(m => new VirtualModelTarget { Model = m }).ToList() });
                await db.SaveChangesAsync();
            }
            var builder = Builder();
            store.Register(builder.Services);
            builder.Services.AddSingleton<ProxyConfiguration>();
            builder.Services.AddSingleton<IProxyConfigProvider>(s => s.GetRequiredService<ProxyConfiguration>());
            builder.Services.AddReverseProxy().AddProviderAuthentication();
            builder.Services.AddSingleton(clock ?? TimeProvider.System);
            builder.Services.AddSingleton<MachineActivityTracker>();
            if (operations is not null)
            {
                builder.Services.AddSingleton(operations);
                builder.Services.AddSingleton<TargetWakeCoordinator>();
            }
            var proxy = builder.Build();
            await proxy.Services.GetRequiredService<ProxyConfiguration>().RefreshAsync();
            proxy.MapReverseProxy(p =>
            {
                p.UseMiddleware<ModelRoutingMiddleware>(); p.UseLoadBalancing(); p.UseMiddleware<BackendModelMiddleware>();
            });
            await proxy.StartAsync();
            return new ProxyHost(store, backend, proxy, modelA.Id, machine.Id, gate);
        }
        public async Task UpdateAsync(Func<WolaiDbContext, Task> update, bool includeModels = false)
        {
            await using var db = _store.Create();
            if (includeModels) await db.Models.LoadAsync();
            await update(db); await db.SaveChangesAsync(); await Configuration.RefreshAsync();
            // YARP consumes changes asynchronously. Wait for its current model to catch up.
            var lookup = _proxy.Services.GetRequiredService<Yarp.ReverseProxy.IProxyStateLookup>();
            var expected = Configuration.GetConfig().Clusters.Single(c => c.Metadata is not null);
            for (var i = 0; i < 200; i++)
            {
                if (lookup.TryGetCluster(expected.ClusterId, out var state) && ReferenceEquals(state.Model.Config, expected)) return;
                await Task.Delay(10);
            }
            throw new TimeoutException("YARP configuration did not refresh.");
        }
        public async ValueTask DisposeAsync()
        {
            Client.Dispose(); await _proxy.DisposeAsync(); await _backend.DisposeAsync(); await _store.DisposeAsync();
        }
    }
}
