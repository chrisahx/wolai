using System.ComponentModel.DataAnnotations;
using System.Net.Http.Headers;

namespace Wolai.Web.Data.Models;

public enum ProviderAuthenticationType { None, Bearer }

public sealed class InferenceProvider : IValidatableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MachineId { get; set; }
    public Machine Machine { get; set; } = null!;
    [Required, MaxLength(200)] public string Name { get; set; } = "";
    [Required, MaxLength(200)] public string Type { get; set; } = "";
    [Required, RegularExpression("https?")] public string Scheme { get; set; } = "http";
    [Range(1, 65535)] public int Port { get; set; } = 8080;
    public ProviderAuthenticationType AuthenticationType { get; set; }
    public string? BearerToken { get; set; }
    // A configuration revision invalidates health results without publishing credentials.
    public Guid Revision { get; set; } = Guid.NewGuid();
    [MaxLength(2048)] public string? HealthCheckPath { get; set; }
    public bool HealthCheckUseAuthentication { get; set; } = true;
    public ICollection<Model> Models { get; set; } = new List<Model>();

    public Uri BaseUri => new UriBuilder(Scheme, Machine.IpAddress, Port).Uri;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enum.IsDefined(AuthenticationType))
            yield return new ValidationResult("Select None or Bearer authentication.", [nameof(AuthenticationType)]);
        if (AuthenticationType == ProviderAuthenticationType.Bearer &&
            (string.IsNullOrWhiteSpace(BearerToken) || !IsBearerToken(BearerToken)))
            yield return new ValidationResult("Bearer authentication requires a valid token (without the Bearer prefix).", [nameof(BearerToken)]);
        if (AuthenticationType == ProviderAuthenticationType.None && BearerToken is not null)
            yield return new ValidationResult("Remove the token when authentication is None.", [nameof(BearerToken)]);
        if (!string.IsNullOrEmpty(HealthCheckPath) &&
            (!HealthCheckPath.StartsWith('/') || HealthCheckPath.StartsWith("//") ||
             HealthCheckPath.Contains('\\') || HealthCheckPath.Any(char.IsControl) ||
             !Uri.TryCreate("http://provider.invalid" + HealthCheckPath, UriKind.Absolute, out var uri) ||
             uri.Host != "provider.invalid" || !string.IsNullOrEmpty(uri.Fragment)))
            yield return new ValidationResult("Health check must be a local absolute path such as /health (no host or fragment).", [nameof(HealthCheckPath)]);
    }

    private static bool IsBearerToken(string token) =>
        token.All(c => char.IsAsciiLetterOrDigit(c) || "-._~+/=".Contains(c)) &&
        AuthenticationHeaderValue.TryParse("Bearer " + token, out _);
}
