using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wolai.Web.Tests;

/// <summary>
/// T001 theme foundation contracts (dark-ui-theme): served stylesheets, authenticated shell
/// markup and repository-level token rules. Reuses the authenticated harness from
/// <see cref="DashboardAuthTests"/>; static assets are anonymous.
/// </summary>
public sealed class ThemeFoundationTests
{
    /// <summary>Required design-token vocabulary (DEC-004). Builders may add tokens, never omit these.</summary>
    private static readonly string[] RequiredTokens =
    [
        // Colors
        "--color-bg", "--color-surface", "--color-surface-raised", "--color-border",
        "--color-border-strong", "--color-text", "--color-text-muted", "--color-accent",
        "--color-accent-hover", "--color-on-accent", "--color-success", "--color-danger",
        "--color-warning", "--color-focus-ring",
        // Radii
        "--radius-sm", "--radius-md", "--radius-lg", "--radius-full",
        // Spacing
        "--space-1", "--space-2", "--space-3", "--space-4", "--space-5", "--space-6",
        // Elevation
        "--shadow-md", "--shadow-lg",
        // Type/motion
        "--font-sans", "--font-mono", "--transition-fast",
    ];

    /// <summary>Hex color literals such as #fff / #6b9ed2, not #identifier selectors like #blazor-error-ui.</summary>
    private static readonly Regex HexColor = new(@"#[0-9a-fA-F]{3,8}(?![0-9a-fA-F-])");

