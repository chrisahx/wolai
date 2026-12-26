using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Wolai.Agent;

/// <summary>A command delivered by the server poll (the T003 contract DTO).</summary>
public sealed record AgentCommand(Guid Id, string Type, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt);

/// <summary>Outcome class of one poll tick.</summary>
public enum PollStatus
{
    Success,
    Unauthorized,
    TransientError
}

/// <summary>Result of a poll: the delivered commands, an authorization failure (stop polling)
/// or a transient failure (retry on the next tick).</summary>
public sealed record PollResult(PollStatus Status, IReadOnlyList<AgentCommand> Commands)
{
    public static PollResult Success(IReadOnlyList<AgentCommand> commands) => new(PollStatus.Success, commands);

    public static PollResult Unauthorized { get; } = new(PollStatus.Unauthorized, []);

    public static PollResult TransientError { get; } = new(PollStatus.TransientError, []);
}

/// <summary>The one-time pair result: the machine's agent id and its freshly issued agent token.</summary>
public sealed record PairResult(Guid AgentId, string AgentToken);

/// <summary>
/// HTTP client for the wolai agent channel: anonymous pairing, bearer command poll and
/// best-effort result ack. Tokens travel only in request bodies and headers and are never
/// logged; acks treat any non-success response as a best-effort failure and never throw.
/// </summary>
public sealed class AgentApiClient(HttpClient httpClient)
{
    /// <summary>Trades a pairing token for the agent identity; null on rejection, a malformed
    /// response or an unreachable server.</summary>
    public async Task<PairResult?> PairAsync(string pairingToken, CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.PostAsJsonAsync("/agents/pair", new { pairingToken }, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;
            return await response.Content.ReadFromJsonAsync<PairResult>(cancellationToken: cancellationToken);
        }
        catch (HttpRequestException) { return null; }
        catch (JsonException) { return null; }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
    }

    /// <summary>Polls the command queue. 401/403 mean the credentials are revoked or invalid
    /// (stop polling); network errors, 5xx and malformed bodies are transient (retry next tick).</summary>
    public async Task<PollResult> PollAsync(AgentIdentity identity, CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/agents/{identity.AgentId}/commands");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", identity.AgentToken);
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if ((int)response.StatusCode is 401 or 403)
                return PollResult.Unauthorized;
            if (!response.IsSuccessStatusCode)
                return PollResult.TransientError;
            var commands = await response.Content.ReadFromJsonAsync<List<AgentCommand>>(cancellationToken: cancellationToken);
            return PollResult.Success(commands ?? []);
        }
        catch (HttpRequestException) { return PollResult.TransientError; }
        catch (JsonException) { return PollResult.TransientError; }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { return PollResult.TransientError; }
    }

    /// <summary>Acks a command result. Any non-success response (including 400/404) or network
    /// failure is a best-effort miss: false, never an exception, never retried (D008 — the
    /// server expires unacked commands via TTL).</summary>
    public async Task<bool> AckAsync(AgentIdentity identity, Guid commandId, bool success, string note,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/agents/{identity.AgentId}/commands/{commandId}/result")
            {
                Content = JsonContent.Create(new { success, note })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", identity.AgentToken);
            using var response = await httpClient.SendAsync(request, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { return false; }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }
}