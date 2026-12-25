using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolai.Web.Authentication;
using Wolai.Web.Components;
using Wolai.Web.Data.Models;
using Wolai.Web.Proxy;

namespace Wolai.Web.Tests;

/// <summary>
/// T003 admin page contracts (dark-ui-theme): the Machines, Proxy, Error and NotFound pages
/// render their preserved content under the dark theme, their logic lives in code-behind
/// partials (DEC-001) and their scoped CSS is token-only (DEC-002). Cases reuse the
/// authenticated static-SSR pattern of <see cref="DashboardAuthTests"/> via
/// <see cref="AdminPagesHost"/>, which additionally exposes the test database so cases can
/// seed machines and virtual models (AuthHost keeps its store private and is owned elsewhere).
/// Edit-form interaction flows run through unchanged logic moved verbatim; static SSR
/// renders the list/empty branches (disclosed in the task spec, DEC-007).
/// </summary>
public sealed class AdminPagesThemeTests
{
    /// <summary>Hex color literals such as #fff / #1e2733, not #identifier selectors like #blazor-error-ui.</summary>
    private static readonly Regex HexColor = new(@"#[0-9a-fA-F]{3,8}(?![0-9a-fA-F-])");

    /// <summary>Litigation-hardened literal detection (T001 review suggestion): rgb/rgba/hsl functions
    /// and bare CSS named colors. Word boundaries keep property names like "background" out.</summary>
    private static readonly Regex ColorFunction = new(@"rgba?\(|hsla?\(", RegexOptions.IgnoreCase);

    private static readonly Regex NamedColor = new(
        @"\b(?:white|black|red|green|blue|gray|grey|silver|maroon|olive|orange|yellow|lime|aqua|teal|navy|fuchsia|purple)\b",
        RegexOptions.IgnoreCase);

    /// <summary>T003-TC01 (AC1): authenticated empty /machines keeps the list/empty-state structure:
    /// heading, "Add machine" affordance, and no machine sections.</summary>
    [Fact]
    public async Task MachinesPageRendersEmptyStateWithAddAffordance()
    {
        await using var host = await AdminPagesHost.StartAsync();
        var html = await host.GetAuthenticatedHtmlAsync("/machines");
        Assert.Matches(new Regex("<h1[^>]*>\\s*Machines\\s*</h1>"), html);
        Assert.Matches(new Regex("<button[^>]*>\\s*Add machine\\s*</button>"), html);
        // The provider/health-check headings only render inside machine sections or the edit
        // form; their absence proves the empty branch rendered without machine sections.
        Assert.DoesNotContain("Inference providers", html);
    }

    /// <summary>T003-TC02 (AC1): a seeded machine renders name, IP · MAC, the provider heading with
    /// scheme/port, the "token configured" indicator, the model list item and the health-check
    /// entry — and never the stored bearer token.</summary>
    [Fact]
    public async Task MachinesPageRendersSeededMachineWithProviderAndHealthCheck()
    {
        await using var host = await AdminPagesHost.StartAsync();
        var (machine, provider, model) = await SeedMachineAsync(host, token: "seed-secret-token");
        var html = await host.GetAuthenticatedHtmlAsync("/machines");
        Assert.Contains(machine.Name, html);
        Assert.Contains(machine.IpAddress, html);
        Assert.Contains(machine.MacAddress, html);
        Assert.Contains("·", html);
        // Provider heading carries name, type, scheme and port; token state is surfaced.
        Assert.Contains(provider.Name, html);
        Assert.Contains("http", html);
        Assert.Contains("port 8080", html);
        Assert.Contains("token configured", html);
        Assert.Contains(model.Name, html);
        Assert.Contains("Machine health checks", html);
        Assert.Contains("ping-check", html);
        // Load projection contract: stored tokens never enter page state.
        Assert.DoesNotContain("seed-secret-token", html);
    }

