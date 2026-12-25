using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Wolai.Agent;

/// <summary>
/// Agent lifetime: validates configuration, pairs and persists credentials on first run,
/// then polls the wolai command channel on a fixed cadence (TimeProvider-injectable),
/// executes poweroff commands through the process seam and best-effort acks each result
/// (D008). Poll authorization failures (401/403) stop the loop with a non-zero exit so a
/// revoked agent never crash-loops. Tokens are never logged; only error types and status
/// classes are.
/// </summary>
public sealed class AgentWorker(
    IOptions<AgentOptions> options,
    AgentTokenStore tokenStore,
    AgentApiClient apiClient,
    IProcessRunner processRunner,
    TimeProvider timeProvider,
    ILogger<AgentWorker> logger)
{
    // The only executable command type (T003 contract): scoped, non-interactive sudo
    // invocation via argument array — no shell interpolation.
    private const string PowerOffExecutable = "sudo";
    private static readonly IReadOnlyList<string> PowerOffArguments = ["-n", "systemctl", "poweroff"];
    private const string UnsupportedNote = "unsupported command type";
    private const string StartFailureNote = "command could not be started";
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(30);
    private const int FailureExitCode = 1;

    private AgentOptions Options => options.Value;

    private string Label => string.IsNullOrWhiteSpace(Options.MachineName) ? "" : $"[{Options.MachineName}] ";

    /// <summary>Runs bootstrap and the poll loop; returns the process exit code (0 on graceful
    /// shutdown, non-zero on configuration or credential failures).</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        if (!TryValidateConfiguration(out var configurationError))
        {
            logger.LogError("{Message}", configurationError);
            return FailureExitCode;
        }

        AgentIdentity? identity;
        try
        {
            identity = await BootstrapAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        if (identity is null)
            return FailureExitCode;
        return await PollLoopAsync(identity, cancellationToken);
    }

    private bool TryValidateConfiguration(out string error)
    {
        if (string.IsNullOrWhiteSpace(Options.ServerUrl))
        {
            error = $"{Label}Agent:ServerUrl is required.";
            return false;
        }
        if (!Uri.TryCreate(Options.ServerUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            error = $"{Label}Agent:ServerUrl must be an absolute HTTPS URL.";
            return false;
        }
        if (Options.PollIntervalSeconds <= 0)
        {
            error = $"{Label}Agent:PollIntervalSeconds must be positive.";
            return false;
        }
        error = "";
        return true;
    }

    /// <summary>Loads the persisted identity or pairs once and persists the result; null on any
    /// startup credential failure (the caller exits non-zero without polling).</summary>
    private async Task<AgentIdentity?> BootstrapAsync(CancellationToken cancellationToken)
    {
        var identity = tokenStore.Load();
        if (identity is not null)
        {
            if (tokenStore.IsLooselyPermissioned())
                logger.LogWarning("{Label}The agent token file {Path} is readable by other users; restrict it to the agent user (chmod 600).",
                    Label, tokenStore.FilePath);
            return identity;
        }

        if (File.Exists(tokenStore.FilePath))
            logger.LogWarning("{Label}The persisted agent token file could not be read; a successful pair replaces it.", Label);

        var pairingToken = Options.PairingToken;
        if (string.IsNullOrWhiteSpace(pairingToken))
        {
            logger.LogError("{Label}No agent token is persisted and Agent:PairingToken is not configured; generate a pairing token in the wolai dashboard and restart the agent.", Label);
            return null;
        }
        return await PairAndPersistAsync(pairingToken, cancellationToken);
    }

    private async Task<AgentIdentity?> PairAndPersistAsync(string pairingToken, CancellationToken cancellationToken)
    {
        logger.LogInformation("{Label}Pairing with the wolai server...", Label);
        var pair = await apiClient.PairAsync(pairingToken, cancellationToken);
        if (pair is null)
        {
            logger.LogError("{Label}Pairing failed; the pairing token is invalid, expired or already used, or the server is unreachable.", Label);
            return null;
        }
        var identity = new AgentIdentity(pair.AgentId, pair.AgentToken);
        tokenStore.Save(identity);
        logger.LogInformation("{Label}Paired as agent {AgentId}; the token was persisted to {Path}.", Label, identity.AgentId, tokenStore.FilePath);
        return identity;
    }

    private async Task<int> PollLoopAsync(AgentIdentity identity, CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromSeconds(Options.PollIntervalSeconds);
        logger.LogInformation("{Label}Polling {Url} for commands every {Seconds}s.", Label, Options.ServerUrl, Options.PollIntervalSeconds);
        while (!cancellationToken.IsCancellationRequested)
        {
            PollResult result;
            try
            {
                result = await apiClient.PollAsync(identity, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return 0;
            }

            if (result.Status == PollStatus.Unauthorized)
            {
                logger.LogError("{Label}The server rejected the agent credentials; polling stopped. An administrator must generate a new pairing token and re-pair.", Label);
                return FailureExitCode;
            }
            await ProcessCommandsAsync(identity, result, cancellationToken);

            if (!await WaitUntilNextTickAsync(interval, cancellationToken))
                return 0;
        }
        return 0;
    }

    // Transient poll failures are logged (type-only) and retried on the next tick; delivered
    // commands are executed and acked.
    private async Task ProcessCommandsAsync(AgentIdentity identity, PollResult result, CancellationToken cancellationToken)
    {
        if (result.Status == PollStatus.TransientError)
        {
            logger.LogWarning("{Label}Command poll failed (network or server error); retrying on the next tick.", Label);
            return;
        }
        foreach (var command in result.Commands)
            await ExecuteAndAckAsync(identity, command, cancellationToken);
    }

    private async Task<bool> WaitUntilNextTickAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(interval, timeProvider, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task ExecuteAndAckAsync(AgentIdentity identity, AgentCommand command, CancellationToken cancellationToken)
    {
        if (!string.Equals(command.Type, "poweroff", StringComparison.Ordinal))
        {
            // Unknown types are never executed; the ack tells the server the agent refused them.
            logger.LogWarning("{Label}Unsupported command type for command {CommandId}; not executing.", Label, command.Id);
            await AckSafelyAsync(identity, command.Id, success: false, UnsupportedNote, cancellationToken);
            return;
        }

        ProcessRunResult run;
        try
        {
            run = await processRunner.RunAsync(PowerOffExecutable, PowerOffArguments, ProcessTimeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning("{Label}The power command could not be run ({ExceptionType}).", Label, exception.GetType().Name);
            run = new ProcessRunResult(false, StartFailureNote);
        }
        // The ack happens even when the shutdown attempt failed, so the server queue reflects
        // reality (the ack itself is best-effort and must not prevent anything).
        await AckSafelyAsync(identity, command.Id, run.Success, run.Note, cancellationToken);
        if (run.Success)
            logger.LogInformation("{Label}Poweroff command {CommandId} completed.", Label, command.Id);
        else
            logger.LogWarning("{Label}Poweroff command {CommandId} failed: {Note}", Label, command.Id, run.Note);
    }

    // Best-effort ack (D008): a rejected or failed ack is logged and the loop continues — the
    // server expires unacked commands via TTL. Never retried, never fatal.
    private async Task AckSafelyAsync(AgentIdentity identity, Guid commandId, bool success, string note,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await apiClient.AckAsync(identity, commandId, success, note, cancellationToken))
                logger.LogWarning("{Label}The result ack for command {CommandId} was not accepted; the server will expire it (best-effort).", Label, commandId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning("{Label}The result ack for command {CommandId} failed ({ExceptionType}); continuing.", Label, commandId, exception.GetType().Name);
        }
    }
}