using System.Diagnostics;
using Microsoft.AspNetCore.Components;

namespace Wolai.Web.Components.Pages;

/// <summary>
/// Error page logic, extracted verbatim from Error.razor (DEC-001): persistent Request ID
/// from the current Activity or the HttpContext trace identifier.
/// </summary>
public partial class Error
{
    [CascadingParameter]
    private HttpContext? HttpContext { get; set; }

    [PersistentState]
    public string? RequestId { get; set; }

    private bool ShowRequestId => !string.IsNullOrEmpty(RequestId);

    protected override void OnInitialized()
    {
        RequestId ??= Activity.Current?.Id ?? HttpContext?.TraceIdentifier;
    }
}
