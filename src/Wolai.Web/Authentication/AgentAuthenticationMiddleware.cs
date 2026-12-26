using System.Net.Http.Headers;
using Wolai.Web.Services;

namespace Wolai.Web.Authentication;

/// <summary>
/// Guards the /agents command channel with per-machine bearer tokens: every path under /agents
/// except the anonymous pairing endpoint must present the machine's valid agent token, or the
/// request fails with a JSON 401 — never the dashboard cookie login redirect. Authenticated
/// requests continue with the validated machine (agent) id at <see cref="AgentIdItemKey"/>.
/// </summary>
public sealed class AgentAuthenticationMiddleware(RequestDelegate next)
{
    /// <summary>HttpContext.Items key holding the validated machine (agent) id as a Guid.</summary>
    public const string AgentIdItemKey = "Wolai.Agent.Id";

    public async Task InvokeAsync(HttpContext context, MachineAgentTokenService tokens)
    {
        // Only the /agents channel is guarded; every other route keeps its existing authentication.
        if (!context.Request.Path.StartsWithSegments("/agents", StringComparison.OrdinalIgnoreCase, out var channel))
        {
            await next(context);
            return;
        }
        // The pairing endpoint is the channel's one anonymous route.
        if (channel.Value.Equals("/pair", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }
        if (!await AuthenticateAgentAsync(context, channel, tokens))
        {
            await AgentAuthenticationExtensions.WriteAgentErrorAsync(context, StatusCodes.Status401Unauthorized,
                "Missing or invalid agent credentials.");
            return;
        }
        await next(context);
    }

    private static async Task<bool> AuthenticateAgentAsync(HttpContext context, PathString channel, MachineAgentTokenService tokens)
    {
        var agentId = ParseAgentId(channel.Value);
        var presented = ExtractBearerToken(context.Request.Headers.Authorization);
        if (agentId is null || presented is null
            || !await tokens.ValidateAgentTokenAsync(agentId.Value, presented, context.RequestAborted))
            return false;
        context.Items[AgentIdItemKey] = agentId.Value;
        return true;
    }

    private static Guid? ParseAgentId(string channel)
    {
        // channel is "/{agentId}/..." or "/{agentId}"; take the first segment after the channel root.
        var first = channel.Trim('/').Split('/')[0];
        return Guid.TryParse(first, out var agentId) ? agentId : null;
    }

    // Shared with the command-channel endpoints, which hand the presented token to the
    // machine-scoped service for re-validation.
    internal static string? ExtractBearerToken(string? authorization)
    {
        if (authorization is null) return null;
        return AuthenticationHeaderValue.TryParse(authorization, out var header)
            && string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            ? header.Parameter
            : null;
    }
}