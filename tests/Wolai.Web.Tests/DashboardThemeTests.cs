using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolai.Web.Authentication;
using Wolai.Web.Components;
using Wolai.Web.Data.Models;
using Wolai.Web.Proxy;
using Wolai.Web.Services;
using Yarp.ReverseProxy.Configuration;

namespace Wolai.Web.Tests;

/// <summary>
/// T002 dashboard + credentials dark-theme contracts (dark-ui-theme). Reuses the authenticated
/// harness pattern from <see cref="DashboardAuthTests"/>: the pages render through the real
/// pipeline (static SSR) over a seeded test database. ThemeHost mirrors AuthHost but also
/// exposes its <see cref="TestDatabase"/> and service provider so tests can seed rows and
/// shared services (TC02/TC04).
/// </summary>
public sealed class DashboardThemeTests
{
    /// <summary>Hex color literals such as #fff / #b32121, not #identifier selectors (same rule as T001-TC06).</summary>
    private static readonly Regex HexColor = new(@"#[0-9a-fA-F]{3,8}(?![0-9a-fA-F-])");

    /// <summary>rgb()/rgba()/hsl()/hsla() color functions — also forbidden outside theme.css (DEC-002).</summary>
    private static readonly Regex ColorFunction = new(@"\brgba?\(|\bhsla?\(", RegexOptions.IgnoreCase);

    /// <summary>Common CSS named colors; transparent/currentcolor are not literals and are excluded.</summary>
    private static readonly Regex NamedColor = new(
        @"\b(red|green|blue|white|black|gray|grey|silver|maroon|olive|orange|teal|aqua|navy|purple|fuchsia|lime|yellow|pink|brown|cyan|magenta|gold|indigo|violet|coral|salmon|khaki|beige|ivory|tan|turquoise|orchid|plum|peru|sienna|crimson)\b",
        RegexOptions.IgnoreCase);

    /// <summary>Authenticated static-SSR host mirroring DashboardAuthTests.AuthHost, with seeding access.</summary>
    internal sealed class ThemeHost : IAsyncDisposable
    {
        public const string Password = "configured-secret-1";
        public const string AuthCookieName = DashboardAuthTests.AuthHost.AuthCookieName;

        private readonly TestDatabase _store;
        private readonly WebApplication _app;
        private string? _authCookie;

