using System.ComponentModel.DataAnnotations;
using System.Net;

namespace Wolai.Web.Data.Models;

public sealed class UnifiCredentials : IValidatableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(200)]
    public string Name { get; set; } = "";

    [MaxLength(2000)]
    public string? Description { get; set; }

    [Required]
    public string Username { get; set; } = "";

    [Required]
    public string Password { get; set; } = "";

    [Required, MaxLength(45)]
    public string Gateway { get; set; } = "";

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!IPAddress.TryParse(Gateway, out _))
            yield return new ValidationResult("Gateway must be an IP address.", [nameof(Gateway)]);
    }
}
