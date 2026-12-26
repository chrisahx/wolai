using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
using Wolai.Web.Proxy;
using Wolai.Web.Services;
using Yarp.ReverseProxy.Configuration;

namespace Wolai.Web.Tests;

public sealed partial class DashboardAuthTests
{
    [Fact]
    public async Task CorrectCredentialsSignInWithHardenedCookieAndRedirectHome()
    {
        await using var host = await AuthHost.StartAsync(password: "configured-secret-1");
        var (token, antiforgeryCookie) = await host.GetLoginFormAsync();
        using var login = await host.PostLoginAsync("admin", "configured-secret-1", token, antiforgeryCookie);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/", login.Headers.Location?.OriginalString);
        var cookie = host.RequireAuthCookie(login);
        // Compare attribute segments so the encrypted payload can never collide with an attribute name.
        var attributes = cookie.Split(';').Skip(1).Select(attribute => attribute.Trim()).ToList();
        Assert.Contains("httponly", attributes);
        Assert.Contains("samesite=lax", attributes);
        // SameAsRequest: the test host is plain HTTP, so the cookie must not be marked Secure.
        // A Secure cookie sent over HTTP is discarded by browsers, which would make sign-in
        // silently redirect back to the login page with no error.
        Assert.DoesNotContain("secure", attributes);
    }

    [Fact]
    public async Task LoginReturnUrlCannotRedirectOffSite()
    {
        await using var host = await AuthHost.StartAsync(password: "configured-secret-1");
        var (token, antiforgeryCookie) = await host.GetLoginFormAsync();
        using var offSite = await host.PostLoginAsync("admin", "configured-secret-1", token, antiforgeryCookie,
            returnUrl: "https://evil.example/");
        Assert.Equal(HttpStatusCode.Redirect, offSite.StatusCode);
        Assert.Equal("/", LocationTarget(offSite));
        using var protocolRelative = await host.PostLoginAsync("admin", "configured-secret-1", token, antiforgeryCookie,
            returnUrl: "//evil.example");
        Assert.Equal("/", LocationTarget(protocolRelative));
        using var backslash = await host.PostLoginAsync("admin", "configured-secret-1", token, antiforgeryCookie,
            returnUrl: "/\\evil.example");
        Assert.Equal("/", LocationTarget(backslash));
        // A local absolute path is still honored.
        using var local = await host.PostLoginAsync("admin", "configured-secret-1", token, antiforgeryCookie,
            returnUrl: "/credentials");
        Assert.Equal("/credentials", LocationTarget(local));
    }

    [Fact]
    public async Task SeededUsernameComesFromConfiguration()
    {
        // Variant A: Auth:Username unset falls back to the default admin account.
        await using var defaultHost = await AuthHost.StartAsync(password: "configured-secret-1");
        var (defaultToken, defaultCookie) = await defaultHost.GetLoginFormAsync();
        using var adminLogin = await defaultHost.PostLoginAsync("admin", "configured-secret-1", defaultToken, defaultCookie);
        Assert.Equal(HttpStatusCode.Redirect, adminLogin.StatusCode);
        Assert.NotNull(defaultHost.GetAuthCookie(adminLogin));

        // Variant B: a configured username is accepted and the default admin name is not.
        await using var customHost = await AuthHost.StartAsync(username: "root-operator", password: "configured-secret-1");
        var (token, antiforgeryCookie) = await customHost.GetLoginFormAsync();
        using var customLogin = await customHost.PostLoginAsync("root-operator", "configured-secret-1", token, antiforgeryCookie);
        Assert.Equal(HttpStatusCode.Redirect, customLogin.StatusCode);
        Assert.NotNull(customHost.GetAuthCookie(customLogin));
        using var adminRejected = await customHost.PostLoginAsync("admin", "configured-secret-1", token, antiforgeryCookie);
        Assert.Equal(HttpStatusCode.BadRequest, adminRejected.StatusCode);
        Assert.Null(customHost.GetAuthCookie(adminRejected));
    }

    [Fact]
    public async Task ModelCatalogStaysAnonymousWhileVirtualModelsAreEmpty()
    {
        await using var host = await AuthHost.StartAsync(password: "configured-secret-1");
        using var response = await host.Client.GetAsync("/v1/models");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("list", body.GetProperty("object").GetString());
        Assert.Empty(body.GetProperty("data").EnumerateArray());
    }

