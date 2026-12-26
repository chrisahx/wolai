using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolai.Web.Authentication;
using Wolai.Web.Components;
using Wolai.Web.Data.Models;
using Wolai.Web.Services;

namespace Wolai.Web.Tests;

/// <summary>
/// T002-TC08..TC10 (+ added TC15) (AC5/AC6): the agent channel over real Kestrel — the pairing
/// exchange, JSON 401 without cookie-redirect corruption, and the bearer-guarded route contract.
/// <see cref="AgentHost"/> mirrors the Program.cs pipeline, including the status-code-page
/// exclusion for /agents, so a 401 re-executed to /not-found (which would come back as a
/// cookie-login redirect) would fail these cases.
/// </summary>
public sealed class AgentAuthenticationTests
{
    /// <summary>T002-TC08 (AC5): POST /agents/pair with a valid token returns 200 JSON containing
    /// the agent id and the issued agent token; the token is stored and the pairing token consumed.</summary>
    [Fact]
    public async Task PairEndpointExchangesValidTokenForAgentTokenJson()
    {
        await using var host = await AgentHost.StartAsync();
        var machine = await host.SeedMachineAsync();
        var pairingToken = await host.GeneratePairingTokenAsync(machine.Id);

        using var response = await host.Client.PostAsJsonAsync("/agents/pair", new { pairingToken });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.TryGetProperty("agentId", out var agentId), "the pair response must contain agentId");
        Assert.True(body.TryGetProperty("agentToken", out var agentToken), "the pair response must contain agentToken");
        Assert.Equal(machine.Id.ToString(), agentId.GetString());
        Assert.False(string.IsNullOrWhiteSpace(agentToken.GetString()));

