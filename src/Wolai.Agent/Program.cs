using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Wolai.Agent;

// Wolai.Agent: the on-machine poll/execute/ack agent (issue #3). Configuration comes from
// appsettings.json plus environment overrides (Agent__ServerUrl, Agent__PairingToken, ...);
// SIGTERM/SIGINT shut the poll loop down gracefully through a single cancellation source.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection("Agent"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp =>
    new AgentTokenStore(sp.GetRequiredService<IOptions<AgentOptions>>().Value.TokenFilePath));
builder.Services.AddSingleton<IProcessRunner, SystemProcessRunner>();
builder.Services.AddSingleton(sp =>
{
    var options = sp.GetRequiredService<IOptions<AgentOptions>>().Value;
    var client = new HttpClient(AgentHttpClientFactory.CreateHandler(options))
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    // The worker gates every call behind its ServerUrl validation; only attach a valid base
    // address so an invalid configuration fails with the worker's clear error, not a Uri throw.
    if (Uri.TryCreate(options.ServerUrl, UriKind.Absolute, out var baseUri) && baseUri.Scheme == Uri.UriSchemeHttps)
        client.BaseAddress = baseUri;
    return new AgentApiClient(client);
});
builder.Services.AddSingleton<AgentWorker>();

using var host = builder.Build();
using var cancellationTokenSource = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) =>
{
    args.Cancel = true;
    cancellationTokenSource.Cancel();
};
// SIGINT arrives via Console.CancelKeyPress above; SIGTERM needs a POSIX registration.
// Cancel = true suppresses the signal's default terminate action so the poll loop shuts
// down gracefully. The registration is intentionally not disposed: it lives for the
// process lifetime.
if (!OperatingSystem.IsWindows())
    PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
    {
        context.Cancel = true;
        cancellationTokenSource.Cancel();
    });

return await host.Services.GetRequiredService<AgentWorker>().RunAsync(cancellationTokenSource.Token);