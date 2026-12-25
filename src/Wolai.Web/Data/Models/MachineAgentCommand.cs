using System.ComponentModel.DataAnnotations;

namespace Wolai.Web.Data.Models;

public enum MachineAgentCommandType
{
    Poweroff
}

public enum MachineAgentCommandStatus
{
    Pending,
    Delivered,
    Completed,
    Expired
}

public sealed class MachineAgentCommand : IValidatableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid MachineId { get; set; }
    public Machine Machine { get; set; } = null!;

    public MachineAgentCommandType Type { get; set; }

    public MachineAgentCommandStatus Status { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? DeliveredAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }

    [MaxLength(500)]
    public string? ResultNote { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        // Type/Status persist as strings, so an out-of-range enum would silently store its number.
        if (!Enum.IsDefined(Type))
            yield return new ValidationResult("Command type must be Poweroff.", [nameof(Type)]);
        if (!Enum.IsDefined(Status))
            yield return new ValidationResult("Command status must be Pending, Delivered, Completed or Expired.", [nameof(Status)]);
    }
}