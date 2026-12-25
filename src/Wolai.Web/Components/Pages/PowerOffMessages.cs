using Wolai.Web.Data.Models;

namespace Wolai.Web.Components.Pages;

/// <summary>
/// User-facing outcome of a dashboard power-off enqueue (T004). Messages are fixed strings —
/// exception details never reach the page — and <see cref="IsError"/> selects the message role
/// (alert vs status), matching the existing per-machine Wake message convention.
/// </summary>
public sealed record PowerOffMessage(string Text, bool IsError);

public static class PowerOffMessages
{
    /// <summary>
    /// Maps a successfully enqueued command to its message. T003 review carry-forward: an
    /// idempotent enqueue can return an existing Pending command already past its TTL — it will
    /// never be delivered (the lazy sweep expires it on the machine's next poll), so it is
    /// reported as expired instead of queued.
    /// </summary>
    public static PowerOffMessage ForEnqueuedCommand(MachineAgentCommand command, DateTimeOffset nowUtc) =>
        command.ExpiresAtUtc <= nowUtc.UtcDateTime
            ? new PowerOffMessage(
                "The queued power off command has already expired and will not be delivered. Queue it again after the machine's agent polls.",
                IsError: true)
            : new PowerOffMessage(
                "Power off queued. The machine will power off when its agent picks up the command.",
                IsError: false);

    /// <summary>
    /// Maps an enqueue failure to a fixed safe message. The exception is only type-inspected:
    /// its details never enter user-visible text.
    /// </summary>
    public static PowerOffMessage ForFailure(Exception error) => error switch
    {
        // MachinePowerService signals a removed machine with this exception (service contract).
        InvalidOperationException => new PowerOffMessage("The machine no longer exists.", IsError: true),
        _ => new PowerOffMessage("Could not queue the power off command. Try again.", IsError: true)
    };
}
