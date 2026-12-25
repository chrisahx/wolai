using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Wolai.Web.Data;
using Wolai.Web.Data.Models;
using Wolai.Web.Proxy;

namespace Wolai.Web.Components.Pages;

/// <summary>
/// Proxy page logic, extracted verbatim from Proxy.razor (DEC-001): model/backend loading,
/// selection set, wake-settings dictionary and save/delete with validation.
/// </summary>
public partial class Proxy
{
    private List<VirtualModel> _models = [];
    private List<Model> _backends = [];
    private VirtualModel _draft = new();
    private HashSet<Guid> _selected = [];
    private Dictionary<Guid, VirtualModelTarget> _wakeSettings = new();
    private bool _loading = true;
    private bool _loadFailed;
    private bool _editing;
    private bool _isNew;
    private bool _saving;
    private bool _hasError;
    private Guid? _deleteId;
    private string? _message;

    protected override async Task OnInitializedAsync()
    {
        try { await LoadAsync(); }
        catch (Exception)
        {
            _loadFailed = true;
            _hasError = true;
            _message = "Could not load proxy configuration. Please reload the page.";
        }
        finally { _loading = false; }
    }

    private async Task LoadAsync()
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WolaiDbContext>();
        _backends = await db.Models.AsNoTracking()
            .OrderBy(x => x.InferenceProvider.Machine.Name).ThenBy(x => x.Name)
            .Select(x => new Model
            {
                Id = x.Id, Name = x.Name, InferenceProviderId = x.InferenceProviderId,
                InferenceProvider = new InferenceProvider
                {
                    Id = x.InferenceProvider.Id, Name = x.InferenceProvider.Name,
                    Type = x.InferenceProvider.Type, Scheme = x.InferenceProvider.Scheme,
                    Port = x.InferenceProvider.Port,
                    Machine = new Machine { Name = x.InferenceProvider.Machine.Name }
                }
            }).ToListAsync();
        _models = await db.VirtualModels.AsNoTracking().Include(x => x.Targets)
            .OrderBy(x => x.Name).ToListAsync();
        var backends = _backends.ToDictionary(x => x.Id);
        foreach (var target in _models.SelectMany(x => x.Targets))
            target.Model = backends[target.ModelId];
    }

    private void Edit(VirtualModel model)
    {
        _isNew = !_models.Any(x => x.Id == model.Id);
        _draft = new VirtualModel { Id = model.Id, Name = model.Name, Enabled = model.Enabled };
        _selected = model.Targets.Select(x => x.ModelId).ToHashSet();
        _wakeSettings = _backends.ToDictionary(x => x.Id, x => new VirtualModelTarget { ModelId = x.Id });
        foreach (var target in model.Targets)
            _wakeSettings[target.ModelId].CopyWakeSettingsFrom(target);
        _editing = true;
        _deleteId = null;
        _message = null;
    }

    private void Select(Guid id, bool selected)
    {
        if (selected) _selected.Add(id);
        else _selected.Remove(id);
    }

    private void Cancel()
    {
        _editing = false;
        _wakeSettings.Clear();
        _message = null;
    }

    private async Task SaveAsync()
    {
        if (_saving) return;
        _saving = true;
        _hasError = false;
        _message = null;
        try
        {
            _draft.Name = _draft.Name.Trim();
            Validator.ValidateObject(_draft, new ValidationContext(_draft), true);
            if (_selected.Count == 0)
                throw new ValidationException("Select at least one backend target.");

            await using var scope = ScopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WolaiDbContext>();
            if (await db.VirtualModels.AnyAsync(x => x.Id != _draft.Id && x.Name == _draft.Name))
                throw new ValidationException("This virtual model name is already in use.");
            if (await db.Models.CountAsync(x => _selected.Contains(x.Id)) != _selected.Count)
                throw new ValidationException("A selected backend no longer exists. Reload the page.");

            var model = _isNew ? new VirtualModel { Id = _draft.Id } :
                await db.VirtualModels.Include(x => x.Targets).SingleOrDefaultAsync(x => x.Id == _draft.Id)
                ?? throw new ValidationException("This virtual model no longer exists. Reload the page.");
            model.Name = _draft.Name;
            model.Enabled = _draft.Enabled;
            foreach (var target in model.Targets.Where(x => !_selected.Contains(x.ModelId)).ToList())
                db.Remove(target);
            foreach (var id in _selected.Except(model.Targets.Select(x => x.ModelId)))
                model.Targets.Add(new VirtualModelTarget { ModelId = id });
            foreach (var target in model.Targets.Where(x => _selected.Contains(x.ModelId)))
            {
                target.CopyWakeSettingsFrom(_wakeSettings[target.ModelId]);
                Validator.ValidateObject(target, new ValidationContext(target), true);
            }
            if (_isNew) db.VirtualModels.Add(model);
            await db.SaveChangesAsync();
            await Configuration.RefreshAsync();
            await LoadAsync();
            _editing = false;
            _message = "Proxy configuration saved. Changes apply without restarting.";
        }
        catch (ValidationException ex) { _hasError = true; _message = ex.Message; }
        catch (Exception)
        {
            _hasError = true;
            _message = "Could not save or apply proxy configuration. Reload the page and try again.";
        }
        finally { _saving = false; }
    }

    private async Task DeleteAsync(Guid id)
    {
        if (_saving) return;
        _saving = true;
        _hasError = false;
        try
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WolaiDbContext>();
            var model = await db.VirtualModels.FindAsync(id);
            if (model is not null)
            {
                db.VirtualModels.Remove(model);
                await db.SaveChangesAsync();
                await Configuration.RefreshAsync();
            }
            await LoadAsync();
            _deleteId = null;
            _message = "Virtual model deleted.";
        }
        catch (Exception)
        {
            _hasError = true;
            _message = "Could not delete or apply proxy configuration. Reload the page and try again.";
        }
        finally { _saving = false; }
    }
}
