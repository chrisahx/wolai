using System.ComponentModel.DataAnnotations;
using Wolai.Web.Data;
using Wolai.Web.Data.Models;

namespace Wolai.Web.Components.Pages;

// Editing DTOs deliberately contain no saved token. NewToken is input-only.
public sealed class ModelDraft
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
}

public sealed class ProviderDraft
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Scheme { get; set; } = "http";
    public int Port { get; set; } = 8080;
    public ProviderAuthenticationType AuthenticationType { get; set; }
    public bool HasToken { get; set; }
    public string? NewToken { get; set; }
    public string? HealthCheckPath { get; set; }
    public bool HealthCheckUseAuthentication { get; set; } = true;
    public List<ModelDraft> Models { get; set; } = [];
}

public sealed class MachineDraft
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string IpAddress { get; set; } = "";
    public string MacAddress { get; set; } = "";
    // Null disables idle power-off for the machine; the entity's Range validation rejects non-positive values.
    public int? IdleTimeoutSeconds { get; set; }
    // Configured-state projection only; stored agent tokens never enter the draft.
    public bool HasAgentToken { get; set; }
    public List<ProviderDraft> Providers { get; set; } = [];
    public List<HealthCheck> HealthChecks { get; set; } = [];

    public void ApplyTo(Machine machine, WolaiDbContext db)
    {
        machine.Name = Name; machine.Description = Description;
        machine.IpAddress = IpAddress; machine.MacAddress = MacAddress;
        machine.IdleTimeoutSeconds = IdleTimeoutSeconds;
        Validator.ValidateObject(machine, new ValidationContext(machine), true);
        foreach (var removed in machine.Providers.Where(p => Providers.All(d => d.Id != p.Id)).ToList())
        {
            machine.Providers.Remove(removed); db.Remove(removed);
        }
        foreach (var draft in Providers)
        {
            var provider = machine.Providers.SingleOrDefault(p => p.Id == draft.Id);
            if (provider is null)
            {
                provider = new InferenceProvider { Id = draft.Id, Machine = machine, MachineId = machine.Id };
                machine.Providers.Add(provider);
                db.Entry(provider).State = Microsoft.EntityFrameworkCore.EntityState.Added;
            }
            provider.Name = draft.Name; provider.Type = draft.Type;
            provider.Scheme = draft.Scheme; provider.Port = draft.Port;
            provider.AuthenticationType = draft.AuthenticationType;
            provider.BearerToken = draft.AuthenticationType == ProviderAuthenticationType.None ? null :
                string.IsNullOrEmpty(draft.NewToken) ? provider.BearerToken : draft.NewToken;
            provider.HealthCheckPath = string.IsNullOrWhiteSpace(draft.HealthCheckPath) ? null : draft.HealthCheckPath;
            provider.HealthCheckUseAuthentication = draft.HealthCheckUseAuthentication;
            Validator.ValidateObject(provider, new ValidationContext(provider), true);
            foreach (var removed in provider.Models.Where(m => draft.Models.All(d => d.Id != m.Id)).ToList())
            {
                provider.Models.Remove(removed); db.Remove(removed);
            }
            foreach (var modelDraft in draft.Models)
            {
                var model = provider.Models.SingleOrDefault(m => m.Id == modelDraft.Id);
                if (model is null)
                {
                    model = new Model { Id = modelDraft.Id, InferenceProvider = provider, InferenceProviderId = provider.Id };
                    provider.Models.Add(model);
                    db.Entry(model).State = Microsoft.EntityFrameworkCore.EntityState.Added;
                }
                model.Name = modelDraft.Name;
                Validator.ValidateObject(model, new ValidationContext(model), true);
            }
        }
        foreach (var removed in machine.HealthChecks.Where(c => HealthChecks.All(d => d.Id != c.Id)).ToList())
        {
            machine.HealthChecks.Remove(removed); db.Remove(removed);
        }
        foreach (var draft in HealthChecks)
        {
            var check = machine.HealthChecks.SingleOrDefault(c => c.Id == draft.Id);
            if (check is null)
            {
                check = new HealthCheck { Id = draft.Id, MachineId = machine.Id, Machine = machine };
                machine.HealthChecks.Add(check);
                db.Entry(check).State = Microsoft.EntityFrameworkCore.EntityState.Added;
            }
            check.Name = draft.Name; check.Type = draft.Type; check.Target = draft.Target;
            Validator.ValidateObject(check, new ValidationContext(check), true);
        }
    }
}
