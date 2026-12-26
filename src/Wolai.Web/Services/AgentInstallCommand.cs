namespace Wolai.Web.Services;

/// <summary>Builds the dashboard's Linux agent installation command.</summary>
public static class AgentInstallCommand
{
    /// <summary>Builds a command for a non-empty server origin and pairing token.</summary>
    /// <exception cref="ArgumentException">An input is null or empty.</exception>
    public static string Build(string serverOrigin, string pairingToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(serverOrigin);
        ArgumentException.ThrowIfNullOrEmpty(pairingToken);
        return "curl -fsSL https://raw.githubusercontent.com/chrisahx/wolai/main/deploy/install-agent.sh | sudo bash -s -- " +
            $"--server {serverOrigin.TrimEnd('/')} --token {pairingToken}";
    }
}