        private ThemeHost(TestDatabase store, WebApplication app)
        {
            _store = store;
            _app = app;
            Client = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses.Single())
            };
        }

        public HttpClient Client { get; }
        public TestDatabase Store => _store;
        public IServiceProvider Services => _app.Services;

        public static async Task<ThemeHost> StartAsync(string? contentRoot = null)
        {
            var store = new TestDatabase();
            try
            {
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    EnvironmentName = Environments.Production,
                    ContentRootPath = contentRoot,
                });
                builder.Logging.ClearProviders();
                builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Auth:Password"] = Password,
                });

                store.Register(builder.Services);
                builder.Services.AddSingleton<ProxyConfiguration>();
                builder.Services.AddSingleton<IProxyConfigProvider>(s => s.GetRequiredService<ProxyConfiguration>());
                builder.Services.AddReverseProxy().AddProviderAuthentication();
                builder.Services.AddDashboardAuthentication(builder.Configuration);
                builder.Services.Configure<ForwardedHeadersOptions>(options =>
                {
                    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                    options.KnownProxies.Add(System.Net.IPAddress.Loopback);
                    options.KnownProxies.Add(System.Net.IPAddress.IPv6Loopback);
                });
                builder.Services.AddHealthChecks().AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);
                builder.Services.Configure<UnifiOptions>(options => options.Site = "default");
                builder.Services.AddScoped<MachineWakeService>();
                // Home injects MachinePowerService (T004); mirror the Program.cs registration chain.
                builder.Services.AddScoped<MachineAgentTokenService>();
                builder.Services.AddScoped<MachineAgentCommandService>();
                builder.Services.AddScoped<MachinePowerService>();
                builder.Services.AddSingleton<MachineActivityTracker>();
                builder.Services.AddSingleton<MachineHealthState>();
                builder.Services.Configure<MachineHealthOptions>(options => options.IntervalSeconds = 10);
                builder.Services.AddSingleton(TimeProvider.System);
                builder.Services.AddRazorComponents().AddInteractiveServerComponents();

                var app = builder.Build();
                await app.Services.GetRequiredService<ProxyConfiguration>().RefreshAsync();
                app.UseForwardedHeaders();
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseAntiforgery();
                app.MapDashboardAuthEndpoints();
                app.MapReverseProxy(p =>
                {
                    p.UseMiddleware<ModelRoutingMiddleware>();
                    p.UseLoadBalancing();
                    p.UseMiddleware<BackendModelMiddleware>();
                });
                app.MapDefaultEndpoints();
                app.MapStaticAssets("Wolai.Web.staticwebassets.endpoints.json");
                app.MapRazorComponents<App>().AddInteractiveServerRenderMode().RequireAuthorization();
                await app.StartAsync();
                return new ThemeHost(store, app);
            }
            catch
            {
                await store.DisposeAsync();
                throw;
            }
        }

        public static string CookiePair(string setCookieHeader) => setCookieHeader.Split(';')[0];

        /// <summary>Sign in as the seeded admin once and reuse the session cookie.</summary>
        private async Task EnsureSignedInAsync()
        {
            if (_authCookie is not null) return;
            using var loginPage = await Client.GetAsync("/login");
            Assert.Equal(HttpStatusCode.OK, loginPage.StatusCode);
            var body = await loginPage.Content.ReadAsStringAsync();
            var token = Regex.Match(body, "__RequestVerificationToken\"\\s+value=\"([^\"]+)\"").Groups[1].Value;
            Assert.NotEmpty(token);
            var antiforgeryCookie = loginPage.Headers.TryGetValues("Set-Cookie", out var setCookies)
                ? setCookies.Select(v => v.Split(';')[0])
                    .FirstOrDefault(v => !v.StartsWith(AuthCookieName + "=", StringComparison.Ordinal))
                : null;
            Assert.NotNull(antiforgeryCookie);

            using var loginRequest = new HttpRequestMessage(HttpMethod.Post, "/account/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["username"] = "admin",
                    ["password"] = Password,
                    ["__RequestVerificationToken"] = token,
                })
            };
            loginRequest.Headers.Add("Cookie", antiforgeryCookie);
            using var login = await Client.SendAsync(loginRequest);
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            var authCookie = login.Headers.TryGetValues("Set-Cookie", out var loginCookies)
                ? loginCookies.FirstOrDefault(v => v.StartsWith(AuthCookieName + "=", StringComparison.Ordinal))
                : null;
            Assert.NotNull(authCookie);
            _authCookie = CookiePair(authCookie!);
        }

        /// <summary>Authenticated GET; the caller disposes the response.</summary>
        public async Task<HttpResponseMessage> GetAuthenticatedAsync(string path)
        {
            await EnsureSignedInAsync();
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("Cookie", _authCookie);
            return await Client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
            await _store.DisposeAsync();
        }
    }

    /// <summary>Renders the first &lt;input&gt; tag carrying the given id, so attribute-order
    /// differences in the rendered markup cannot break the DEC-005 attribute assertions.</summary>
    private static string InputTagById(string html, string id) =>
        Regex.Matches(html, "<input\\b[^>]*>").Cast<Match>()
            .Single(match => match.Value.Contains("id=\"" + id + "\"", StringComparison.Ordinal)).Value;

    /// <summary>Finds the submit button whose rendered label matches exactly. The nav shell also
    /// renders a submit button (Sign out), so the label disambiguates the form's own button.</summary>
    private static Match SubmitButtonWithLabel(string html, string label) =>
        Regex.Matches(html, "<button\\b[^>]*>(.*?)</button>", RegexOptions.Singleline).Cast<Match>()
            .Single(match => match.Value.Contains("type=\"submit\"", StringComparison.Ordinal)
                && match.Groups[1].Value.Trim() == label);

    /// <summary>
    /// T002-TC01 (AC1): authenticated GET / on a fresh database returns 200 with the dashboard
    /// structure preserved — the h1 heading (FocusOnNavigate Selector="h1" contract) and the
    /// configuration links — rendered with theme/base class hooks. A fresh TestDatabase never
    /// reaches MachineHealthWorker, and the page only receives snapshots through the interactive
    /// subscription, so the deterministic static-SSR branch is the loading state; the content-level
    /// empty-state links belong to the post-subscription branch (see TC02's limitation note). The
    /// /credentials and /machines links are present via the navigation shell.
    /// </summary>
    [Fact]
    public async Task DashboardEmptyStateRendersWithThemeClasses()
    {
        await using var host = await ThemeHost.StartAsync();
        using var response = await host.GetAuthenticatedAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Matches(new Regex("<h1[^>]*>\\s*Machines\\s*</h1>"), html);
        Assert.Contains("Loading machines", html);
        // Configuration links per the current empty-state logic (navigation shell under static SSR).
        Assert.Contains("href=\"/credentials\"", html);
        Assert.Contains("href=\"/machines\"", html);
        // Theme/base class hooks (DEC-002/AC1): the shell's .page plus the restyled page header
        // and status message consume the base stylesheet classes.
        Assert.Matches(new Regex("<main[^>]*\\bpage\\b"), html);
        Assert.Contains("page-header", html);
        Assert.Contains("status-message", html);
    }

    /// <summary>
    /// T002-TC02 (AC1): seeded machine with one healthy + one unknown health result through the
    /// same service the page subscribes to (MachineHealthState), then GET /.
    ///
    /// LIMITATION (spec-sanctioned fallback — "if injection is impractical, cover the no-data
    /// branch and record the limitation"): injection is impractical under static SSR. The page
    /// takes snapshots exclusively through the OnAfterRenderAsync subscription, which static
    /// rendering never invokes (verified empirically: with a reconciled machine + results, GET /
    /// still renders the no-data branch; the repository has no circuit-level test harness and
    /// adding one would need new packages — DEC-007). This case therefore pins the deterministic
    /// observable outcome: the dashboard still renders 200 + structure with seeded state present,
    /// and the seeded snapshot cannot leak into the prerendered HTML. The machine-branch markup
    /// contracts (health-dot classes, role="status" items, wake button) are preserved verbatim in
    /// Home.razor and protected by TC05 plus the verbatim-move review.
    /// </summary>
    [Fact]
    public async Task SeededHealthStateKeepsRenderingTheDashboardNoDataBranch()
    {
        await using var host = await ThemeHost.StartAsync();
        var health = host.Services.GetRequiredService<MachineHealthState>();
        var healthy = new MachineHealthCheck(Guid.NewGuid(), "api", HealthCheckType.Http, "http://10.0.0.5:8080/health");
        var unknown = new MachineHealthCheck(Guid.NewGuid(), "ping", HealthCheckType.Ping, "127.0.0.1");
        var machine = new MachineHealthMachine(Guid.NewGuid(), "seeded-workstation", "lab box",
            "127.0.0.1", "00:11:22:33:44:55", [healthy, unknown]);
        health.Reconcile([machine], hasCredentials: true);
        health.SetResult(healthy, new MachineHealthResult(MachineHealthStatus.Healthy, DateTimeOffset.UtcNow));
        health.SetResult(unknown, new MachineHealthResult(MachineHealthStatus.Unknown, DateTimeOffset.UtcNow));

        using var response = await host.GetAuthenticatedAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Matches(new Regex("<h1[^>]*>\\s*Machines\\s*</h1>"), html);
        Assert.Contains("Loading machines", html);
        Assert.DoesNotContain("seeded-workstation", html);
    }

    /// <summary>
    /// T002-TC03 (AC2): authenticated GET /credentials renders the EditForm with every DEC-005
    /// field contract: the five field ids, the password input's type/autocomplete attributes and
    /// the submit button.
    /// </summary>
    [Fact]
    public async Task CredentialsFormRendersAllDec005FieldContracts()
    {
        await using var host = await ThemeHost.StartAsync();
        using var response = await host.GetAuthenticatedAsync("/credentials");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Contains("<form", html);
        foreach (var id in new[] { "credential-name", "credential-description", "gateway", "username", "password" })
            Assert.Contains("id=\"" + id + "\"", html);

        var password = InputTagById(html, "password");
        Assert.Contains("type=\"password\"", password);
        Assert.Contains("autocomplete=\"new-password\"", password);
        var username = InputTagById(html, "username");
        Assert.Contains("autocomplete=\"username\"", username);

        SubmitButtonWithLabel(html, "Save");
    }

    /// <summary>
    /// T002-TC04 (AC2): with an existing saved UnifiCredentials row, the load branch renders the
    /// "Leave blank to keep the saved password." hint and the saved secret never appears in the
    /// HTML (the load path deliberately never places it in the form).
    /// </summary>
    [Fact]
    public async Task CredentialsLoadBranchShowsKeepPasswordHintAndNeverRendersTheSecret()
    {
        await using var host = await ThemeHost.StartAsync();
        const string secret = "saved-secret-never-render";
        await using (var db = host.Store.Create())
        {
            db.UnifiCredentials.Add(new UnifiCredentials
            {
                Name = "unifi",
                Description = "site controller",
                Username = "unifi-admin",
                Gateway = "192.168.1.1",
                Password = secret,
            });
            await db.SaveChangesAsync();
        }

        using var response = await host.GetAuthenticatedAsync("/credentials");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Leave blank to keep the saved password.", html);
        Assert.DoesNotContain(secret, html);
        var password = InputTagById(html, "password");
        Assert.Contains("type=\"password\"", password);
    }

    /// <summary>
    /// T002-TC05 (AC3/AC4, file-based contract): no @code remains in either page component; the
    /// logic lives in .razor.cs partials in the component namespace (DEC-001); and the page
    /// scoped CSS carries no literal colors — hex, rgb()/hsl() functions or named colors
    /// (tokens-only rule, hardened beyond the hex-only check per the T001 review suggestion).
    /// </summary>
    [Fact]
    public void PageFilesKeepSeparationAndTokenOnlyCssContract()
    {
        var pages = Path.Combine(ThemeFoundationTests.WebProjectRoot(), "Components", "Pages");

        var home = File.ReadAllText(Path.Combine(pages, "Home.razor"));
        var credentials = File.ReadAllText(Path.Combine(pages, "Credentials.razor"));
        Assert.DoesNotContain("@code", home);
        Assert.DoesNotContain("@code", credentials);

        var homeCodeBehind = File.ReadAllText(Path.Combine(pages, "Home.razor.cs"));
        var credentialsCodeBehind = File.ReadAllText(Path.Combine(pages, "Credentials.razor.cs"));
        Assert.Contains("namespace Wolai.Web.Components.Pages;", homeCodeBehind);
        Assert.Contains("namespace Wolai.Web.Components.Pages;", credentialsCodeBehind);
        Assert.Contains("partial class Home", homeCodeBehind);
        Assert.Contains("partial class Credentials", credentialsCodeBehind);

        foreach (var cssFile in new[] { "Home.razor.css", "Credentials.razor.css" })
        {
            var scoped = File.ReadAllText(Path.Combine(pages, cssFile));
            Assert.DoesNotMatch(HexColor, scoped);
            Assert.DoesNotMatch(ColorFunction, scoped);
            Assert.DoesNotMatch(NamedColor, scoped);
        }
    }

    /// <summary>
    /// T002-TC07 (added in-scope case, AC2/AC4): the credentials page consumes the theme/base
    /// classes — page header, card form surface and a themed submit button — not just the raw
    /// DEC-005 markers pinned by TC03.
    /// </summary>
    [Fact]
    public async Task CredentialsPageRendersWithThemeBaseClasses()
    {
        await using var host = await ThemeHost.StartAsync();
        using var response = await host.GetAuthenticatedAsync("/credentials");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("page-header", html);
        Assert.Contains("class=\"card\"", html);
        Assert.Matches(new Regex("<button[^>]*\\bbtn\\b"), SubmitButtonWithLabel(html, "Save").Value);
    }
}