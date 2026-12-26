using System.ComponentModel.DataAnnotations;

namespace Wolai.Web.Services;

/// <summary>
/// Idle power-off worker configuration bound from the optional "IdlePowerOff" section
/// (defaults apply when the section is absent); IntervalSeconds is the evaluation cadence.
/// </summary>
public sealed class IdlePowerOffOptions
{
    [Range(1, 86400)]
    public int IntervalSeconds { get; set; } = 10;
}