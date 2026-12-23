using System.ComponentModel.DataAnnotations;

namespace Wolai.Web.Services;

public sealed class MachineHealthOptions
{
    [Range(1, 86400)]
    public int IntervalSeconds { get; set; } = 10;

    [Range(1, 256)]
    public int MaxConcurrency { get; set; } = 8;

    [Range(1, 86400)]
    public int StaleAfterSeconds { get; set; } = 30;
}