    [Fact]
    public async Task HealthEndpointsStayAnonymous()
    {
        await using var host = await AuthHost.StartAsync(password: "configured-secret-1", development: true);
        using var health = await host.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using var alive = await host.Client.GetAsync("/alive");
        Assert.Equal(HttpStatusCode.OK, alive.StatusCode);
    }

    [Fact]
    public async Task StartupFailsFastWhenConfiguredPasswordIsTooShort()
    {
        var error = Assert.IsType<InvalidOperationException>(
            await Record.ExceptionAsync(() => AuthHost.StartAsync(password: "short12")));
        Assert.Contains("Auth:Password", error.Message);
    }

    [Fact]
    public async Task StartupFailsFastWhenConfiguredUsernameIsEmpty()
    {
        var error = Assert.IsType<InvalidOperationException>(
            await Record.ExceptionAsync(() => AuthHost.StartAsync(username: "", password: "configured-secret-1")));
        Assert.Contains("Auth:Username", error.Message);
    }

    [Fact]
    public async Task StartupFailsFastWhenSessionHoursAreBelowOne()
    {
        var error = Assert.IsType<InvalidOperationException>(
            await Record.ExceptionAsync(() => AuthHost.StartAsync(sessionHours: 0, password: "configured-secret-1")));
        Assert.Contains("SessionHours", error.Message);
    }

    [Fact]
    public async Task GeneratedPasswordIsLoggedOnceAtStartupWithGuidanceAndWorks()
    {
        await using var host = await AuthHost.StartAsync();
        // The warmup hosted service must log the generated password during startup, before any request.
        var generated = GeneratedPasswordFrom(host);
        Assert.True(generated.Length >= 22);
        Assert.Matches(new Regex("^[A-Za-z0-9_-]+$"), generated);
        var (token, antiforgeryCookie) = await host.GetLoginFormAsync();
        using var login = await host.PostLoginAsync("admin", generated, token, antiforgeryCookie);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.NotNull(host.GetAuthCookie(login));
        using var wrong = await host.PostLoginAsync("admin", "not-the-generated-password", token, antiforgeryCookie);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Null(host.GetAuthCookie(wrong));
        // Exactly one run logs exactly one generated-password line.
        Assert.Single(host.Logs.Where(l => l.Message.Contains("generated for this run:")));
    }

    [Fact]
    public async Task EachRunWithoutConfiguredPasswordGetsAFreshRandomPassword()
    {
        await using var first = await AuthHost.StartAsync();
        await using var second = await AuthHost.StartAsync();
        Assert.NotEqual(GeneratedPasswordFrom(first), GeneratedPasswordFrom(second));
    }

    [Fact]
    public async Task ConfiguredPasswordNeverAppearsInLogs()
    {
        const string password = "distinctive-configured-secret";
        await using var host = await AuthHost.StartAsync(password: password);
        var (token, antiforgeryCookie) = await host.GetLoginFormAsync();
        using var success = await host.PostLoginAsync("admin", password, token, antiforgeryCookie);
        Assert.Equal(HttpStatusCode.Redirect, success.StatusCode);
        using var failure = await host.PostLoginAsync("admin", "wrong-password", token, antiforgeryCookie);
        Assert.Equal(HttpStatusCode.BadRequest, failure.StatusCode);
        Assert.DoesNotContain(password, string.Join("\n", host.Logs.Select(l => l.Message)));
        // No generated-password line exists when a password is configured.
        Assert.DoesNotContain(host.Logs, l => l.Message.Contains("generated for this run:"));
    }

    private static string GeneratedPasswordFrom(AuthHost host)
    {
        var log = host.Logs.FirstOrDefault(l => l.Level == LogLevel.Warning && l.Message.Contains("generated for this run:"));
        Assert.NotNull(log);
        Assert.Contains("Auth:Password", log.Message);
        var match = Regex.Match(log.Message, "generated for this run: ([A-Za-z0-9_-]+)");
        Assert.True(match.Success);
        return match.Groups[1].Value;
    }

