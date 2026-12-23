using System.Net.Http.Json;
using System.Text.Json;

namespace Wolai.Web.Services;

public sealed class LlmHealthService(HttpClient client)
{
    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var health = await client.GetFromJsonAsync<HealthResponse>("/health", cancellationToken);
            return health is { Status: "ok", Loaded: true };
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // HTTP timeout, rather than the component being disposed.
            return false;
        }
    }

    private sealed record HealthResponse(string? Status, bool Loaded);
}
