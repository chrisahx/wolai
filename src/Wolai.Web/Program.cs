using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Wolai.Web.Authentication;
using Wolai.Web.Components;
using Wolai.Web.Data;
using Wolai.Web.Proxy;
using Wolai.Web.Services;
using Yarp.ReverseProxy.Configuration;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddNpgsqlDbContext<WolaiDbContext>("wolai");
builder.Services.AddDataProtection()
    .SetApplicationName("Wolai")
    .PersistKeysToFileSystem(new DirectoryInfo(
        builder.Configuration["DataProtection:KeyRingPath"]
        ?? Path.Combine(builder.Environment.ContentRootPath, ".keys")));
builder.Services.AddSingleton<ProxyConfiguration>();
builder.Services.AddSingleton<IProxyConfigProvider>(services => services.GetRequiredService<ProxyConfiguration>());
builder.Services.AddReverseProxy().AddProviderAuthentication();
builder.Services.AddDashboardAuthentication(builder.Configuration);
// Trust X-Forwarded-For/-Proto from local reverse proxies only (Pangolin, the Aspire dcp proxy).
// The app is bound to loopback, so every legitimate proxy connects from loopback and external
// clients cannot spoof the scheme. A spoofed https header would at worst mark the session cookie
// Secure, which browsers drop over HTTP, so the failure mode stays fail-closed.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownProxies.Add(System.Net.IPAddress.Loopback);
    options.KnownProxies.Add(System.Net.IPAddress.IPv6Loopback);
});

// Add services to the container.
builder.Services.Configure<UnifiOptions>(builder.Configuration.GetSection("Unifi"));
builder.Services.AddScoped<IUnifiWakeService, UnifiWakeService>();
builder.Services.AddScoped<MachineWakeService>();
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection("Agent"));
builder.Services.AddScoped<MachineAgentTokenService>();
builder.Services.AddScoped<MachineAgentCommandService>();
builder.Services.AddScoped<MachinePowerService>();
builder.Services.AddOptions<MachineHealthOptions>()
    .BindConfiguration("MachineHealth")
    .ValidateDataAnnotations()
    .Validate(options => options.StaleAfterSeconds >= options.IntervalSeconds,
        "MachineHealth:StaleAfterSeconds must be at least IntervalSeconds.")
    .ValidateOnStart();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TargetWakeCoordinator>();
#pragma warning disable EXTEXP0001
builder.Services.AddHttpClient<ITargetWakeOperations, TargetWakeOperations>(client =>
{
    client.Timeout = Timeout.InfiniteTimeSpan; // Each readiness probe owns its configured timeout.
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
    UseCookies = false
}).RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
builder.Services.AddSingleton<MachineActivityTracker>();
builder.Services.AddSingleton<MachineHealthState>();
builder.Services.AddHostedService<MachineHealthWorker>();
builder.Services.AddOptions<IdlePowerOffOptions>()
    .BindConfiguration("IdlePowerOff")
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddHostedService<IdleShutdownWorker>();
#pragma warning disable EXTEXP0001 // Opt this polling client out of Aspire's default retries.
// The background worker shares these checks across all dashboards, without retries or redirects.
builder.Services.AddHttpClient<MachineHealthService>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
    UseCookies = false
}).RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<WolaiDbContext>();
    await dbContext.Database.MigrateAsync();
}
await app.Services.GetRequiredService<ProxyConfiguration>().RefreshAsync();

// Configure the HTTP request pipeline.
// First so HSTS, HTTPS redirection and the cookie Secure policy all see the real scheme.
app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
// Keep backend API errors and the agent channel's JSON responses intact instead of replacing
// them with a Blazor page (a re-executed /agents 401 would surface as a cookie-login redirect).
app.UseWhen(context => !context.Request.Path.StartsWithSegments("/v1")
    && !context.Request.Path.StartsWithSegments("/agents"), branch =>
{
    branch.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
});
app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
// Guard the /agents command channel with per-machine bearer tokens (JSON 401, never a login redirect).
app.UseMiddleware<AgentAuthenticationMiddleware>();

app.MapReverseProxy(proxyPipeline =>
{
    proxyPipeline.UseMiddleware<ModelRoutingMiddleware>();
    proxyPipeline.UseLoadBalancing();
    proxyPipeline.UseMiddleware<BackendModelMiddleware>();
});
app.MapDashboardAuthEndpoints();
app.MapAgentPairEndpoint();
app.MapAgentCommandEndpoints();
app.MapDefaultEndpoints();
app.MapStaticAssets();
// Default-deny: every Blazor page requires a dashboard session; /v1, health and static assets stay anonymous.
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .RequireAuthorization();

await app.RunAsync();