    [Fact]
    public async Task LogoutClearsTheSessionAndReprotectsTheDashboard()
    {
        await using var host = await AuthHost.StartAsync(password: "configured-secret-1");
        var (token, antiforgeryCookie) = await host.GetLoginFormAsync();
        using var login = await host.PostLoginAsync("admin", "configured-secret-1", token, antiforgeryCookie);
        var authCookie = host.RequireAuthCookie(login);

        // The sign-out form on the authenticated dashboard issues an antiforgery token bound to the session user,
        // exactly like the browser does; the login page token belongs to the anonymous pre-login user.
        using var dashboardRequest = new HttpRequestMessage(HttpMethod.Get, "/");
        dashboardRequest.Headers.Add("Cookie", AuthHost.CookiePair(authCookie));
        using var dashboard = await host.Client.SendAsync(dashboardRequest);
        Assert.Equal(HttpStatusCode.OK, dashboard.StatusCode);
        var dashboardHtml = await dashboard.Content.ReadAsStringAsync();
        Assert.Contains("Sign out", dashboardHtml);
        var logoutToken = Regex.Match(dashboardHtml, "name=\"__RequestVerificationToken\"\\s+value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(logoutToken);
        var dashboardAntiforgeryCookie = dashboard.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? cookies.Select(c => c.Split(';')[0]).First(c => !c.StartsWith(AuthHost.AuthCookieName + "=", StringComparison.Ordinal))
            : string.Empty;

        using var logoutRequest = new HttpRequestMessage(HttpMethod.Post, "/account/logout")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = logoutToken })
        };
        logoutRequest.Headers.Add("Cookie", dashboardAntiforgeryCookie + "; " + AuthHost.CookiePair(authCookie));
        using var logout = await host.Client.SendAsync(logoutRequest);
        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        var cleared = host.GetAuthCookie(logout);
        Assert.NotNull(cleared);
        Assert.True(cleared.Contains("expires=", StringComparison.OrdinalIgnoreCase)
            || cleared.Contains("max-age=0", StringComparison.OrdinalIgnoreCase));
        using var after = await host.Client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
        Assert.StartsWith("/login", LocationTarget(after));
    }

    [Fact]
    public async Task LoginAndLogoutRejectMissingOrInvalidAntiforgeryTokens()
    {
        await using var host = await AuthHost.StartAsync(password: "configured-secret-1");
        var (token, antiforgeryCookie) = await host.GetLoginFormAsync();
        using var missing = await host.PostLoginAsync("admin", "configured-secret-1", antiforgeryToken: null, antiforgeryCookie);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Null(host.GetAuthCookie(missing));
        using var invalid = await host.PostLoginAsync("admin", "configured-secret-1", "garbage-token", antiforgeryCookie);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Null(host.GetAuthCookie(invalid));
        using var logoutRequest = new HttpRequestMessage(HttpMethod.Post, "/account/logout")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>())
        };
        logoutRequest.Headers.Add("Cookie", antiforgeryCookie);
        using var logout = await host.Client.SendAsync(logoutRequest);
        Assert.Equal(HttpStatusCode.BadRequest, logout.StatusCode);
        Assert.Null(host.GetAuthCookie(logout));
    }

    [Fact]
    public async Task AnonymousDashboardRequestIsChallengedToLogin()
    {
        await using var host = await AuthHost.StartAsync(password: "configured-secret-1");
        using var response = await host.Client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/login", LocationTarget(response));
        Assert.Contains("returnUrl", LocationTarget(response));
    }

    /// <summary>The challenge and login redirects may be relative or absolute; compare a normalized target.</summary>
    private static string LocationTarget(HttpResponseMessage response)
    {
        var location = response.Headers.Location;
        Assert.NotNull(location);
        return location.IsAbsoluteUri ? location.AbsolutePath + location.Query : location.OriginalString;
    }

    [Fact]
    public async Task ForwardedHttpsFromALocalProxyMarksTheSessionCookieSecure()
    {
        // Mirrors Pangolin (or any local reverse proxy) terminating TLS and forwarding the
        // real scheme; the app then marks the session cookie Secure like it would on direct HTTPS.
        await using var host = await AuthHost.StartAsync(password: "configured-secret-1");
        var (token, antiforgeryCookie) = await host.GetLoginFormAsync();
        using var login = await host.PostLoginAsync("admin", "configured-secret-1", token, antiforgeryCookie,
            forwardedProto: "https");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var attributes = host.RequireAuthCookie(login).Split(';').Skip(1).Select(a => a.Trim()).ToList();
        Assert.Contains("secure", attributes);
        // Without the forwarded header the same loopback request stays plain HTTP: no Secure flag,
        // so browsers keep the cookie (the regression this policy pair exists to prevent).
        using var plain = await host.PostLoginAsync("admin", "configured-secret-1", token, antiforgeryCookie);
        var plainAttributes = host.RequireAuthCookie(plain).Split(';').Skip(1).Select(a => a.Trim()).ToList();
        Assert.DoesNotContain("secure", plainAttributes);
    }

    [Fact]
    public async Task LoginPageServesFormWithUsernamePasswordAndAntiforgeryToken()
    {
        await using var host = await AuthHost.StartAsync(password: "configured-secret-1");
        using var response = await host.Client.GetAsync("/login");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("text/html", response.Content.Headers.ContentType?.ToString());
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("name=\"username\"", body);
        Assert.Contains("name=\"password\"", body);
        Assert.Contains("name=\"__RequestVerificationToken\"", body);
        Assert.Matches(new Regex("__RequestVerificationToken\"\\s+value=\"[^\"]+\""), body);
    }

    [Fact]
    public async Task AuthenticatedLoginRequestRedirectsAwayFromTheForm()
    {
        await using var host = await AuthHost.StartAsync(password: "configured-secret-1");
        var (token, antiforgeryCookie) = await host.GetLoginFormAsync();
        using var login = await host.PostLoginAsync("admin", "configured-secret-1", token, antiforgeryCookie);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/login");
        request.Headers.Add("Cookie", AuthHost.CookiePair(host.RequireAuthCookie(login)));
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.NotEqual("/login", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task AuthenticatedDashboardRequestRendersWithoutChallenge()
    {
        await using var host = await AuthHost.StartAsync(password: "configured-secret-1");
        var (token, antiforgeryCookie) = await host.GetLoginFormAsync();
        using var login = await host.PostLoginAsync("admin", "configured-secret-1", token, antiforgeryCookie);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("Cookie", AuthHost.CookiePair(host.RequireAuthCookie(login)));
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Machines", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WrongPasswordAndWrongUsernameFailuresAreIndistinguishable()
    {
        await using var host = await AuthHost.StartAsync(password: "configured-secret-1");
        var (token, antiforgeryCookie) = await host.GetLoginFormAsync();
        // T001-TC02: correct username, wrong password.
        using var wrongPassword = await host.PostLoginAsync("admin", "not-the-password", token, antiforgeryCookie);
        // T001-TC03: wrong username, correct password; must match TC02's failure exactly.
        using var wrongUsername = await host.PostLoginAsync("not-admin", "configured-secret-1", token, antiforgeryCookie);
        Assert.Equal(HttpStatusCode.BadRequest, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrongUsername.StatusCode);
        var wrongPasswordBody = await wrongPassword.Content.ReadAsStringAsync();
        Assert.Equal(wrongPasswordBody, await wrongUsername.Content.ReadAsStringAsync());
        Assert.Equal("Invalid username or password.", wrongPasswordBody);
        Assert.Null(host.GetAuthCookie(wrongPassword));
        Assert.Null(host.GetAuthCookie(wrongUsername));
    }

    /// <summary>
    /// Composes the production auth extensions over the test database and captured logs,
    /// mirroring the Wolai.Web pipeline wiring that Program.cs uses.
    /// </summary>
    internal sealed class AuthHost : IAsyncDisposable
    {
        public const string AuthCookieName = ".Wolai.Auth";

        private readonly TestDatabase _store;
        private readonly WebApplication _app;
        public HttpClient Client { get; }
        public ConcurrentQueue<CapturedLog> Logs { get; }

        private AuthHost(TestDatabase store, WebApplication app, ConcurrentQueue<CapturedLog> logs)
        {
            _store = store;
            _app = app;
            Logs = logs;
            // Auth tests assert redirect and cookie behavior directly; cookies are managed manually.
            Client = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses.Single())
            };
        }

        public static async Task<AuthHost> StartAsync(string? password = null, string? username = null,
            int? sessionHours = null, bool development = false, string? contentRoot = null)
        {
            var store = new TestDatabase();
            var logs = new ConcurrentQueue<CapturedLog>();
            try
            {
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions
                {
                    EnvironmentName = development ? Environments.Development : Environments.Production,
                    // Optional so tests can serve the real wwwroot (static asset content); the
                    // default keeps the historical behavior of using the process directory.
                    ContentRootPath = contentRoot,
                });
                builder.Logging.ClearProviders();
                builder.Logging.AddProvider(new CapturingLogProvider(logs));
                builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
                var auth = new Dictionary<string, string?>();
                if (password is not null) auth["Auth:Password"] = password;
                if (username is not null) auth["Auth:Username"] = username;
                if (sessionHours is not null) auth["Auth:SessionHours"] = sessionHours.Value.ToString(CultureInfo.InvariantCulture);
                builder.Configuration.AddInMemoryCollection(auth);

                store.Register(builder.Services);
                builder.Services.AddSingleton<ProxyConfiguration>();
                builder.Services.AddSingleton<IProxyConfigProvider>(s => s.GetRequiredService<ProxyConfiguration>());
                builder.Services.AddReverseProxy().AddProviderAuthentication();
                builder.Services.AddDashboardAuthentication(builder.Configuration);
                // Mirror Program.cs: trust forwarded headers from local proxies only.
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
                // The test entry assembly is xunit's testhost; point static assets at the Wolai.Web manifest.
                app.MapStaticAssets("Wolai.Web.staticwebassets.endpoints.json");
                app.MapRazorComponents<App>().AddInteractiveServerRenderMode().RequireAuthorization();
                await app.StartAsync();
                return new AuthHost(store, app, logs);
            }
            catch
            {
                await store.DisposeAsync();
                throw;
            }
        }

        public string? GetAuthCookie(HttpResponseMessage response) => response.Headers
            .TryGetValues("Set-Cookie", out var values)
            ? values.FirstOrDefault(v => v.StartsWith(AuthCookieName + "=", StringComparison.Ordinal))
            : null;

        public string RequireAuthCookie(HttpResponseMessage response) =>
            GetAuthCookie(response) ?? throw new AssertionException("No auth cookie was set.", response);

        /// <summary>The name=value pair of a Set-Cookie header, suitable for a request Cookie header.</summary>
        public static string CookiePair(string setCookieHeader) => setCookieHeader.Split(';')[0];

        /// <summary>GET /login and return the antiforgery token plus the antiforgery cookie needed to POST it.</summary>
        public async Task<(string Token, string Cookie)> GetLoginFormAsync()
        {
            using var response = await Client.GetAsync("/login");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            var token = Regex.Match(body, "__RequestVerificationToken\"\\s+value=\"([^\"]+)\"").Groups[1].Value;
            Assert.NotEmpty(token);
            var cookie = response.Headers.TryGetValues("Set-Cookie", out var values)
                ? values.Select(v => v.Split(';')[0]).FirstOrDefault(v => !v.StartsWith(AuthCookieName + "=", StringComparison.Ordinal))
                : null;
            if (cookie is null) throw new AssertionException("No antiforgery cookie was set.", response);
            return (token, cookie);
        }

        public async Task<HttpResponseMessage> PostLoginAsync(string username, string password,
            string? antiforgeryToken, string? antiforgeryCookie, string? returnUrl = null, string? forwardedProto = null)
        {
            var form = new Dictionary<string, string> { ["username"] = username, ["password"] = password };
            if (returnUrl is not null) form["returnUrl"] = returnUrl;
            if (antiforgeryToken is not null) form["__RequestVerificationToken"] = antiforgeryToken;
            using var request = new HttpRequestMessage(HttpMethod.Post, "/account/login")
            {
                Content = new FormUrlEncodedContent(form)
            };
            if (antiforgeryCookie is not null) request.Headers.Add("Cookie", antiforgeryCookie);
            if (forwardedProto is not null) request.Headers.Add("X-Forwarded-Proto", forwardedProto);
            return await Client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
            await _store.DisposeAsync();
        }
    }

    internal sealed record CapturedLog(LogLevel Level, string Category, string Message);

    private sealed class CapturingLogProvider(ConcurrentQueue<CapturedLog> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, logs);
        public void Dispose() { }

        private sealed class CapturingLogger(string category, ConcurrentQueue<CapturedLog> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => logs.Enqueue(new CapturedLog(logLevel, category, formatter(state, exception)));
        }
    }

    internal sealed class AssertionException(string message, HttpResponseMessage response)
        : Exception(message + " Set-Cookie: " + string.Join("; ", response.Headers.TryGetValues("Set-Cookie", out var values) ? values : []));
}