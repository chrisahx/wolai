using System.Text.Json;
using Wolai.Web.Data.Models;
using Wolai.Web.Services;

namespace Wolai.Web.Authentication;

/// <summary>
/// The agent command channel's guarded routes (T003): poll for delivered commands and ack
/// results. Both routes sit behind <see cref="AgentAuthenticationMiddleware"/>, so the route's
/// agent id must still match the authenticated agent id (scope invariant) and the service
/// re-validates the presented bearer token machine-scoped. Errors stay JSON — never a
/// cookie-login redirect or HTML body.
/// </summary>
public static class AgentCommandEndpoints
{
    public static IEndpointRouteBuilder MapAgentCommandEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/agents/{agentId:guid}/commands", async (HttpContext context, Guid agentId,
            MachineAgentCommandService commands, CancellationToken cancellationToken) =>
        {
            if (!MatchesAuthenticatedAgent(context, agentId))
            {
                await WriteUnauthorizedAsync(context);
                return;
            }
            IReadOnlyList<MachineAgentCommand> delivered;
            try
            {
                delivered = await commands.PollAsync(agentId,
                    AgentAuthenticationMiddleware.ExtractBearerToken(context.Request.Headers.Authorization),
                    cancellationToken);
            }
            catch (UnauthorizedAccessException)
            {
                await WriteUnauthorizedAsync(context);
                return;
            }
            // The agent contract's command DTO: id, type ("poweroff"), issuedAt, expiresAt.
            await context.Response.WriteAsJsonAsync(delivered.Select(x => new
            {
                id = x.Id,
                type = x.Type.ToString().ToLowerInvariant(),
                issuedAt = x.CreatedAtUtc,
                expiresAt = x.ExpiresAtUtc
            }), cancellationToken);
        });

        endpoints.MapPost("/agents/{agentId:guid}/commands/{commandId:guid}/result", async (HttpContext context,
            Guid agentId, Guid commandId, MachineAgentCommandService commands, CancellationToken cancellationToken) =>
        {
            if (!MatchesAuthenticatedAgent(context, agentId))
            {
                await WriteUnauthorizedAsync(context);
                return;
            }
            AgentCommandResultRequest? request;
            try
            {
                request = await context.Request.ReadFromJsonAsync<AgentCommandResultRequest>(cancellationToken: cancellationToken);
            }
            catch (JsonException)
            {
                // A malformed body cannot carry a result; fail it explicitly rather than guessing.
                request = null;
            }
            if (request is null)
            {
                await AgentAuthenticationExtensions.WriteAgentErrorAsync(context, StatusCodes.Status400BadRequest,
                    "A JSON body with 'success' and an optional 'note' is required.");
                return;
            }
            AgentCommandAckResult result;
            try
            {
                result = await commands.AckAsync(agentId,
                    AgentAuthenticationMiddleware.ExtractBearerToken(context.Request.Headers.Authorization),
                    commandId, request.Success, request.Note, cancellationToken);
            }
            catch (UnauthorizedAccessException)
            {
                await WriteUnauthorizedAsync(context);
                return;
            }
            // An unknown, foreign or expired command is not ackable; the contract keeps 404 for it.
            if (result is AgentCommandAckResult.NotFound or AgentCommandAckResult.Expired)
            {
                await AgentAuthenticationExtensions.WriteAgentErrorAsync(context, StatusCodes.Status404NotFound,
                    "Unknown, expired or foreign command for this agent.");
                return;
            }
            await context.Response.WriteAsJsonAsync(new { status = "completed" }, cancellationToken);
        });
        return endpoints;
    }

    // Scope invariant: the route's agent id must be the one the middleware validated.
    private static bool MatchesAuthenticatedAgent(HttpContext context, Guid agentId) =>
        context.Items[AgentAuthenticationMiddleware.AgentIdItemKey] is Guid authenticated && authenticated == agentId;

    // The channel's uniform unauthorized response, shared by the middleware's failures and the
    // service's machine-scoped token re-validation.
    private static Task WriteUnauthorizedAsync(HttpContext context) =>
        AgentAuthenticationExtensions.WriteAgentErrorAsync(context, StatusCodes.Status401Unauthorized,
            "Missing or invalid agent credentials.");

    private sealed record AgentCommandResultRequest(bool Success, string? Note);
}