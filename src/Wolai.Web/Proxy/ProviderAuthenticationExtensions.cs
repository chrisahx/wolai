using System.Net.Http.Headers;
using Yarp.ReverseProxy.Transforms;

namespace Wolai.Web.Proxy;

public static class ProviderAuthenticationExtensions
{
    public static IReverseProxyBuilder AddProviderAuthentication(this IReverseProxyBuilder builder) =>
        builder.AddTransforms(context => context.AddRequestTransform(transform =>
        {
            // Client authentication belongs to Wolai, never to the selected backend.
            transform.ProxyRequest.Headers.Remove("Authorization");
            if (transform.HttpContext.Items.TryGetValue(ModelRoutingMiddleware.SelectedTokenKey, out var value)
                && value is string token)
                transform.ProxyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return ValueTask.CompletedTask;
        }));
}