    /// <summary>T003-TC03 (AC1): empty /proxy keeps the intro (/v1 in a code element, Machines
    /// link), the "Add virtual model" affordance and the no-virtual-model notice.</summary>
    [Fact]
    public async Task ProxyPageRendersIntroAndEmptyNotice()
    {
        await using var host = await AdminPagesHost.StartAsync();
        var html = await host.GetAuthenticatedHtmlAsync("/proxy");
        Assert.Matches(new Regex("<h1[^>]*>\\s*Proxy\\s*</h1>"), html);
        Assert.Matches(new Regex("<code[^>]*>\\s*/v1\\s*</code>"), html);
        Assert.Contains("href=\"/machines\"", html);
        Assert.Matches(new Regex("<button[^>]*>\\s*Add virtual model\\s*</button>"), html);
        Assert.Contains("No virtual models configured", html);
    }

    /// <summary>T003-TC04 (AC1): a seeded virtual model renders its name, the target chain
    /// (machine → provider → model with scheme/port) and the Edit/Delete buttons.</summary>
    [Fact]
    public async Task ProxyPageRendersSeededVirtualModelWithTargetChain()
    {
        await using var host = await AdminPagesHost.StartAsync();
        var (machine, provider, model) = await SeedMachineAsync(host);
        await SeedVirtualModelAsync(host, "local-llama", model);
        var html = await host.GetAuthenticatedHtmlAsync("/proxy");
        Assert.Contains("local-llama", html);
        // Target chain: machine → provider → model (scheme, port).
        Assert.Contains(machine.Name, html);
        Assert.Contains(provider.Name, html);
        Assert.Contains(model.Name, html);
        Assert.Contains("→", html);
        Assert.Contains("port 8080", html);
        Assert.Matches(new Regex("<button[^>]*>\\s*Edit\\s*</button>"), html);
        Assert.Matches(new Regex("<button[^>]*>\\s*Delete\\s*</button>"), html);
    }

    /// <summary>T003-TC05 (AC2): /Error renders the error heading; when a Request ID is
    /// available it renders inside a code element (Activity.Current or HttpContext trace id).</summary>
    [Fact]
    public async Task ErrorPageRendersHeadingAndRequestIdInCodeElementWhenAvailable()
    {
        await using var host = await AdminPagesHost.StartAsync();
        var html = await host.GetAuthenticatedHtmlAsync("/Error");
        Assert.Matches(new Regex("<h1[^>]*>\\s*Error"), html);
        Assert.Contains("An error occurred while processing your request.", html);
        if (html.Contains("Request ID:", StringComparison.Ordinal))
            Assert.Matches(new Regex("Request ID:\\s*</?strong>?\\s*<code[^>]*>\\s*\\S+\\s*</code>"), html);
    }

    /// <summary>T003-TC06 (AC2): /not-found renders the Not Found content within the
    /// MainLayout shell (navigation present).</summary>
    [Fact]
    public async Task NotFoundPageRendersUnderMainLayout()
    {
        await using var host = await AdminPagesHost.StartAsync();
        var html = await host.GetAuthenticatedHtmlAsync("/not-found");
        Assert.Contains("Not Found", html);
        Assert.Contains("the content you are looking for does not exist", html);
        Assert.Contains("aria-label=\"Main navigation\"", html);
    }

