using Microsoft.EntityFrameworkCore;
using Wolai.Web.Data;
using Wolai.Web.Data.Models;

namespace Wolai.Web.Services;

/// <summary>
/// Dashboard- and worker-facing power-off enqueue (D007 idempotent), mirroring
/// MachineWakeService: throws when the machine is gone and returns the queued command for
/// caller messaging.
/// </summary>
public sealed class MachinePowerService(WolaiDbContext db, MachineAgentCommandService commands)
{
    public async Task<MachineAgentCommand> PowerOffAsync(Guid machineId, CancellationToken cancellationToken = default)
    {
        _ = await db.Machines.AsNoTracking().SingleOrDefaultAsync(x => x.Id == machineId, cancellationToken)
            ?? throw new InvalidOperationException("The machine no longer exists.");
        return await commands.TryEnqueuePoweroffAsync(machineId, cancellationToken: cancellationToken);
    }
}