    /// <summary>Locates the Wolai.Web project directory (source tree) from the test run.</summary>
    internal static string WebProjectRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Wolai.Web");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate src/Wolai.Web from " + AppContext.BaseDirectory);
    }

    /// <summary>T001-TC01: the served theme stylesheet defines the dark scheme and every required token.</summary>
    [Fact]
    public async Task ThemeStylesheetIsServedWithDarkSchemeAndRequiredTokens()
    {
        await using var host = await DashboardAuthTests.AuthHost.StartAsync(password: "configured-secret-1",
            contentRoot: WebProjectRoot());
        // Ask for the plain variant: the manifest also exposes a pre-compressed gzip endpoint.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/css/theme.css");
        request.Headers.Add("Accept-Encoding", "identity");
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(":root", body);
        Assert.Contains("color-scheme: dark", body);
        foreach (var token in RequiredTokens)
            Assert.Contains(token + ":", body);
    }

    /// <summary>T001-TC02: the served global stylesheet contains no literal hex/rgb colors — tokens only.</summary>
    [Fact]
    public async Task BaseStylesheetIsServedWithTokenColorsOnly()
    {
        await using var host = await DashboardAuthTests.AuthHost.StartAsync(password: "configured-secret-1",
            contentRoot: WebProjectRoot());
        using var request = new HttpRequestMessage(HttpMethod.Get, "/css/base.css");
        request.Headers.Add("Accept-Encoding", "identity");
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.NotEmpty(body);
        Assert.DoesNotMatch(HexColor, body);
        Assert.DoesNotMatch(new Regex(@"rgba?\(", RegexOptions.IgnoreCase), body);
    }

    /// <summary>T001-TC03: the authenticated dashboard references the theme and base stylesheets via
    /// @Assets and no longer references the removed app.css. Fingerprinting itself is verified against
    /// the static-web-assets manifest: the test host uses the Build manifest, which renders logical
    /// paths, while published manifests serve fingerprinted URLs for the same assets.</summary>
    [Fact]
    public async Task DashboardReferencesNewStylesheetsAndNoAppCss()
    {
        await using var host = await DashboardAuthTests.AuthHost.StartAsync(password: "configured-secret-1",
            contentRoot: WebProjectRoot());
        var html = await GetDashboardHtmlAsync(host);
        Assert.Matches(new Regex("<link rel=\"stylesheet\" href=\"[^\"]*theme(\\.[A-Za-z0-9_-]+)?\\.css\""), html);
        Assert.Matches(new Regex("<link rel=\"stylesheet\" href=\"[^\"]*base(\\.[A-Za-z0-9_-]+)?\\.css\""), html);
        Assert.DoesNotContain("app.css", html);

        // The manifest ships fingerprinted routes for both stylesheets (e.g. css/theme.<fp>.css).
        using var manifest = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Wolai.Web.staticwebassets.endpoints.json")));
        var routes = manifest.RootElement.GetProperty("Endpoints").EnumerateArray()
            .Select(endpoint => endpoint.GetProperty("Route").GetString()!)
            .ToList();
        Assert.Contains(routes, route => Regex.IsMatch(route, @"^css/theme\.[A-Za-z0-9_-]+\.css$"));
        Assert.Contains(routes, route => Regex.IsMatch(route, @"^css/base\.[A-Za-z0-9_-]+\.css$"));
    }

    /// <summary>T001-TC04: the authenticated shell renders the nav links, the account username area and
    /// the sign-out antiforgery form (DEC-005 preserved contracts).</summary>
    [Fact]
    public async Task DashboardRendersNavAccountAreaAndLogoutAntiforgeryForm()
    {
        await using var host = await DashboardAuthTests.AuthHost.StartAsync(password: "configured-secret-1");
        var html = await GetDashboardHtmlAsync(host);
        foreach (var href in new[] { "/", "/credentials", "/machines", "/proxy" })
            Assert.Contains("href=\"" + href + "\"", html);
        // Account area shows the signed-in username and posts to the logout endpoint with a
        // freshly issued antiforgery token, exactly like the pre-restyle shell.
        // Blazor scopes rendered elements with a b-* attribute, so allow extra attributes on the span.
        Assert.Matches(new Regex("<span[^>]*>admin</span>"), html);
        Assert.Contains("action=\"/account/logout\"", html);
        Assert.Matches(new Regex("name=\"__RequestVerificationToken\"\\s+value=\"[^\"]+\""), html);
        Assert.Contains("Sign out", html);
    }

    /// <summary>T001-TC05: the shell renders the reconnect modal and Blazor error UI with every
    /// DEC-005 contract identifier and state class intact.</summary>
    [Fact]
    public async Task ShellRendersReconnectModalAndErrorUiContractIdentifiers()
    {
        await using var host = await DashboardAuthTests.AuthHost.StartAsync(password: "configured-secret-1");
        var html = await GetDashboardHtmlAsync(host);
        Assert.Contains("id=\"components-reconnect-modal\"", html);
        Assert.Contains("id=\"components-reconnect-button\"", html);
        Assert.Contains("id=\"components-resume-button\"", html);
        foreach (var stateClass in new[]
        {
            "components-reconnect-first-attempt-visible",
            "components-reconnect-repeated-attempt-visible",
            "components-reconnect-failed-visible",
            "components-pause-visible",
            "components-resume-failed-visible",
            "components-rejoining-animation",
        })
            Assert.Contains(stateClass, html);
        Assert.Contains("id=\"blazor-error-ui\"", html);
        Assert.Contains("class=\"reload\"", html);
        Assert.Contains("class=\"dismiss\"", html);
    }

    /// <summary>T001-TC06 (file-based contract, DEC-002/AC4/DEC-009): no light leftovers in the global
    /// stylesheets, no hex color literals in T001-owned scoped CSS (Components/Layout) or the
    /// MainLayout markup, and the MainLayout logic lives in its code-behind partial (DEC-001).
    /// Page-level scoped CSS is enforced by T002/T003's own contract tests.</summary>
    [Fact]
    public void ThemeFilesKeepTokenContractAndMainLayoutLogicIsExtracted()
    {
        var webRoot = WebProjectRoot();
        var cssDir = Path.Combine(webRoot, "wwwroot", "css");
        var theme = File.ReadAllText(Path.Combine(cssDir, "theme.css"));
        var baseCss = File.ReadAllText(Path.Combine(cssDir, "base.css"));
        Assert.DoesNotContain("lightyellow", theme + baseCss);
        Assert.DoesNotContain("color-scheme: light", theme + baseCss);

        foreach (var scoped in Directory.EnumerateFiles(Path.Combine(webRoot, "Components", "Layout"),
                     "*.razor.css", SearchOption.AllDirectories))
            Assert.DoesNotMatch(HexColor, File.ReadAllText(scoped));

        var layoutDir = Path.Combine(webRoot, "Components", "Layout");
        var mainLayout = File.ReadAllText(Path.Combine(layoutDir, "MainLayout.razor"));
        Assert.DoesNotContain("@code", mainLayout);
        Assert.DoesNotMatch(HexColor, mainLayout);
        Assert.True(File.Exists(Path.Combine(layoutDir, "MainLayout.razor.cs")),
            "MainLayout logic must live in MainLayout.razor.cs (DEC-001).");
    }

    /// <summary>Log in as the seeded admin and return the authenticated dashboard HTML.</summary>
    private static async Task<string> GetDashboardHtmlAsync(DashboardAuthTests.AuthHost host)
    {
        var (token, antiforgeryCookie) = await host.GetLoginFormAsync();
        using var login = await host.PostLoginAsync("admin", "configured-secret-1", token, antiforgeryCookie);
        var authCookie = host.RequireAuthCookie(login);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("Cookie", DashboardAuthTests.AuthHost.CookiePair(authCookie));
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }
}