    /// <summary>T003-TC07 (AC3/AC4, file-based): no @code remains in the four pages; the logic
    /// lives in Wolai.Web.Components.Pages code-behind partials; page scoped CSS carries no
    /// literal colors (hex, rgb/rgba/hsl functions or named colors — DEC-002 token-only rule).</summary>
    [Fact]
    public void PageFilesKeepMarkupLogicAndScopedCssContract()
    {
        var pagesDir = Path.Combine(ThemeFoundationTests.WebProjectRoot(), "Components", "Pages");
        string[] pages = ["Machines.razor", "Proxy.razor", "Error.razor", "NotFound.razor"];
        foreach (var page in pages)
        {
            var razor = File.ReadAllText(Path.Combine(pagesDir, page));
            Assert.DoesNotContain("@code", razor);
            Assert.DoesNotMatch(HexColor, razor);
        }

        foreach (var (codeBehind, className) in new[]
                 {
                     ("Machines.razor.cs", "Machines"),
                     ("Proxy.razor.cs", "Proxy"),
                     ("Error.razor.cs", "Error"),
                 })
        {
            var path = Path.Combine(pagesDir, codeBehind);
            Assert.True(File.Exists(path), codeBehind + " must exist (DEC-001 code-behind separation).");
            var source = File.ReadAllText(path);
            Assert.Contains("namespace Wolai.Web.Components.Pages", source);
            Assert.Contains("partial class " + className, source);
        }

        var scoped = new[] { "Machines", "Proxy", "Error", "NotFound" }
            .Select(page => Path.Combine(pagesDir, page + ".razor.css"))
            .Where(File.Exists);
        foreach (var file in scoped)
        {
            var css = File.ReadAllText(file);
            Assert.DoesNotMatch(HexColor, css);
            Assert.DoesNotMatch(ColorFunction, css);
            Assert.DoesNotMatch(NamedColor, css);
        }
    }

    /// <summary>T003-TC09 (added, AC1/AC2 restyle contract): the restyled pages consume the
    /// dark-theme base classes (page-header on list/error pages, .btn buttons) and the Error
    /// page drops its legacy Bootstrap text-danger classes.</summary>
    [Fact]
    public async Task PagesRenderDarkThemeBaseClassesAndDropLegacyOnes()
    {
        await using var host = await AdminPagesHost.StartAsync();
        var machines = await host.GetAuthenticatedHtmlAsync("/machines");
        Assert.Contains("class=\"page-header\"", machines);
        Assert.Matches(new Regex("<button[^>]*class=\"[^\"]*\\bbtn\\b[^\"]*\"[^>]*>\\s*Add machine\\s*</button>"), machines);

        var proxy = await host.GetAuthenticatedHtmlAsync("/proxy");
        Assert.Contains("class=\"page-header\"", proxy);
        Assert.Matches(new Regex("<button[^>]*class=\"[^\"]*\\bbtn\\b[^\"]*\"[^>]*>\\s*Add virtual model\\s*</button>"), proxy);

        var error = await host.GetAuthenticatedHtmlAsync("/Error");
        Assert.DoesNotContain("text-danger", error);
    }

    /// <summary>Seed one machine with a bearer provider, one model and one ping health check.</summary>
    internal static async Task<(Machine Machine, InferenceProvider Provider, Model Model)> SeedMachineAsync(
        AdminPagesHost host, string? token = null)
    {
        await using var db = host.Store.Create();
        var machine = TestDatabase.Machine();
        var provider = TestDatabase.Provider(machine, "llama.cpp", token: token);
        provider.Scheme = "http";
        provider.Port = 8080;
        var model = new Model { Name = "llama-3" };
        provider.Models.Add(model);
        machine.HealthChecks.Add(new HealthCheck { Name = "ping-check", Type = HealthCheckType.Ping, Target = "127.0.0.1" });
        db.Machines.Add(machine);
        await db.SaveChangesAsync();
        return (machine, provider, model);
    }

    /// <summary>Seed a virtual model targeting the given backend model.</summary>
    internal static async Task SeedVirtualModelAsync(AdminPagesHost host, string name, Model target)
    {
        await using var db = host.Store.Create();
        var virtualModel = new VirtualModel { Name = name };
        virtualModel.Targets.Add(new VirtualModelTarget { ModelId = target.Id });
        db.VirtualModels.Add(virtualModel);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Authenticated static-SSR host for page rendering, mirroring the Wolai.Web pipeline
    /// wiring that <see cref="DashboardAuthTests.AuthHost"/> uses, minus the reverse-proxy
    /// and health endpoints the pages do not touch. Exposes the <see cref="TestDatabase"/>
    /// so cases can seed data through the same in-memory store the app reads.
    /// </summary>
    internal sealed class AdminPagesHost : IAsyncDisposable
    {
        private readonly TestDatabase _store;
        private readonly WebApplication _app;

        public HttpClient Client { get; }

        /// <summary>The shared test database; seeding through it is visible to the app.</summary>
        public TestDatabase Store => _store;

        private AdminPagesHost(TestDatabase store, WebApplication app)
        {
            _store = store;
            _app = app;
            Client = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                    .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.Single())
            };
        }

