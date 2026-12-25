using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Wolai.Web.Data;
using Wolai.Web.Data.Models;
using Wolai.Web.Proxy;
using Wolai.Web.Services;

namespace Wolai.Web.Components.Pages;

/// <summary>
/// Machines page logic, extracted verbatim from Machines.razor (DEC-001): loads a projection
/// without secrets, edits via JSON deep-clone and saves through ProxyConfiguration.RefreshAsync.
/// </summary>
public partial class Machines
{
    private List<MachineDraft> _machines = [];
    private MachineDraft _newMachine = new();
    private bool _loading = true, _loadFailed, _showForm, _editing, _saving, _hasError, _agentBusy;
    private string? _message;
    // The generated pairing token is the one sanctioned transient secret: held only for the
    // one-time display and cleared on dismiss or navigation; stored tokens never enter this state.
    private string? _pairingToken;
    private Guid _pairingTokenMachineId;

    protected override async Task OnInitializedAsync()
    {
        try { await LoadAsync(); }
        catch { _loadFailed = true; _hasError = true; _message = "Could not load machines. Please reload the page."; }
        finally { _loading = false; }
    }

    private async Task LoadAsync()
    {
        DismissPairingToken();
        await using var scope = ScopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WolaiDbContext>();
        // Project only non-secret fields: stored tokens never enter page/circuit state.
        _machines = await db.Machines.AsNoTracking().OrderBy(x => x.Name).Select(m => new MachineDraft
        {
            Id = m.Id, Name = m.Name, Description = m.Description, IpAddress = m.IpAddress, MacAddress = m.MacAddress,
            IdleTimeoutSeconds = m.IdleTimeoutSeconds,
            HasAgentToken = m.AgentToken != null,
            HealthChecks = m.HealthChecks.Select(c => new HealthCheck { Id = c.Id, Name = c.Name, Type = c.Type, Target = c.Target }).ToList(),
            Providers = m.Providers.Select(p => new ProviderDraft
            {
                Id = p.Id, Name = p.Name, Type = p.Type, Scheme = p.Scheme, Port = p.Port,
                AuthenticationType = p.AuthenticationType, HasToken = p.BearerToken != null,
                HealthCheckPath = p.HealthCheckPath, HealthCheckUseAuthentication = p.HealthCheckUseAuthentication,
                Models = p.Models.Select(model => new ModelDraft { Id = model.Id, Name = model.Name }).ToList()
            }).ToList()
        }).AsSplitQuery().ToListAsync();
    }

    private void ShowForm() { DismissPairingToken(); _newMachine = new(); _editing = false; _showForm = true; _message = null; }
    private void EditMachine(MachineDraft machine)
    {
        DismissPairingToken();
        _newMachine = System.Text.Json.JsonSerializer.Deserialize<MachineDraft>(System.Text.Json.JsonSerializer.Serialize(machine))!;
        _editing = true; _showForm = true; _hasError = false; _message = null;
    }
    private void Cancel() { DismissPairingToken(); _showForm = false; _editing = false; _newMachine = new(); _message = null; }

    private void DismissPairingToken() { _pairingToken = null; _pairingTokenMachineId = Guid.Empty; }

    private async Task GeneratePairingTokenAsync(MachineDraft machine)
    {
        if (_agentBusy) return;
        _agentBusy = true; _hasError = false; _message = null;
        try
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var tokens = scope.ServiceProvider.GetRequiredService<MachineAgentTokenService>();
            _pairingToken = await tokens.GeneratePairingTokenAsync(machine.Id);
            _pairingTokenMachineId = machine.Id;
        }
        catch { _hasError = true; _message = "Could not generate the pairing token. Please try again."; }
        finally { _agentBusy = false; }
    }

    private async Task RevokeAgentAsync(MachineDraft machine)
    {
        if (_agentBusy) return;
        _agentBusy = true; _hasError = false; _message = null; DismissPairingToken();
        try
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var tokens = scope.ServiceProvider.GetRequiredService<MachineAgentTokenService>();
            await tokens.RevokeAgentAsync(machine.Id);
            await LoadAsync();
            _message = "Agent credentials revoked.";
        }
        catch { _hasError = true; _message = "Could not revoke the agent. Please try again."; }
        finally { _agentBusy = false; }
    }

    private async Task SaveAsync()
    {
        if (_saving) return;
        _saving = true; _hasError = false; _message = null;
        try
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WolaiDbContext>();
            var machine = _editing ? await db.Machines.Include(x => x.Providers).ThenInclude(x => x.Models)
                .Include(x => x.HealthChecks).AsSplitQuery().SingleOrDefaultAsync(x => x.Id == _newMachine.Id)
                ?? throw new ValidationException("This machine no longer exists. Reload the page.") : new Machine { Id = _newMachine.Id };
            _newMachine.ApplyTo(machine, db);
            if (!_editing) db.Machines.Add(machine);
            await db.SaveChangesAsync();
            // Forget replacement tokens even if applying the proxy configuration subsequently fails.
            foreach (var provider in _newMachine.Providers) provider.NewToken = null;
            if (scope.ServiceProvider.GetService<ProxyConfiguration>() is { } proxy) await proxy.RefreshAsync();
            await LoadAsync();
            Cancel(); _message = "Machine saved.";
        }
        catch (ValidationException ex) { _hasError = true; _message = ex.Message; }
        catch (DbUpdateException) { _hasError = true; _message = "Could not save. Remove proxy mappings on /proxy before removing a referenced model or its provider."; }
        catch { _hasError = true; _message = "Could not save or apply configuration. Reload the page before trying again."; }
        finally { _saving = false; }
    }
}
