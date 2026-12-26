using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wolai.Web.Data;
using Wolai.Web.Data.Models;

namespace Wolai.Web.Services;

/// <summary>
/// Server side of the poll-based agent command channel (D007/D008): idempotent poweroff
/// enqueue, poll delivery with heartbeat bump and lazy per-machine TTL sweep, and
/// machine-scoped result ack. The bearer token is re-validated machine-scoped on every
/// operation; tokens are never logged and result notes are capped at the column length.
/// </summary>
public sealed class MachineAgentCommandService(
    WolaiDbContext db, IOptions<AgentOptions> options, MachineAgentTokenService tokens, TimeProvider timeProvider)
{
    // ResultNote persists truncated to this length (the entity's MaxLength).
    private const int ResultNoteMaxLength = 500;

    /// <summary>
    /// Queues a poweroff command for the machine. Idempotent per D007: while a
    /// Pending/Delivered poweroff exists it is returned as-is instead of creating a
    /// duplicate; once the command is terminal a new enqueue creates a new command.
    /// </summary>
    public async Task<MachineAgentCommand> TryEnqueuePoweroffAsync(Guid machineId, int? ttlSeconds = null, CancellationToken cancellationToken = default)
    {
        var existing = await db.MachineAgentCommands
            .Where(x => x.MachineId == machineId &&
                (x.Status == MachineAgentCommandStatus.Pending || x.Status == MachineAgentCommandStatus.Delivered))
            .OrderBy(x => x.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (existing is not null) return existing;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var command = new MachineAgentCommand
        {
            MachineId = machineId,
            Type = MachineAgentCommandType.Poweroff,
            Status = MachineAgentCommandStatus.Pending,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddSeconds(ttlSeconds ?? options.Value.CommandTtlSeconds)
        };
        db.MachineAgentCommands.Add(command);
        await db.SaveChangesAsync(cancellationToken);
        return command;
    }

    /// <summary>
    /// Agent poll: validates the machine-scoped bearer token, bumps the persisted heartbeat
    /// (even when the queue is empty), lazily expires this machine's overdue
    /// Pending/Delivered commands and delivers the remaining unexpired Pending commands in
    /// creation order as Delivered. Expired commands are never returned.
    /// </summary>
    public async Task<IReadOnlyList<MachineAgentCommand>> PollAsync(Guid machineId, string? agentToken, CancellationToken cancellationToken = default)
    {
        await ValidateTokenAsync(machineId, agentToken, cancellationToken);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var machine = await db.Machines.SingleAsync(x => x.Id == machineId, cancellationToken);
        // Heartbeat (D006): every successful poll counts, even with an empty queue.
        machine.LastSeenAt = now;

        var commands = await db.MachineAgentCommands
            .Where(x => x.MachineId == machineId)
            .ToListAsync(cancellationToken);
        // Lazy TTL sweep (D008) scoped to the queried machine only.
        SweepExpired(commands, now);

        var delivered = commands
            .Where(x => x.Status == MachineAgentCommandStatus.Pending && x.ExpiresAtUtc > now)
            .OrderBy(x => x.CreatedAtUtc)
            .ToList();
        foreach (var command in delivered)
        {
            command.Status = MachineAgentCommandStatus.Delivered;
            command.DeliveredAtUtc = now;
        }
        await db.SaveChangesAsync(cancellationToken);
        return delivered;
    }

    /// <summary>
    /// Result ack: validates the machine-scoped token, lazily sweeps this machine's overdue
    /// commands and completes the command when it is Pending/Delivered and unexpired.
    /// Re-acking an already-Completed command is a successful no-op (idempotent by command
    /// id, D008); foreign, unknown or expired commands fail. The success flag is part of the
    /// agent contract, but the T001 schema records only the note.
    /// </summary>
    public async Task<AgentCommandAckResult> AckAsync(Guid machineId, string? agentToken, Guid commandId, bool success, string? note = null, CancellationToken cancellationToken = default)
    {
        await ValidateTokenAsync(machineId, agentToken, cancellationToken);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var commands = await db.MachineAgentCommands
            .Where(x => x.MachineId == machineId)
            .ToListAsync(cancellationToken);
        // A command past its TTL is stale, not ackable (D008 sweeps on poll and ack).
        SweepExpired(commands, now);

        var command = commands.FirstOrDefault(x => x.Id == commandId);
        AgentCommandAckResult result;
        if (command is null) result = AgentCommandAckResult.NotFound;
        else if (command.Status == MachineAgentCommandStatus.Expired) result = AgentCommandAckResult.Expired;
        else if (command.Status == MachineAgentCommandStatus.Completed) result = AgentCommandAckResult.AlreadyCompleted;
        else
        {
            command.Status = MachineAgentCommandStatus.Completed;
            command.CompletedAtUtc = now;
            command.ResultNote = note is { Length: > ResultNoteMaxLength } ? note[..ResultNoteMaxLength] : note;
            result = AgentCommandAckResult.Acknowledged;
        }
        // Always save so the lazy sweep persists even when the ack itself fails.
        await db.SaveChangesAsync(cancellationToken);
        return result;
    }

    // The lazy per-machine TTL sweep (D008): non-terminal commands past their expiry become
    // Expired and are never delivered or acked. The caller persists the changes.
    private static void SweepExpired(IReadOnlyList<MachineAgentCommand> commands, DateTime nowUtc)
    {
        foreach (var command in commands.Where(x => IsActive(x.Status) && x.ExpiresAtUtc <= nowUtc))
            command.Status = MachineAgentCommandStatus.Expired;
    }

    // The two non-terminal statuses a poll may deliver and an ack may complete.
    private static bool IsActive(MachineAgentCommandStatus status) =>
        status is MachineAgentCommandStatus.Pending or MachineAgentCommandStatus.Delivered;

    private async Task ValidateTokenAsync(Guid machineId, string? agentToken, CancellationToken cancellationToken)
    {
        if (!await tokens.ValidateAgentTokenAsync(machineId, agentToken, cancellationToken))
            throw new UnauthorizedAccessException("Missing or invalid agent credentials.");
    }
}

/// <summary>Outcome of a result ack: completed, already completed (idempotent no-op), not
/// this agent's command/unknown, or expired before the ack arrived.</summary>
public enum AgentCommandAckResult
{
    Acknowledged,
    AlreadyCompleted,
    NotFound,
    Expired
}