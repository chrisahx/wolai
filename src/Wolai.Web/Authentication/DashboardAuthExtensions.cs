using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Wolai.Web.Authentication;

/// <summary>
/// Registers the dashboard cookie authentication and maps the anonymous login/logout endpoints.
/// Program.cs and the integration tests compose the same wiring through these extensions.
/// </summary>
public static class DashboardAuthExtensions
{
    public const string AuthCookieName = ".Wolai.Auth";
    public const string LoginPath = "/login";

    // The same generic failure is returned for a wrong username and a wrong password so neither factor is disclosed.
    private const string LoginFailureMessage = "Invalid username or password.";
    private const string AntiforgeryFailureMessage = "The request could not be verified. Reload the page and try again.";

    public static IServiceCollection AddDashboardAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        var auth = ValidateAuth(configuration.GetSection("Auth").Get<AuthOptions>() ?? new AuthOptions());

        // Validation already failed fast above if the configuration is invalid; share the validated snapshot.
        services.AddSingleton(auth);
        services.AddSingleton<AdminCredentials>();
        // Construct AdminCredentials during host startup so a generated password reaches the log before any request.
        services.AddHostedService<AdminCredentialWarmup>();
        services.AddHttpContextAccessor();
        services.AddCascadingAuthenticationState();
        services.AddAuthorization();
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = AuthCookieName;
                options.Cookie.HttpOnly = true;
                // SameAsRequest marks the cookie Secure on HTTPS requests only. With Always, a
                // plain-HTTP deployment outside localhost (browsers accept Secure cookies on
                // http://localhost but discard them elsewhere) silently drops the session cookie,
                // so sign-in redirects back to the login page with no error at all.
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.LoginPath = LoginPath;
                options.ReturnUrlParameter = "returnUrl";
                options.ExpireTimeSpan = TimeSpan.FromHours(auth.SessionHours);
                options.SlidingExpiration = true;
            });
        return services;
    }

    public static IEndpointRouteBuilder MapDashboardAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(LoginPath, (HttpContext context, IAntiforgery antiforgery) =>
        {
            var returnUrl = LocalOrRoot(context.Request.Query["returnUrl"]);
            if (context.User.Identity?.IsAuthenticated == true)
                return Results.Redirect(returnUrl);
            var tokens = antiforgery.GetAndStoreTokens(context);
            return Results.Content(LoginPage(returnUrl, tokens.RequestToken ?? string.Empty), "text/html; charset=utf-8");
        });

        endpoints.MapPost("/account/login", async (HttpContext context, IAntiforgery antiforgery,
            AdminCredentials credentials, IFormCollection form) =>
        {
            if (!await IsAntiforgeryValidAsync(context, antiforgery))
                return TextBadRequest(AntiforgeryFailureMessage);
            if (!credentials.Matches(form["username"], form["password"]))
                return TextBadRequest(LoginFailureMessage);
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, credentials.Username)],
                CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            return Results.Redirect(LocalOrRoot(form["returnUrl"]));
        });

        endpoints.MapPost("/account/logout", async (HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await IsAntiforgeryValidAsync(context, antiforgery))
                return TextBadRequest(AntiforgeryFailureMessage);
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect(LoginPath);
        });

        return endpoints;
    }

    /// <summary>Rejects invalid Auth configuration before the app builds or binds a listener.</summary>
    private static AuthOptions ValidateAuth(AuthOptions auth)
    {
        if (string.IsNullOrWhiteSpace(auth.Username))
            throw new InvalidOperationException("Auth:Username must not be empty or whitespace.");
        if (!string.IsNullOrWhiteSpace(auth.Password) && auth.Password.Length < AuthOptions.MinimumPasswordLength)
            throw new InvalidOperationException(
                $"Auth:Password must be at least {AuthOptions.MinimumPasswordLength} characters when configured; leave it empty to generate a random password for each run.");
        if (auth.SessionHours < 1)
            throw new InvalidOperationException("Auth:SessionHours must be at least 1.");
        return auth;
    }

    private static IResult TextBadRequest(string message) =>
        Results.Content(message, "text/plain; charset=utf-8", statusCode: StatusCodes.Status400BadRequest);

    private static async Task<bool> IsAntiforgeryValidAsync(HttpContext context, IAntiforgery antiforgery)
    {
        try
        {
            await antiforgery.ValidateRequestAsync(context);
            return true;
        }
        catch (AntiforgeryValidationException)
        {
            return false;
        }
    }

    /// <summary>Honors only local absolute paths so a login cannot be turned into an open redirect.</summary>
    private static string LocalOrRoot(string? returnUrl) =>
        returnUrl is { Length: > 0 } && returnUrl.StartsWith('/')
        && !returnUrl.StartsWith("//", StringComparison.Ordinal) && !returnUrl.StartsWith("/\\", StringComparison.Ordinal)
            ? returnUrl
            : "/";

    private static string LoginPage(string returnUrl, string token) => $$"""
        <!DOCTYPE html>
        <html lang="en" style="color-scheme: dark;">
        <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1.0" />
            <title>Sign in · Wolai</title>
            <link rel="stylesheet" href="/css/theme.css" />
            <link rel="stylesheet" href="/css/base.css" />
            <style>
                /* Login-page layout only; every theme value comes from css/theme.css tokens (DEC-002). */
                .login-page { max-width: 24rem; margin: 12vh auto; padding: 0 var(--space-4); }
                .login-page h1 { margin: 0 0 var(--space-5); text-align: center; }
                .login-page .btn { width: 100%; justify-content: center; }
            </style>
        </head>
        <body>
            <main class="login-page">
                <h1>Wolai sign in</h1>
                <form method="post" action="/account/login" class="card">
                    <input type="hidden" name="returnUrl" value="{{WebUtility.HtmlEncode(returnUrl)}}" />
                    <input type="hidden" name="__RequestVerificationToken" value="{{token}}" />
                    <div class="field">
                        <label for="login-username">Username</label>
                        <input id="login-username" type="text" name="username" autocomplete="username" autofocus required />
                    </div>
                    <div class="field">
                        <label for="login-password">Password</label>
                        <input id="login-password" type="password" name="password" autocomplete="current-password" required />
                    </div>
                    <button type="submit" class="btn btn-primary">Sign in</button>
                </form>
            </main>
        </body>
        </html>
        """;
}

/// <summary>Forces <see cref="AdminCredentials"/> construction at host startup so a generated password is logged once per run.</summary>
internal sealed class AdminCredentialWarmup(IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Constructing AdminCredentials logs a generated password once per run; the instance itself is unused here.
        _ = services.GetRequiredService<AdminCredentials>();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}