        // The issued token round-trips through the encrypted column and the pairing token is consumed.
        await using var db = host.Store.Create();
        var saved = await db.Machines.AsNoTracking().SingleAsync(x => x.Id == machine.Id);
        Assert.Equal(agentToken.GetString(), saved.AgentToken);
        Assert.Null(saved.AgentPairingToken);
    }

    /// <summary>T002-TC09 (AC5): POST /agents/pair with an invalid body fails with a JSON 401 —
    /// no Location header, no HTML login page.</summary>
    [Fact]
    public async Task PairEndpointRejectsInvalidTokensWithJsonUnauthorized()
    {
        await using var host = await AgentHost.StartAsync();
        await host.SeedMachineAsync();

        using var unknown = await host.Client.PostAsJsonAsync("/agents/pair", new { pairingToken = "not-a-pairing-token" });
        await AssertUnauthorizedJsonAsync(unknown);

        using var malformed = await host.Client.PostAsync("/agents/pair",
            new StringContent("not json at all", Encoding.UTF8, "application/json"));
        await AssertUnauthorizedJsonAsync(malformed);

        using var missing = await host.Client.PostAsJsonAsync("/agents/pair", new { });
        await AssertUnauthorizedJsonAsync(missing);
    }

    /// <summary>T002-TC10 (AC5): a protected /agents route without an Authorization header fails
    /// with a JSON 401 and never a redirect to /login.</summary>
    [Fact]
    public async Task ProtectedAgentRouteRejectsAnonymousRequestsWithoutLoginRedirect()
    {
        await using var host = await AgentHost.StartAsync();
        var machine = await host.SeedMachineAsync();

        using var anonymous = await host.Client.GetAsync($"/agents/{machine.Id}/commands");
        await AssertUnauthorizedJsonAsync(anonymous);
        Assert.NotEqual(HttpStatusCode.Redirect, anonymous.StatusCode);

        using var bogus = new HttpRequestMessage(HttpMethod.Get, $"/agents/{machine.Id}/commands");
        bogus.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-the-token");
        using var bogusResponse = await host.Client.SendAsync(bogus);
        await AssertUnauthorizedJsonAsync(bogusResponse);

        using var wrongScheme = new HttpRequestMessage(HttpMethod.Get, $"/agents/{machine.Id}/commands");
        wrongScheme.Headers.Authorization = new AuthenticationHeaderValue("Basic", "dXNlcjpwYXNz");
        using var wrongSchemeResponse = await host.Client.SendAsync(wrongScheme);
        await AssertUnauthorizedJsonAsync(wrongSchemeResponse);
    }

    /// <summary>T002-TC15 (added, AC5): a request with the machine's valid bearer token reaches
    /// the guarded route and the middleware exposes the validated agent id for the endpoint. The
    /// route is the real T003 commands endpoint, which answers with the contract's command array;
    /// reaching it at all proves the middleware authenticated and propagated the agent id the
    /// endpoint requires.</summary>
    [Fact]
    public async Task ProtectedAgentRouteAcceptsValidBearerToken()
    {
        await using var host = await AgentHost.StartAsync();
        var machine = await host.SeedMachineAsync();
        var pairingToken = await host.GeneratePairingTokenAsync(machine.Id);
        using var pair = await host.Client.PostAsJsonAsync("/agents/pair", new { pairingToken });
        Assert.Equal(HttpStatusCode.OK, pair.StatusCode);
        var agentToken = (await pair.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("agentToken").GetString();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/agents/{machine.Id}/commands");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", agentToken);
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Array, body.ValueKind);
    }

    private static async Task AssertUnauthorizedJsonAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        // Never a cookie-login redirect.
        Assert.Null(response.Headers.Location);
        Assert.StartsWith("application/json", response.Content.Headers.ContentType?.ToString());
        var body = await response.Content.ReadAsStringAsync();
        // Never an HTML login page.
        Assert.DoesNotContain("<html", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("error", body);
    }

    /// <summary>
    /// Composes the agent-channel wiring over the test database, mirroring the Wolai.Web
    /// pipeline that Program.cs uses — including the status-code-page exclusion for /agents —
    /// so the JSON-401 contract is guarded end to end. Exposes the store for seeding.
    /// </summary>
    internal sealed class AgentHost : IAsyncDisposable
    {
        private readonly TestDatabase _store;
        private readonly WebApplication _app;

        public HttpClient Client { get; }

        /// <summary>The shared test database; seeding through it is visible to the app.</summary>
        public TestDatabase Store => _store;

        private AgentHost(TestDatabase store, WebApplication app)
        {
            _store = store;
            _app = app;
            Client = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses.Single())
            };
        }

        public static async Task<AgentHost> StartAsync()
        {
            var store = new TestDatabase();
            try
            {
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    EnvironmentName = Environments.Production,
                });
                builder.Logging.ClearProviders();
                builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Auth:Password"] = "configured-secret-1",
                });

                store.Register(builder.Services);
                builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection("Agent"));
                builder.Services.AddScoped<MachineAgentTokenService>();
                builder.Services.AddSingleton(TimeProvider.System);
                builder.Services.AddScoped<MachineAgentCommandService>();
                builder.Services.AddDashboardAuthentication(builder.Configuration);
                builder.Services.AddRazorComponents().AddInteractiveServerComponents();

                var app = builder.Build();
                // Mirror the Program.cs status-code-page exclusion for /agents: were agent JSON
                // 401s re-executed to /not-found they would return cookie-login redirects.
                app.UseWhen(context => !context.Request.Path.StartsWithSegments("/v1")
                     && !context.Request.Path.StartsWithSegments("/agents"), branch =>
                {
                    branch.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
                });
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseAntiforgery();
                app.UseMiddleware<AgentAuthenticationMiddleware>();
                app.MapDashboardAuthEndpoints();
                app.MapAgentPairEndpoint();
                // The real T003 command-channel routes, behind the same bearer-guarded middleware.
                app.MapAgentCommandEndpoints();
                app.MapStaticAssets("Wolai.Web.staticwebassets.endpoints.json");
                app.MapRazorComponents<App>().AddInteractiveServerRenderMode().RequireAuthorization();
                await app.StartAsync();
                return new AgentHost(store, app);
            }
            catch
            {
                await store.DisposeAsync();
                throw;
            }
        }

        public async Task<Machine> SeedMachineAsync()
        {
            await using var db = _store.Create();
            var machine = TestDatabase.Machine();
            db.Machines.Add(machine);
            await db.SaveChangesAsync();
            return machine;
        }

        public async Task<string> GeneratePairingTokenAsync(Guid machineId)
        {
            await using var db = _store.Create();
            var service = new MachineAgentTokenService(db, Options.Create(new AgentOptions()), TimeProvider.System);
            return await service.GeneratePairingTokenAsync(machineId);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
            await _store.DisposeAsync();
        }
    }
}