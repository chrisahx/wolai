namespace Wolai.Web.Components.Layout;

/// <summary>
/// Application shell: top navigation, account area and sign-out antiforgery token,
/// plus the Blazor error UI host. Markup lives in MainLayout.razor (DEC-001).
/// </summary>
public partial class MainLayout
{
    private string _username = "";
    private string _logoutToken = "";

    protected override async Task OnInitializedAsync()
    {
        var state = await AuthenticationStateProvider.GetAuthenticationStateAsync();
        _username = state.User.Identity?.Name ?? "";
        // Issue the sign-out antiforgery token while the request is still rendering (static SSR);
        // once the interactive circuit takes over, the token from this render stays in the page.
        var context = HttpContextAccessor.HttpContext;
        if (context is not null && !context.Response.HasStarted)
            _logoutToken = Antiforgery.GetAndStoreTokens(context).RequestToken ?? "";
    }
}
