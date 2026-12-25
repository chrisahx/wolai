using System.Text.RegularExpressions;
using Wolai.Web.Data.Models;

namespace Wolai.Web.Tests;

/// <summary>
/// T002-TC12 (AC7): /machines agent credential management — the badge reflects the configured
/// agent-token state only, stored tokens are never rendered, and the generated pairing token is
/// the one sanctioned transient display (dismissible status area, cleared on dismiss/navigation).
/// This repo has no browser/circuit test infra, so the interaction logic (generate → display →
/// dismiss; revoke → reload) is verified as a source-structure contract per repo precedent
/// (<see cref="AdminPagesThemeTests.PageFilesKeepMarkupLogicAndScopedCssContract"/>), with the
/// rendered configured-state covered through <see cref="AdminPagesThemeTests.AdminPagesHost"/>.
/// </summary>
public sealed class MachinesAgentUiTests
{
    /// <summary>TC12 (rendered level): a machine with an agent token shows the configured badge and
    /// the revoke action, an unpaired machine shows the not-paired state, generate is available, and
    /// the stored token plaintext never appears in the page.</summary>
    [Fact]
    public async Task MachineCardShowsAgentBadgeFromConfiguredStateAndNeverStoredTokens()
    {
        await using var host = await AdminPagesThemeTests.AdminPagesHost.StartAsync();
        await SeedMachineAsync(host, "paired-machine", "stored-agent-token-secret");
        await SeedMachineAsync(host, "unpaired-machine", null);

        var html = await host.GetAuthenticatedHtmlAsync("/machines");

        // Configured-state badge and revoke action appear exactly once (for the paired machine).
        Assert.Equal(1, Regex.Matches(html, "agent token configured").Count);
        Assert.Equal(1, Regex.Matches(html, "Revoke agent").Count);
        // The generate action is available on both machines; the unpaired state is shown once.
        Assert.Equal(2, Regex.Matches(html, "Generate pairing token").Count);
        Assert.Equal(1, Regex.Matches(html, "No agent paired").Count);
        // The one-time pairing display is absent until a token is generated.
        Assert.DoesNotContain("Pairing token (shown once)", html);
        // Stored tokens never enter the page.
        Assert.DoesNotContain("stored-agent-token-secret", html);
    }

    /// <summary>TC12 (source-structure level): the generated pairing token renders only in a
    /// dismissible status area, is cleared on dismiss and navigation, the badge is driven by the
    /// configured-state bool, and no stored-token field exists in the draft or code-behind.</summary>
    [Fact]
    public void AgentCredentialUiKeepsSecretFreeProjectionAndDismissibleOneTimeDisplay()
    {
        var pagesDir = Path.Combine(ThemeFoundationTests.WebProjectRoot(), "Components", "Pages");
        var razor = File.ReadAllText(Path.Combine(pagesDir, "Machines.razor"));
        var codeBehind = File.ReadAllText(Path.Combine(pagesDir, "Machines.razor.cs"));
        var draft = File.ReadAllText(Path.Combine(pagesDir, "MachineDraft.cs"));

        // The one-time display: a dismissible status area carrying the generated token.
        Assert.Matches(new Regex("<p role=\"status\"[^>]*>[\\s\\S]*?@_pairingToken[\\s\\S]*?Dismiss"), razor);
        // The badge/state is driven by the configured-state bool, and the revoke action is
        // conditional on it (mirroring the provider HasToken pattern).
        Assert.Contains("machine.HasAgentToken", razor);
        Assert.Matches(new Regex(@"machine\.HasAgentToken[\s\S]*?Revoke agent"), razor);
        Assert.Contains("GeneratePairingTokenAsync(machine)", razor);
        Assert.Contains("RevokeAgentAsync(machine)", razor);

        // The load projection exposes only the configured-state bool.
        Assert.Contains("HasAgentToken = m.AgentToken != null", codeBehind);
        // No stored-token string field in the draft or the code-behind (secret-free projection).
        Assert.DoesNotMatch(new Regex(@"public\s+string\??\s+Agent(Token|PairingToken)"), draft);
        Assert.DoesNotMatch(new Regex(@"public\s+string\??\s+Agent(Token|PairingToken)"), codeBehind);

        // The transient display is cleared on dismiss and on navigation (at least two call sites).
        Assert.Contains("DismissPairingToken", codeBehind);
        Assert.Contains("_pairingToken = null", codeBehind);
        Assert.Matches(new Regex(@"DismissPairingToken\(\);[\s\S]*?DismissPairingToken\(\);"), codeBehind);
        // The handlers use the scoped token service.
        Assert.Contains("MachineAgentTokenService", codeBehind);
    }

    private static async Task<Machine> SeedMachineAsync(AdminPagesThemeTests.AdminPagesHost host, string name, string? agentToken)
    {
        await using var db = host.Store.Create();
        var machine = TestDatabase.Machine();
        machine.Name = name;
        machine.AgentToken = agentToken;
        if (agentToken is not null) machine.AgentTokenIssuedAt = DateTime.UtcNow;
        db.Machines.Add(machine);
        await db.SaveChangesAsync();
        return machine;
    }
}