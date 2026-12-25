using System.Text.Json;
using System.Text.Json.Nodes;
using Yarp.ReverseProxy;

namespace Wolai.Web.Proxy;

public sealed class ModelRoutingMiddleware(RequestDelegate next)
{
    internal static readonly object BodyKey = new();
    internal static readonly object CredentialsKey = new();
    internal static readonly object SelectedTokenKey = new();
    internal static readonly object WakeTargetsKey = new();
    internal const int MaxBodyBytes = 1024 * 1024;

    public async Task InvokeAsync(HttpContext context, ProxyConfiguration configuration, IProxyStateLookup proxyState)
    {
        var request = context.Request;
        var clusters = configuration.GetConfig().Clusters
            .Where(x => x.Metadata?.ContainsKey(ProxyConfiguration.PublicName) == true).ToArray();

        if (HttpMethods.IsGet(request.Method) && request.Path == "/v1/models")
        {
            await context.Response.WriteAsJsonAsync(new
            {
                @object = "list",
                data = clusters.OrderBy(x => x.Metadata![ProxyConfiguration.PublicName], StringComparer.Ordinal)
                    .Select(x => new { id = x.Metadata![ProxyConfiguration.PublicName], @object = "model", created = 0, owned_by = "wolai" })
            }, context.RequestAborted);
            return;
        }

        if (!HttpMethods.IsPost(request.Method) || !request.HasJsonContentType()
            || request.Headers.ContainsKey("Content-Encoding"))
        {
            await ErrorAsync(context, 400, "Use a JSON POST request with a virtual model name. Compressed and multipart bodies are not supported.");
            return;
        }

        if (request.ContentLength > MaxBodyBytes)
        {
            await ErrorAsync(context, 413, "Proxy request bodies must not exceed 1 MiB.");
            return;
        }
        request.EnableBuffering(bufferThreshold: 64 * 1024, bufferLimit: MaxBodyBytes);
        JsonNode? body;
        try
        {
            body = await JsonNode.ParseAsync(request.Body, cancellationToken: context.RequestAborted);
        }
        catch (IOException) when (!context.RequestAborted.IsCancellationRequested)
        {
            await ErrorAsync(context, 413, "The request body could not be buffered within the 1 MiB limit.");
            return;
        }
        catch (JsonException)
        {
            await ErrorAsync(context, 400, "The request body must be valid JSON.");
            return;
        }
        finally
        {
            request.Body.Position = 0;
        }

        if (body is not JsonObject json || json["model"] is not JsonValue value
            || !value.TryGetValue<string>(out var name) || string.IsNullOrWhiteSpace(name))
        {
            await ErrorAsync(context, 400, "A string 'model' field is required.");
            return;
        }

        var clusterConfig = clusters.FirstOrDefault(x =>
            string.Equals(x.Metadata![ProxyConfiguration.PublicName], name, StringComparison.Ordinal));
        if (clusterConfig is null)
        {
            await ErrorAsync(context, 404, $"Unknown or disabled virtual model '{name}'. Configure models on /proxy.");
            return;
        }

        if (!proxyState.TryGetCluster(clusterConfig.ClusterId, out var cluster)
            || !ReferenceEquals(cluster.Model.Config, clusterConfig))
        {
            await ErrorAsync(context, 503, "The virtual model configuration is updating. Please try again.");
            return;
        }

        context.ReassignProxyRequest(cluster);
        if (context.GetReverseProxyFeature().AvailableDestinations.Count == 0)
        {
            await ErrorAsync(context, 503, "No backend targets are available for this virtual model.");
            return;
        }

        context.Items[CredentialsKey] = configuration.CredentialsFor(clusterConfig);
        context.Items[WakeTargetsKey] = configuration.WakeTargetsFor(clusterConfig);
        context.Items[BodyKey] = json;
        await next(context);
        // Keep backend API errors unchanged; only replace local transport errors.
        if (!context.Response.HasStarted && context.GetForwarderErrorFeature() is not null)
        {
            context.Response.Clear();
            await ErrorAsync(context, 503, "The selected backend is unavailable. Please try again.");
        }
    }

    internal static Task ErrorAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new
        {
            error = new { message, type = "proxy_error", code = status.ToString() }
        }, context.RequestAborted);
    }
}

// Runs after YARP load balancing so the body always uses the selected backend's model.
public sealed class BackendModelMiddleware(RequestDelegate next, MachineActivityTracker activity)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var destinations = context.GetReverseProxyFeature().AvailableDestinations;
        if (destinations.Count != 1)
        {
            await ModelRoutingMiddleware.ErrorAsync(context, 503, "No backend target is available.");
            return;
        }

        var targets = (IReadOnlyDictionary<string, WakeTarget>)context.Items[ModelRoutingMiddleware.WakeTargetsKey]!;
        if (!targets.TryGetValue(destinations[0].DestinationId, out var target))
        {
            await ModelRoutingMiddleware.ErrorAsync(context, 503, "The virtual model configuration is updating. Please try again.");
            return;
        }
        if (target.Policy.Enabled)
        {
            try
            {
                await context.RequestServices.GetRequiredService<TargetWakeCoordinator>().WaitAsync(target, context.RequestAborted);
            }
            catch (WakeWaitException ex)
            {
                context.Response.Headers.RetryAfter = target.Policy.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await ModelRoutingMiddleware.ErrorAsync(context, 503, ex.Message);
                return;
            }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                await ModelRoutingMiddleware.ErrorAsync(context, 503, "The proxy is shutting down. Please try again.");
                return;
            }
        }

        var credentials = (IReadOnlyDictionary<string, string?>)context.Items[ModelRoutingMiddleware.CredentialsKey]!;
        context.Items[ModelRoutingMiddleware.SelectedTokenKey] = credentials[destinations[0].DestinationId];
        var body = (JsonObject)context.Items[ModelRoutingMiddleware.BodyKey]!;
        body["model"] = destinations[0].Model.Config.Metadata![ProxyConfiguration.BackendModel];
        await using var rewritten = new MemoryStream();
        await JsonSerializer.SerializeAsync(rewritten, body, cancellationToken: context.RequestAborted);
        rewritten.Position = 0;

        var request = context.Request;
        var originalBody = request.Body;
        var originalLength = request.ContentLength;
        var originalTransferEncoding = request.Headers.TransferEncoding;
        request.Body = rewritten;
        request.Headers.Remove("Transfer-Encoding");
        request.ContentLength = rewritten.Length;
        // Counting-only activity telemetry for the idle power-off worker; the machine is
        // resolved here and Begin/End stay balanced, so proxy behavior is unchanged.
        activity.Begin(target.MachineId);
        try
        {
            await next(context);
        }
        finally
        {
            activity.End(target.MachineId);
            request.Body = originalBody;
            request.ContentLength = originalLength;
            if (originalTransferEncoding.Count > 0)
                request.Headers.TransferEncoding = originalTransferEncoding;
        }
    }
}
