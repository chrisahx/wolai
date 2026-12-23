using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wolai.Web.Data;

namespace Wolai.Web.Services;

public sealed class MachineWakeService(IServiceScopeFactory scopeFactory, IOptions<UnifiOptions> options)
{
    public async Task WakeAsync(Guid machineId, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WolaiDbContext>();
        var machine = await db.Machines.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == machineId, cancellationToken)
            ?? throw new InvalidOperationException("The machine no longer exists.");
        var credentials = await db.UnifiCredentials.AsNoTracking().SingleOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException("Configure UniFi credentials before waking a machine.");

        // Each request owns its gateway session; no cookies or credentials are shared.
        using var wake = new UnifiWakeService(Options.Create(new UnifiOptions
        {
            BaseUrl = new UriBuilder(Uri.UriSchemeHttps, credentials.Gateway).Uri.AbsoluteUri,
            Site = options.Value.Site,
            AllowUntrustedCertificate = options.Value.AllowUntrustedCertificate
        }));
        await wake.WakeAsync(machine.MacAddress, credentials.Username, credentials.Password, cancellationToken);
    }
}
