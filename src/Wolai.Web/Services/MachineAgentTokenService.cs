using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wolai.Web.Data;

namespace Wolai.Web.Services;

/// <summary>
/// Issues, pairs and revokes the per-machine agent credentials (D004/D010): a one-time pairing
/// token that trades for a persistent agent token. Plaintext tokens are returned once and never
/// logged; stored tokens are compared with CryptographicOperations.FixedTimeEquals.
/// </summary>
public sealed class MachineAgentTokenService(
    WolaiDbContext db, IOptions<AgentOptions> options, TimeProvider timeProvider)
{
    // 32 random bytes become 43 URL-safe base64url characters (D010; AdminCredentials precedent).
    private const int AgentTokenBytes = 32;

    /// <summary>Generates a one-time pairing token, superseding any previous one, and returns its plaintext once.</summary>
    public async Task<string> GeneratePairingTokenAsync(Guid machineId, CancellationToken cancellationToken = default)
    {
        var machine = await db.Machines.SingleOrDefaultAsync(x => x.Id == machineId, cancellationToken)
            ?? throw new InvalidOperationException("The machine no longer exists.");
        // Regeneration supersedes the previous pairing token (D004): the column holds only the newest.
        var pairingToken = GenerateToken();
        machine.AgentPairingToken = pairingToken;
        machine.AgentPairingTokenExpiresAt = timeProvider.GetUtcNow().UtcDateTime.AddMinutes(options.Value.PairingTokenTtlMinutes);
        await db.SaveChangesAsync(cancellationToken);
        return pairingToken;
    }

    /// <summary>
    /// Trades a valid pairing token for a freshly issued agent token; returns null when the token
    /// is unknown, expired or already used. A successful pair consumes the pairing token (D010).
    /// </summary>
    public async Task<AgentPairingResult?> PairAsync(string? pairingToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pairingToken)) return null;
        // Tokens are stored encrypted, so candidates must be decrypted in memory and compared in
        // constant time; the machine count makes the scan trivial at homelab scale.
        var candidates = await db.Machines.Where(x => x.AgentPairingToken != null).ToListAsync(cancellationToken);
        var machine = candidates.FirstOrDefault(x => Matches(x.AgentPairingToken, pairingToken));
        if (machine is null) return null;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (machine.AgentPairingTokenExpiresAt is null || machine.AgentPairingTokenExpiresAt <= now) return null;
        var agentToken = GenerateToken();
        machine.AgentToken = agentToken;
        machine.AgentTokenIssuedAt = now;
        // A pairing token is single-use: a successful pair invalidates it (D010).
        machine.AgentPairingToken = null;
        machine.AgentPairingTokenExpiresAt = null;
        await db.SaveChangesAsync(cancellationToken);
        return new AgentPairingResult(machine.Id, agentToken);
    }

    /// <summary>Clears the machine's agent and pairing tokens; validation and pairing fail until a new pairing token is generated.</summary>
    public async Task RevokeAgentAsync(Guid machineId, CancellationToken cancellationToken = default)
    {
        var machine = await db.Machines.SingleOrDefaultAsync(x => x.Id == machineId, cancellationToken)
            ?? throw new InvalidOperationException("The machine no longer exists.");
        machine.AgentToken = null;
        machine.AgentTokenIssuedAt = null;
        machine.AgentPairingToken = null;
        machine.AgentPairingTokenExpiresAt = null;
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Machine-scoped agent token check for the /agents channel (T003 builds on it).</summary>
    public async Task<bool> ValidateAgentTokenAsync(Guid machineId, string? token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        var agentToken = await db.Machines.AsNoTracking()
            .Where(x => x.Id == machineId)
            .Select(x => x.AgentToken)
            .SingleOrDefaultAsync(cancellationToken);
        return Matches(agentToken, token);
    }

    private static bool Matches(string? stored, string presented) =>
        stored is not null && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(stored), Encoding.UTF8.GetBytes(presented));

    private static string GenerateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(AgentTokenBytes);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}

/// <summary>The one-time pair result: the machine's agent id and its freshly issued agent token.</summary>
public sealed record AgentPairingResult(Guid AgentId, string AgentToken);