        public static async Task<AdminPagesHost> StartAsync(bool development = false)
        {
            var store = new TestDatabase();
            try
            {
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    EnvironmentName = development ? Microsoft.Extensions.Hosting.Environments.Development
                        : Microsoft.Extensions.Hosting.Environments.Production,
                    // Serve the real wwwroot so @Assets static asset links resolve.
                    ContentRootPath = ThemeFoundationTests.WebProjectRoot(),
                });
                builder.Logging.ClearProviders();
                builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
                builder.Configuration.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["Auth:Password"] = "configured-secret-1" });

                store.Register(builder.Services);
                builder.Services.AddSingleton<ProxyConfiguration>();
                builder.Services.AddDashboardAuthentication(builder.Configuration);
                builder.Services.AddRazorComponents().AddInteractiveServerComponents();

                var app = builder.Build();
                await app.Services.GetRequiredService<ProxyConfiguration>().RefreshAsync();
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseAntiforgery();
                app.MapDashboardAuthEndpoints();
                app.MapStaticAssets("Wolai.Web.staticwebassets.endpoints.json");
                app.MapRazorComponents<App>().AddInteractiveServerRenderMode().RequireAuthorization();
                await app.StartAsync();
                return new AdminPagesHost(store, app);
            }
            catch
            {
                await store.DisposeAsync();
                throw;
            }
        }

        /// <summary>Log in as the seeded admin and GET <paramref name="path"/> with the session
        /// cookie, returning the authenticated HTML (asserts 200).</summary>
        public async Task<string> GetAuthenticatedHtmlAsync(string path)
        {
            using var loginForm = await Client.GetAsync("/login");
            Assert.Equal(HttpStatusCode.OK, loginForm.StatusCode);
            var formBody = await loginForm.Content.ReadAsStringAsync();
            var token = Regex.Match(formBody, "__RequestVerificationToken\"\\s+value=\"([^\"]+)\"").Groups[1].Value;
            Assert.NotEmpty(token);
            var antiforgeryCookie = loginForm.Headers.TryGetValues("Set-Cookie", out var setCookies)
                ? setCookies.Select(v => v.Split(';')[0])
                    .FirstOrDefault(v => !v.StartsWith(".Wolai.Auth", StringComparison.Ordinal))
                : null;
            Assert.NotNull(antiforgeryCookie);

            using var loginRequest = new HttpRequestMessage(HttpMethod.Post, "/account/login")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["username"] = "admin",
                    ["password"] = "configured-secret-1",
                    ["__RequestVerificationToken"] = token,
                })
            };
            loginRequest.Headers.Add("Cookie", antiforgeryCookie);
            using var login = await Client.SendAsync(loginRequest);
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            var authCookie = login.Headers.TryGetValues("Set-Cookie", out var loginCookies)
                ? loginCookies.FirstOrDefault(v => v.StartsWith(".Wolai.Auth=", StringComparison.Ordinal))
                : null;
            Assert.NotNull(authCookie);

            using var pageRequest = new HttpRequestMessage(HttpMethod.Get, path);
            pageRequest.Headers.Add("Cookie", authCookie.Split(';')[0]);
            using var page = await Client.SendAsync(pageRequest);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            return await page.Content.ReadAsStringAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
            await _store.DisposeAsync();
        }
    }
}
