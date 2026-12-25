using System.ComponentModel.DataAnnotations;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Wolai.Web.Data;
using Wolai.Web.Data.Models;

namespace Wolai.Web.Components.Pages;

/// <summary>
/// UniFi credentials logic: load-on-init (the saved password is never placed in the form),
/// the save flow with its validation/error handling and the nested CredentialsForm model.
/// Markup lives in Credentials.razor (DEC-001); this logic moved verbatim from the previous
/// @code block in T002.
/// </summary>
public partial class Credentials
{
    private readonly CredentialsForm _form = new();
    private bool _loading = true;
    private bool _loadFailed;
    private bool _saving;
    private bool _hasCredentials;
    private bool _hasError;
    private string? _message;

    protected override async Task OnInitializedAsync()
    {
        try
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WolaiDbContext>();
            var credentials = await db.UnifiCredentials.AsNoTracking().SingleOrDefaultAsync();
            if (credentials is not null)
            {
                _hasCredentials = true;
                _form.Name = credentials.Name;
                _form.Description = credentials.Description;
                _form.Username = credentials.Username;
                _form.Gateway = credentials.Gateway;
                // The saved password is never placed in the form or rendered HTML.
            }
        }
        catch (Exception)
        {
            _loadFailed = true;
            _hasError = true;
            _message = "Could not load credentials. Please reload the page.";
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task SaveAsync()
    {
        if (_saving)
            return;
        _saving = true;
        _message = null;
        _hasError = false;
        try
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WolaiDbContext>();
            var credentials = await db.UnifiCredentials.SingleOrDefaultAsync();
            if (credentials is null)
            {
                if (string.IsNullOrWhiteSpace(_form.Password))
                {
                    _hasError = true;
                    _message = "Enter a password when creating credentials.";
                    return;
                }
                credentials = new UnifiCredentials();
                db.UnifiCredentials.Add(credentials);
            }
            credentials.Name = _form.Name;
            credentials.Description = _form.Description;
            credentials.Username = _form.Username;
            credentials.Gateway = _form.Gateway;
            if (!string.IsNullOrWhiteSpace(_form.Password))
                credentials.Password = _form.Password;

            await db.SaveChangesAsync();
            _form.Password = "";
            _hasCredentials = true;
            _message = "Credentials saved.";
        }
        catch (ValidationException ex)
        {
            _hasError = true;
            _message = ex.Message;
        }
        catch (Exception)
        {
            // Database exceptions may include parameter values; do not log secrets.
            _hasError = true;
            _message = "Could not save credentials. Please reload and try again.";
        }
        finally
        {
            _saving = false;
        }
    }

    private sealed class CredentialsForm : IValidatableObject
    {
        [Required, MaxLength(200)]
        public string Name { get; set; } = "";

        [MaxLength(2000)]
        public string? Description { get; set; }

        [Required]
        public string Username { get; set; } = "";

        public string Password { get; set; } = "";

        [Required, MaxLength(45)]
        public string Gateway { get; set; } = "";

        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
        {
            if (!IPAddress.TryParse(Gateway, out _))
                yield return new ValidationResult("Gateway must be an IP address.", [nameof(Gateway)]);
        }
    }
}