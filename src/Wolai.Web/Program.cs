using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Wolai.Web.Components;
using Wolai.Web.Data;
using Wolai.Web.Proxy;
using Wolai.Web.Services;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddNpgsqlDbContext<WolaiDbContext>("wolai");
builder.Services.AddDataProtection()
    .SetApplicationName("Wolai")
    .PersistKeysToFileSystem(new DirectoryInfo(
        builder.Configuration["DataProtection:KeyRingPath"]
        ?? Path.Combine(builder.Environment.ContentRootPath, ".keys")));
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

// Add services to the container.
builder.Services.Configure<UnifiOptions>(builder.Configuration.GetSection("Unifi"));
builder.Services.AddScoped<IUnifiWakeService, UnifiWakeService>();
builder.Services.AddScoped<MachineWakeService>();
builder.Services.AddOptions<MachineHealthOptions>()
    .BindConfiguration("MachineHealth")
    .ValidateDataAnnotations()
    .Validate(options => options.StaleAfterSeconds >= options.IntervalSeconds,
        "MachineHealth:StaleAfterSeconds must be at least IntervalSeconds.")
    .ValidateOnStart();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<MachineHealthState>();
builder.Services.AddHostedService<MachineHealthWorker>();
#pragma warning disable EXTEXP0001 // Opt this polling client out of Aspire's default retries.
builder.Services.AddHttpClient<LlmHealthService>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration[
        "ReverseProxy:Clusters:llm:Destinations:backend:Address"]
        ?? "http://172.16.3.100:8080/");
    client.Timeout = TimeSpan.FromSeconds(5);
}).RemoveAllResilienceHandlers();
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

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
// Keep backend API errors intact instead of replacing them with a Blazor page.
app.UseWhen(context => !context.Request.Path.StartsWithSegments("/v1"), branch =>
{
    branch.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
});
app.UseHttpsRedirection();
app.UseAntiforgery();

app.MapReverseProxy(proxyPipeline =>
{
    proxyPipeline.UseMiddleware<ModelAliasMiddleware>();
    proxyPipeline.UseSessionAffinity();
    proxyPipeline.UseLoadBalancing();
    proxyPipeline.UsePassiveHealthChecks();
});
app.MapDefaultEndpoints();
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

await app.RunAsync();
