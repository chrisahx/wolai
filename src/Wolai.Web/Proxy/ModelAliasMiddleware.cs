using System.Text.Json;
using System.Text.Json.Nodes;

namespace Wolai.Web.Proxy;

public sealed class ModelAliasMiddleware(RequestDelegate next, IConfiguration configuration)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!HttpMethods.IsPost(request.Method) || !request.HasJsonContentType()
            || request.Headers.ContainsKey("Content-Encoding"))
        {
            await next(context);
            return;
        }

        // Buffer only the request; backend responses (including SSE) remain streamed.
        request.EnableBuffering();
        JsonNode? body;
        try
        {
            body = await JsonNode.ParseAsync(request.Body, cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            // Let the backend handle malformed JSON as it normally would.
            request.Body.Position = 0;
            await next(context);
            return;
        }

        request.Body.Position = 0;
        if (body is not JsonObject json || json["model"] is not JsonValue modelValue
            || !modelValue.TryGetValue<string>(out var model)
            || configuration.GetSection("ModelAliases").GetChildren()
                .FirstOrDefault(alias => string.Equals(alias.Key, model, StringComparison.Ordinal))?.Value
                is not { Length: > 0 } backendModel)
        {
            await next(context);
            return;
        }

        json["model"] = backendModel;
        await using var rewrittenBody = new MemoryStream();
        await JsonSerializer.SerializeAsync(rewrittenBody, json, cancellationToken: context.RequestAborted);
        rewrittenBody.Position = 0;

        var originalBody = request.Body;
        var originalLength = request.ContentLength;
        var originalTransferEncoding = request.Headers.TransferEncoding;
        request.Body = rewrittenBody;
        request.Headers.Remove("Transfer-Encoding");
        request.ContentLength = rewrittenBody.Length;
        try
        {
            await next(context);
        }
        finally
        {
            request.Body = originalBody;
            request.ContentLength = originalLength;
            if (originalTransferEncoding.Count > 0)
            {
                request.Headers.TransferEncoding = originalTransferEncoding;
            }
        }
    }
}
