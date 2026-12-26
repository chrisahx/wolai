using System.Text.Json;
using Wolai.Web.Services;

namespace Wolai.Web.Authentication;

/// <summary>
/// Maps the agent channel's anonymous pairing endpoint and the shared JSON error shape used by
/// the channel and its authentication middleware.
/// </summary>
public static class AgentAuthenticationExtensions
{
    public const string PairPath = "/agents/pair";

    public static IEndpointRouteBuilder MapAgentPairEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(PairPath, async (HttpContext context, MachineAgentTokenService tokens) =>
        {
            PairRequest? request;
            try
            {
                request = await context.Request.ReadFromJsonAsync<PairRequest>(cancellationToken: context.RequestAborted);
            }
            catch (JsonException)
            {
                // A malformed body is an invalid pairing attempt and gets the same generic failure.
                request = null;
            }
            var result = await tokens.PairAsync(request?.PairingToken, context.RequestAborted);
            if (result is null)
            {
                await WriteAgentErrorAsync(context, StatusCodes.Status401Unauthorized,
                    "Invalid, expired or already-used pairing token.");
                return;
            }
            await context.Response.WriteAsJsonAsync(
                new { agentId = result.AgentId, agentToken = result.AgentToken }, context.RequestAborted);
        });
        return endpoints;
    }

    internal static Task WriteAgentErrorAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(new { error = message }, context.RequestAborted);
    }

    private sealed record PairRequest(string? PairingToken);
}