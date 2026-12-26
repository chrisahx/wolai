using System.Text.RegularExpressions;
using Wolai.Web.Components.Pages;
using Wolai.Web.Data.Models;
using Wolai.Web.Services;

namespace Wolai.Web.Tests;

/// <summary>
/// T004 (AC1–AC5): dashboard machine card contracts — the power-off button with inline
/// confirmation, the per-machine enqueue messages, the double-click guard and the agent
/// heartbeat indicator. This repo has no browser/circuit test infra, so per repo precedent
/// (MachinesAgentUiTests) the interaction flows are verified as source-structure contracts
/// against the page files, while the message mapping and the projection are unit-tested here.
/// The level used for each case is disclosed in the task report.
/// </summary>
public sealed class DashboardMachineCardTests
{
    private static string PageSource(string file) =>
        File.ReadAllText(Path.Combine(ThemeFoundationTests.WebProjectRoot(), "Components", "Pages", file));

    /// <summary>T004-TC03: a successful, unexpired enqueue reports the command as queued with a
    /// non-error (role=status) message.</summary>
    [Fact]
    public void UnexpiredEnqueuedCommandMapsToAQueuedStatusMessage()
    {
        var now = DateTimeOffset.UtcNow;
        var command = new MachineAgentCommand
        {
            MachineId = Guid.NewGuid(),
            Type = MachineAgentCommandType.Poweroff,
            Status = MachineAgentCommandStatus.Pending,
            CreatedAtUtc = now.UtcDateTime,
            ExpiresAtUtc = now.UtcDateTime.AddSeconds(300)
        };

        var message = PowerOffMessages.ForEnqueuedCommand(command, now);

        Assert.False(message.IsError);
        Assert.Contains("queued", message.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("picks up", message.Text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>T004 carry-forward (T003 review): an idempotent enqueue can return an existing
    /// Pending command already past its TTL — the agent will never receive it, so the message
    /// must not promise delivery.</summary>
    [Fact]
    public void StaleExpiredCommandMapsToAnExpiryAlertInsteadOfQueued()
    {
        var now = DateTimeOffset.UtcNow;
        var command = new MachineAgentCommand
        {
            MachineId = Guid.NewGuid(),
            Type = MachineAgentCommandType.Poweroff,
            Status = MachineAgentCommandStatus.Pending,
            CreatedAtUtc = now.UtcDateTime.AddSeconds(-600),
            ExpiresAtUtc = now.UtcDateTime.AddSeconds(-300)
        };

        var message = PowerOffMessages.ForEnqueuedCommand(command, now);

        Assert.True(message.IsError);
        Assert.Contains("expired", message.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("picks up", message.Text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>T004-TC04: enqueue failures map to fixed safe messages; exception details (simulated
    /// sentinel content) never reach the user-visible text.</summary>
    [Fact]
    public void FailureMappingNeverLeaksExceptionDetails()
    {
        var generic = PowerOffMessages.ForFailure(new Exception("connection refused for agent-token-sentinel-1"));
        Assert.True(generic.IsError);
        Assert.DoesNotContain("agent-token-sentinel-1", generic.Text);
        Assert.Contains("power off", generic.Text, StringComparison.OrdinalIgnoreCase);

        // MachinePowerService signals a removed machine with InvalidOperationException; the mapped
        // message stays fixed and detail-free regardless of the exception's own text.
        var gone = PowerOffMessages.ForFailure(new InvalidOperationException("vanished: pairing-token-sentinel-2"));
        Assert.True(gone.IsError);
        Assert.DoesNotContain("pairing-token-sentinel-2", gone.Text);
    }

    /// <summary>T004-TC07 (projection unit): the machine projection feeding the dashboard cards
    /// carries the heartbeat and the agent-token configured-state bool, and no string-typed token
    /// property — stored token values can never enter page state (AC5).</summary>
    [Fact]
    public void MachineProjectionCarriesHeartbeatAndTokenStateButNeverTokenValues()
    {
        var properties = typeof(MachineHealthMachine).GetProperties();
        Assert.Contains(properties, p => p.Name == "LastSeenAt" && p.PropertyType == typeof(DateTime?));
        Assert.Contains(properties, p => p.Name == "HasAgentToken" && p.PropertyType == typeof(bool));
        Assert.DoesNotContain(properties,
            p => p.PropertyType == typeof(string) && p.Name.Contains("Token", StringComparison.Ordinal));
    }

    /// <summary>T004-TC07 (projection source): the health worker — the projection source used by
    /// the dashboard — carries LastSeenAt and projects the agent token only as the configured-state
    /// bool, mirroring the Machines.razor secret-free pattern.</summary>
    [Fact]
    public void HealthWorkerProjectsHeartbeatAndConfiguredStateSecretFree()
    {
        var worker = File.ReadAllText(Path.Combine(ThemeFoundationTests.WebProjectRoot(), "Services", "MachineHealthWorker.cs"));
        Assert.Contains("machine.LastSeenAt", worker);
        Assert.Contains("machine.AgentToken != null", worker);
    }

    /// <summary>T004-TC03 (source-structure): the Power off button opens an inline confirmation
    /// with an explicit confirm label; cancel only dismisses; confirming enqueues exactly once
    /// through MachinePowerService; per-machine results render with role=status/alert.</summary>
    [Fact]
    public void PowerOffCardFlowFollowsTheInlineConfirmCancelPrecedent()
    {
        var razor = PageSource("Home.razor");
        var codeBehind = PageSource("Home.razor.cs");

        // The card's Power off button opens this machine's inline confirmation.
        Assert.Contains("@onclick=\"() => _confirmingPowerOff = machine.Id\"", razor);
        // The confirmation block follows the Proxy .delete-confirm pattern.
        Assert.Contains("@if (_confirmingPowerOff == machine.Id)", razor);
        Assert.Contains("Confirm power off", razor);
        Assert.Contains("@onclick=\"() => ConfirmPowerOffAsync(machine.Id)\"", razor);
        // Cancel dismisses without side effects: the handler only clears the confirm state.
        Assert.Contains("@onclick=\"() => _confirmingPowerOff = null\"", razor);
        // Confirming enqueues through MachinePowerService exactly once, under the page CTS.
        Assert.Single(Regex.Matches(codeBehind, @"MachinePower\.PowerOffAsync\("));
        Assert.Contains("MachinePower.PowerOffAsync(machineId, _cancellation.Token)", codeBehind);
        // Per-machine results render with the status/alert role convention.
        Assert.Matches(new Regex("role=\"@\\(powerOffMessage\\.IsError \\? \"alert\" : \"status\"\\)\""), razor);
        Assert.Contains("@powerOffMessage.Text", razor);
    }

    /// <summary>T004-TC05 (source-structure): while an enqueue is in flight the confirm/cancel and
    /// the card's Power off button are disabled, and the handler guards with an early return
    /// mirroring the _wakingMachine style — double-clicks cannot duplicate the enqueue.</summary>
    [Fact]
    public void PowerOffEnqueueIsGuardedAgainstDuplicateEnqueues()
    {
        var razor = PageSource("Home.razor");
        var codeBehind = PageSource("Home.razor.cs");

        // The in-flight marker disables the card's Power off button and both confirmation buttons.
        Assert.Contains("disabled=\"@(_poweringOff is not null || _confirmingPowerOff == machine.Id)\"", razor);
        Assert.Equal(2, Regex.Matches(razor, @"disabled=""@\(_poweringOff is not null\)""").Count);
        // The handler guards before any await, mirroring the Wake in-flight guard.
        Assert.Matches(new Regex(@"if \(_poweringOff is not null\)\s*return;"), codeBehind);
        // The marker is set before the await and always cleared.
        Assert.Contains("_poweringOff = machineId;", codeBehind);
        Assert.Contains("_poweringOff = null;", codeBehind);
    }

    /// <summary>T004-TC06 (source-structure): the agent indicator reuses the shared health-dot
    /// classes through the derived-status helper, renders an accessible text label, and carries a
    /// tooltip separating heartbeat liveness from health-check results.</summary>
    [Fact]
    public void AgentIndicatorRendersDotClassLabelAndHeartbeatTooltip()
    {
        var razor = PageSource("Home.razor");

        // The dot class comes from the derivation helper and the dot itself is aria-hidden ...
        Assert.Contains("health-dot @MachineAgentStatus.DotClass(agentStatus)", razor);
        Assert.Contains("aria-hidden=\"true\"", razor);
        // ... the accessible label is the adjacent text ...
        Assert.Contains("@MachineAgentStatus.Label(agentStatus)", razor);
        // ... and the title tooltip explains the heartbeat-vs-health-check distinction.
        Assert.Contains("title=\"@MachineAgentStatus.Tooltip\"", razor);
        // The status derives from the machine's heartbeat, the injected clock and agent options,
        // so the existing 5s re-render keeps it fresh.
        Assert.Contains("MachineAgentStatus.Derive(machine.LastSeenAt, Clock.GetUtcNow(), AgentOptions.Value)", razor);
    }

    /// <summary>T004-TC07 (render side): the card surfaces the agent-token configured state as a
    /// badge only; the page code-behind never mentions the token at all (AC5).</summary>
    [Fact]
    public void DashboardCardShowsAgentConfiguredBadgeWithoutTokenValues()
    {
        var razor = PageSource("Home.razor");
        var codeBehind = PageSource("Home.razor.cs");

        Assert.Contains("@if (machine.HasAgentToken)", razor);
        Assert.Contains("agent token configured", razor);
        // No token value or token field reaches the page state (HasAgentToken is a bool on the
        // projection; the code-behind has no agent-token surface whatsoever).
        Assert.DoesNotMatch(new Regex(@"\.AgentToken"), razor);
        Assert.DoesNotContain("AgentToken", codeBehind);
    }
}
