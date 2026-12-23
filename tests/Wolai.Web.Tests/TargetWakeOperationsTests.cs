using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Wolai.Web.Proxy;

namespace Wolai.Web.Tests;

public sealed class TargetWakeOperationsTests
{
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(204, true)]
    [InlineData(302, false)]
    [InlineData(503, false)]
    public async Task ReadinessUsesConfiguredEndpointAndProviderTokenAndRequires2xx(int status, bool expected)
    {
        using var root = new ServiceCollection().BuildServiceProvider();
        var target = TargetWakeCoordinatorTests.Target();
        target = new WakeTarget
        {
            VirtualModelId = target.VirtualModelId, ModelId = target.ModelId, MachineId = target.MachineId,
            ProviderId = target.ProviderId, ProviderRevision = target.ProviderRevision,
            Policy = target.Policy, HealthUri = target.HealthUri, HealthToken = "provider-token"
        };
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(target.HealthUri, request.RequestUri);
            Assert.Equal("Bearer provider-token", request.Headers.Authorization!.ToString());
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
        }));
        var operations = new TargetWakeOperations(client, root.GetRequiredService<IServiceScopeFactory>());
        Assert.Equal(expected, await operations.IsReadyAsync(target, default));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task AuthenticationFailuresAreErrorsRatherThanReasonsToWake(int status)
    {
        using var root = new ServiceCollection().BuildServiceProvider();
        using var client = new HttpClient(new Handler((request, _) =>
        {
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
        }));
        var operations = new TargetWakeOperations(client, root.GetRequiredService<IServiceScopeFactory>());
        var error = await Assert.ThrowsAsync<WakeWaitException>(() => operations.IsReadyAsync(TargetWakeCoordinatorTests.Target(), default));
        Assert.Contains("not authorized", error.Message);
    }
}
