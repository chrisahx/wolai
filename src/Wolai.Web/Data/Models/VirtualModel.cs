using System.ComponentModel.DataAnnotations;

namespace Wolai.Web.Data.Models;

public sealed class VirtualModel
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(200)]
    public string Name { get; set; } = "";

    public bool Enabled { get; set; } = true;
    public ICollection<VirtualModelTarget> Targets { get; set; } = new List<VirtualModelTarget>();
}

public sealed class VirtualModelTarget : IValidatableObject
{
    public bool WakeOnRequest { get; set; }
    [Range(1, 3600)] public int WakeDeadlineSeconds { get; set; } = 180;
    [Range(1, 60)] public int ReadinessPollSeconds { get; set; } = 2;
    [Range(1, 30)] public int ReadinessTimeoutSeconds { get; set; } = 5;
    [Range(1, 3600)] public int WakeCooldownSeconds { get; set; } = 30;
    [Range(1, 100)] public int MaxWaitingRequests { get; set; } = 20;
    [Range(1, 3600)] public int RetryAfterSeconds { get; set; } = 30;

    public void CopyWakeSettingsFrom(VirtualModelTarget source)
    {
        WakeOnRequest = source.WakeOnRequest;
        WakeDeadlineSeconds = source.WakeDeadlineSeconds;
        ReadinessPollSeconds = source.ReadinessPollSeconds;
        ReadinessTimeoutSeconds = source.ReadinessTimeoutSeconds;
        WakeCooldownSeconds = source.WakeCooldownSeconds;
        MaxWaitingRequests = source.MaxWaitingRequests;
        RetryAfterSeconds = source.RetryAfterSeconds;
    }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ReadinessTimeoutSeconds > WakeDeadlineSeconds || ReadinessPollSeconds > WakeDeadlineSeconds)
            yield return new ValidationResult("Readiness timeout and poll interval must not exceed the wake deadline.");
    }

    public Guid VirtualModelId { get; set; }
    public VirtualModel VirtualModel { get; set; } = null!;
    public Guid ModelId { get; set; }
    public Model Model { get; set; } = null!;
}
