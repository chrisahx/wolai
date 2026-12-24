using System.Security.Cryptography;
using System.Text;

namespace Wolai.Web.Authentication;

/// <summary>
/// Resolves the single dashboard admin credential from configuration and checks login attempts.
/// A configured password is never logged; a generated one is logged exactly once, at startup.
/// </summary>
public sealed class AdminCredentials
{
    // 18 random bytes become 24 URL-safe base64url characters (18 is a multiple of 3, so no padding appears).
    private const int GeneratedPasswordBytes = 18;

    private readonly string _username;
    private readonly string _password;

    public AdminCredentials(AuthOptions options, ILogger<AdminCredentials> logger)
    {
        _username = options.Username.Trim();
        if (string.IsNullOrWhiteSpace(options.Password))
        {
            _password = GeneratePassword();
            // This is the only place the generated password is shown; it is never persisted anywhere.
            logger.LogWarning("No Auth:Password is configured, so a one-time admin password was generated for this run: {Password}. "
                + "It is not stored anywhere and changes on every restart. Set Auth:Password (or the Auth__Password environment variable) to choose a persistent password.",
                _password);
        }
        else
        {
            _password = options.Password;
        }
    }

    public string Username => _username;

    public bool Matches(string? username, string? password)
    {
        if (username is null || password is null) return false;
        // Both factors are always compared so failure timing cannot reveal which one was wrong.
        var usernameMatches = string.Equals(username, _username, StringComparison.Ordinal);
        var passwordMatches = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(_password));
        return usernameMatches && passwordMatches;
    }

    private static string GeneratePassword()
    {
        var bytes = RandomNumberGenerator.GetBytes(GeneratedPasswordBytes);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}