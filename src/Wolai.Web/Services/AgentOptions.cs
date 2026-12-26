namespace Wolai.Web.Services;

/// <summary>
/// Agent command channel configuration bound from the optional "Agent" section (D006/D010
/// defaults); when the section is absent the defaults apply.
/// </summary>
public sealed class AgentOptions
{
    public int PollIntervalSeconds { get; set; } = 10;
    public int MissThreshold { get; set; } = 3;
    public int CommandTtlSeconds { get; set; } = 300;
    public int PairingTokenTtlMinutes { get; set; } = 15;
}