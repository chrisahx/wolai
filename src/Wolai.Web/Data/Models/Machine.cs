using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.NetworkInformation;

namespace Wolai.Web.Data.Models;

public sealed class Machine : IValidatableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(200)]
    public string Name { get; set; } = "";

    [MaxLength(2000)]
    public string? Description { get; set; }

    [Required, MaxLength(45)]
    public string IpAddress { get; set; } = "";

    [Required, MaxLength(17)]
    public string MacAddress { get; set; } = "";

    public string? AgentToken { get; set; }
    public DateTime? AgentTokenIssuedAt { get; set; }
    public string? AgentPairingToken { get; set; }
    public DateTime? AgentPairingTokenExpiresAt { get; set; }
    public DateTime? LastSeenAt { get; set; }

    // Null means idle power-off is disabled for the machine; a set value must be positive.
    [Range(1, int.MaxValue)]
    public int? IdleTimeoutSeconds { get; set; }

    public ICollection<InferenceProvider> Providers { get; set; } = new List<InferenceProvider>();

    public ICollection<HealthCheck> HealthChecks { get; set; } = new List<HealthCheck>();

    public ICollection<MachineAgentCommand> AgentCommands { get; set; } = new List<MachineAgentCommand>();

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!IPAddress.TryParse(IpAddress, out _))
            yield return new ValidationResult("IpAddress must be an IP address.", [nameof(IpAddress)]);

        if (!PhysicalAddress.TryParse(MacAddress, out var address) || address.GetAddressBytes().Length != 6)
            yield return new ValidationResult("MacAddress must be a six-byte Ethernet MAC address.", [nameof(MacAddress)]);
    }
}
