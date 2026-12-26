using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Wolai.Web.Data.Models;

namespace Wolai.Web.Tests;

/// <summary>
/// T003-TC11 (+ the integration parts of TC06/TC09) (AC4/AC5/AC7): the agent command
/// channel's guarded routes over real Kestrel — the poll/ack JSON contract, idempotent acks,
/// and cross-machine credential scoping — using the T002 AgentHost pipeline so the
/// JSON-error/no-redirect guarantees are checked end to end.
/// </summary>
public sealed class AgentCommandEndpointTests
{
    /// <summary>T003-TC11 (AC7): GET commands answers 200 with the contract's command array and
    /// delivers/bumps; POST result answers 200 (re-ack included) and unknown ids 404 — all JSON,
    /// never a redirect or HTML body.</summary>
    [Fact]
    public async Task CommandChannelEndpointsFollowTheAgentHttpContract()
    {
        await using var host = await AgentAuthenticationTests.AgentHost.StartAsync();
        var machine = await host.SeedMachineAsync();
        var agentToken = await PairAgentAsync(host, machine.Id);
        var commandId = await SeedCommandAsync(host.Store, machine.Id);

        // GET /agents/{id}/commands → 200 [{id, type, issuedAt, expiresAt}].
        using (var response = await SendAsync(host, HttpMethod.Get, $"/agents/{machine.Id}/commands", agentToken))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(JsonValueKind.Array, body.ValueKind);
            var command = Assert.Single(body.EnumerateArray());
            Assert.Equal(commandId.ToString(), command.GetProperty("id").GetString());
            Assert.Equal("poweroff", command.GetProperty("type").GetString());
            Assert.True(command.TryGetProperty("issuedAt", out _));
            Assert.True(command.TryGetProperty("expiresAt", out _));
        }

        // The poll delivered the command and bumped the heartbeat.
        await using (var db = host.Store.Create())
        {
            var saved = await db.MachineAgentCommands.AsNoTracking().SingleAsync();
            Assert.Equal(MachineAgentCommandStatus.Delivered, saved.Status);
            Assert.NotNull(saved.DeliveredAtUtc);
            Assert.NotNull((await db.Machines.AsNoTracking().SingleAsync()).LastSeenAt);
        }

        // POST result → 200 and the command completes with the note.
        using (var response = await SendAsync(host, HttpMethod.Post,
                   $"/agents/{machine.Id}/commands/{commandId}/result", agentToken,
                   new { success = true, note = "systemctl poweroff exited 0" }))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        await using (var db = host.Store.Create())
        {
            var saved = await db.MachineAgentCommands.AsNoTracking().SingleAsync();
            Assert.Equal(MachineAgentCommandStatus.Completed, saved.Status);
            Assert.NotNull(saved.CompletedAtUtc);
            Assert.Equal("systemctl poweroff exited 0", saved.ResultNote);
        }

        // Idempotent re-ack → 200 again without change.
        using (var response = await SendAsync(host, HttpMethod.Post,
                   $"/agents/{machine.Id}/commands/{commandId}/result", agentToken,
                   new { success = true, note = "again" }))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        await using (var db = host.Store.Create())
        {
            var saved = await db.MachineAgentCommands.AsNoTracking().SingleAsync();
            Assert.Equal("systemctl poweroff exited 0", saved.ResultNote);
        }

        // Unknown command id → 404 JSON, never a redirect or HTML.
        using (var response = await SendAsync(host, HttpMethod.Post,
                   $"/agents/{machine.Id}/commands/{Guid.NewGuid()}/result", agentToken,
                   new { success = true }))
        {
            await AssertAgentErrorAsync(response, HttpStatusCode.NotFound);
        }
    }

    /// <summary>TC06/TC09 integration (AC4/AC5): machine B's token is rejected on machine A's
    /// routes with a JSON 401 and no heartbeat bump, and machine B's command cannot be acked
    /// through machine A (404, untouched) while its own agent can.</summary>
    [Fact]
    public async Task CrossMachineCredentialsAreRejectedOnTheCommandChannel()
    {
        await using var host = await AgentAuthenticationTests.AgentHost.StartAsync();
        var machineA = await host.SeedMachineAsync();
        var machineB = await host.SeedMachineAsync();
        var tokenA = await PairAgentAsync(host, machineA.Id);
        var tokenB = await PairAgentAsync(host, machineB.Id);

        // Machine B's token is not machine A's credential: the poll 401s before any state change.
        using (var response = await SendAsync(host, HttpMethod.Get, $"/agents/{machineA.Id}/commands", tokenB))
            await AssertAgentErrorAsync(response, HttpStatusCode.Unauthorized);
        await using (var db = host.Store.Create())
            Assert.Null((await db.Machines.AsNoTracking().SingleAsync(x => x.Id == machineA.Id)).LastSeenAt);

        // Machine B's command cannot be acked through machine A's route (404, untouched).
        var commandId = await SeedCommandAsync(host.Store, machineB.Id);
        using (var response = await SendAsync(host, HttpMethod.Post,
                   $"/agents/{machineA.Id}/commands/{commandId}/result", tokenA,
                   new { success = true, note = "pwned" }))
        {
            await AssertAgentErrorAsync(response, HttpStatusCode.NotFound);
        }
        await using (var db = host.Store.Create())
        {
            var saved = await db.MachineAgentCommands.AsNoTracking().SingleAsync();
            Assert.Equal(MachineAgentCommandStatus.Pending, saved.Status);
            Assert.Null(saved.ResultNote);
        }

        // Positive control: machine B's own credentials reach its own command.
        using (var response = await SendAsync(host, HttpMethod.Post,
                   $"/agents/{machineB.Id}/commands/{commandId}/result", tokenB,
                   new { success = true }))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    private static async Task<string> PairAgentAsync(AgentAuthenticationTests.AgentHost host, Guid machineId)
    {
        var pairingToken = await host.GeneratePairingTokenAsync(machineId);
        using var response = await host.Client.PostAsJsonAsync("/agents/pair", new { pairingToken });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("agentToken").GetString()!;
    }

    private static async Task<Guid> SeedCommandAsync(TestDatabase store, Guid machineId)
    {
        await using var db = store.Create();
        var now = DateTime.UtcNow;
        var command = new MachineAgentCommand
        {
            MachineId = machineId,
            Type = MachineAgentCommandType.Poweroff,
            Status = MachineAgentCommandStatus.Pending,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddSeconds(300)
        };
        db.MachineAgentCommands.Add(command);
        await db.SaveChangesAsync();
        return command.Id;
    }

    private static async Task<HttpResponseMessage> SendAsync(AgentAuthenticationTests.AgentHost host,
        HttpMethod method, string path, string agentToken, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", agentToken);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await host.Client.SendAsync(request);
    }

    private static async Task AssertAgentErrorAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        // Never a cookie-login redirect.
        Assert.Null(response.Headers.Location);
        Assert.StartsWith("application/json", response.Content.Headers.ContentType?.ToString());
        var body = await response.Content.ReadAsStringAsync();
        // Never an HTML login page.
        Assert.DoesNotContain("<html", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("error", body);
    }
}