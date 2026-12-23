using System.ComponentModel.DataAnnotations;
using System.Net;

namespace Wolai.Web.Data.Models;

public enum HealthCheckType
{
    Ping,
    Http
}

public sealed class HealthCheck : IValidatableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid MachineId { get; set; }
    public Machine Machine { get; set; } = null!;

    [Required, MaxLength(200)]
    public string Name { get; set; } = "";

    public HealthCheckType Type { get; set; }

    [Required, MaxLength(2048)]
    public string Target { get; set; } = "";

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enum.IsDefined(Type))
        {
            yield return new ValidationResult("Select Ping or Http.", [nameof(Type)]);
        }
        else if (Type == HealthCheckType.Ping)
        {
            if (!IPAddress.TryParse(Target, out _))
                yield return new ValidationResult("A ping target must be an IP address.", [nameof(Target)]);
        }
        else if (!Uri.TryCreate(Target, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.Host))
        {
            yield return new ValidationResult("An HTTP target must be an absolute HTTP or HTTPS URL.", [nameof(Target)]);
        }
    }
}
