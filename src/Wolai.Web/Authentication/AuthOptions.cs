namespace Wolai.Web.Authentication;

/// <summary>
/// Dashboard admin account configuration bound from the "Auth" section.
/// Validated by <see cref="DashboardAuthExtensions.AddDashboardAuthentication"/> before the app starts serving.
/// </summary>
public sealed class AuthOptions
{
    public const int MinimumPasswordLength = 8;

    public string Username { get; set; } = "admin";
    public string Password { get; set; } = "";
    public int SessionHours { get; set; } = 8;
}