using System.Net;
using System.Text.RegularExpressions;

namespace Wolai.Web.Tests;

/// <summary>
/// T004 login-page dark theme contracts (dark-ui-theme): the anonymous sign-in page renders dark
/// and theme-consistent (T001 tokens) while preserving every functional contract — form action,
/// hidden fields, exact input attributes, button, headings and title. Reuses the full-app harness
/// from <see cref="DashboardAuthTests"/>. T004-TC03 (the login POST flow) is regression-covered by
/// DashboardAuthTests.CorrectCredentialsSignInWithHardenedCookieAndRedirectHome and T004-TC04 by
/// the full suite; neither is duplicated here.
/// </summary>
public sealed class LoginPageThemeTests
{
    /// <summary>Hex color literals such as #fff / #22d3ee, not #identifier selectors like #blazor-error-ui.</summary>
    private static readonly Regex HexColor = new(@"#[0-9a-fA-F]{3,8}(?![0-9a-fA-F-])");

    /// <summary>Light background leftovers (the template's original palette) in any casing.
    /// Word-bounded so unrelated identifiers (IsNullOrWhiteSpace) and the white-space property
    /// do not false-positive; matches standalone CSS color keywords only.</summary>
    private static readonly Regex LightBackgroundLiteral =
        new(@"(?<![\w-])white(?![\w-])|lightyellow", RegexOptions.IgnoreCase);

    /// <summary>T004-TC01: anonymous GET /login returns 200 with the dark, theme-consistent
    /// presentation and every functional contract intact (AC1/AC2).</summary>
    [Fact]
    public async Task AnonymousLoginReturnsDarkThemePageWithFunctionalContracts()
    {
        await using var host = await DashboardAuthTests.AuthHost.StartAsync(password: "configured-secret-1");
        using var response = await host.Client.GetAsync("/login");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("text/html", response.Content.Headers.ContentType?.ToString());
        var body = await response.Content.ReadAsStringAsync();

        // Functional contracts: form target, hidden fields and the exact input attributes.
        Assert.Contains("action=\"/account/login\"", body);
        var returnUrlInput = Regex.Match(body, "<input[^>]*name=\"returnUrl\"[^>]*>").Value;
        Assert.Contains("type=\"hidden\"", returnUrlInput);
        var tokenInput = Regex.Match(body, "<input[^>]*name=\"__RequestVerificationToken\"[^>]*>").Value;
        Assert.Contains("type=\"hidden\"", tokenInput);
        Assert.Matches(new Regex("__RequestVerificationToken\"\\s+value=\"[^\"]+\""), body);
        var usernameInput = Regex.Match(body, "<input[^>]*name=\"username\"[^>]*>").Value;
        Assert.Contains("autocomplete=\"username\"", usernameInput);
        Assert.Contains("autofocus", usernameInput);
        Assert.Contains("required", usernameInput);
        var passwordInput = Regex.Match(body, "<input[^>]*name=\"password\"[^>]*>").Value;
        Assert.Contains("type=\"password\"", passwordInput);
        Assert.Contains("autocomplete=\"current-password\"", passwordInput);
        Assert.Contains("required", passwordInput);
        Assert.Matches(new Regex("<button[^>]*>Sign in</button>"), body);
        Assert.Contains("<h1>Wolai sign in</h1>", body);
        Assert.Contains("<title>Sign in · Wolai</title>", body);

        // Dark-theme evidence (AC1): the T001 stylesheets are linked, the dark color scheme is
        // forced inline so the page renders dark even before external CSS loads, and no
        // light-background literals remain.
        Assert.Contains("href=\"/css/theme.css\"", body);
        Assert.Contains("href=\"/css/base.css\"", body);
        Assert.Contains("color-scheme: dark", body);
        Assert.DoesNotMatch(LightBackgroundLiteral, body);
    }

    /// <summary>T004-TC02: an authenticated admin GET /login?returnUrl=/machines is redirected to
    /// the validated local returnUrl (redirect-if-authenticated preserved); off-site targets still
    /// fall back to / (open-redirect protection untouched) (AC2).</summary>
    [Fact]
    public async Task AuthenticatedLoginGetRedirectsToValidatedReturnUrl()
    {
        await using var host = await DashboardAuthTests.AuthHost.StartAsync(password: "configured-secret-1");
        var (token, antiforgeryCookie) = await host.GetLoginFormAsync();
        using var login = await host.PostLoginAsync("admin", "configured-secret-1", token, antiforgeryCookie);
        var authCookie = DashboardAuthTests.AuthHost.CookiePair(host.RequireAuthCookie(login));

        using var local = new HttpRequestMessage(HttpMethod.Get, "/login?returnUrl=/machines");
        local.Headers.Add("Cookie", authCookie);
        using var localResponse = await host.Client.SendAsync(local);
        Assert.Equal(HttpStatusCode.Redirect, localResponse.StatusCode);
        Assert.Equal("/machines", localResponse.Headers.Location?.OriginalString);

        using var offSite = new HttpRequestMessage(HttpMethod.Get, "/login?returnUrl=https://evil.example/");
        offSite.Headers.Add("Cookie", authCookie);
        using var offSiteResponse = await host.Client.SendAsync(offSite);
        Assert.Equal(HttpStatusCode.Redirect, offSiteResponse.StatusCode);
        Assert.Equal("/", offSiteResponse.Headers.Location?.OriginalString);
    }

    /// <summary>T004-TC05 (added hardening): every stylesheet the login page references resolves
    /// anonymously with 200 — the linked-theme mechanism works on the anonymous route.</summary>
    [Fact]
    public async Task LoginPageStylesheetLinksResolveAnonymously()
    {
        await using var host = await DashboardAuthTests.AuthHost.StartAsync(password: "configured-secret-1",
            contentRoot: ThemeFoundationTests.WebProjectRoot());
        using var page = await host.Client.GetAsync("/login");
        var body = await page.Content.ReadAsStringAsync();
        var hrefs = Regex.Matches(body, "<link rel=\"stylesheet\" href=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value).ToList();
        Assert.NotEmpty(hrefs);
        foreach (var href in hrefs)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, href);
            request.Headers.Add("Accept-Encoding", "identity");
            using var response = await host.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    /// <summary>T004-TC06 (added hardening): the auth extension source stays free of literal theme
    /// colors and the login markup consumes theme tokens via var(...) — the single-source rule
    /// (DEC-002/R6; no literal theme colors outside theme.css).</summary>
    [Fact]
    public void AuthSourceHasNoLiteralThemeColorsAndLoginPageConsumesTokens()
    {
        var source = File.ReadAllText(Path.Combine(ThemeFoundationTests.WebProjectRoot(),
            "Authentication", "DashboardAuthExtensions.cs"));
        Assert.DoesNotMatch(HexColor, source);
        Assert.DoesNotMatch(new Regex(@"rgba?\(", RegexOptions.IgnoreCase), source);
        Assert.DoesNotMatch(LightBackgroundLiteral, source);
        Assert.DoesNotContain("color-scheme: light", source);
        // Token consumption: the login layout must reference theme.css tokens, not duplicate values.
        Assert.Contains("var(--", source);
    }
}
