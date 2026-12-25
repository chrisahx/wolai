namespace Wolai.Agent;

/// <summary>
/// Agent configuration bound from the "Agent" section (appsettings.json plus environment
/// overrides such as Agent__ServerUrl). AllowUntrustedCertificate mirrors the server's
/// UnifiOptions semantics (D005): strict certificate validation unless explicitly opted out.
/// </summary>
public sealed class AgentOptions
{
    /// <summary>Absolute HTTPS base URL of the wolai server (required).</summary>
    public string ServerUrl { get; set; } = "";

    /// <summary>One-time pairing token, used only for first-run pairing (D010). Never logged.</summary>
    public string? PairingToken { get; set; }

    /// <summary>Seconds between command polls (the D006 default cadence).</summary>
    public int PollIntervalSeconds { get; set; } = 10;

    /// <summary>Opt-in relaxation of server certificate validation; reduces server authentication (D005).</summary>
    public bool AllowUntrustedCertificate { get; set; }

    /// <summary>Path of the persisted agent token file; defaults to a platform-appropriate location.</summary>
    public string? TokenFilePath { get; set; }

    /// <summary>Optional machine label included in log messages.</summary>
    public string? MachineName { get; set; }
}