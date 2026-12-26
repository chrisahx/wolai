using System.Text.RegularExpressions;
using Wolai.Web.Services;

namespace Wolai.Web.Tests;

public sealed class AgentInstallCommandTests
{
    // T004-TC02: both forms of the base URI produce the exact command.
    [Theory]
    [InlineData("https://wolai.example")]
    [InlineData("https://wolai.example/")]
    public void BuildsCommandForOrigin(string origin)
    {
        Assert.Equal("curl -fsSL https://raw.githubusercontent.com/chrisahx/wolai/main/deploy/install-agent.sh | sudo bash -s -- --server https://wolai.example --token tok123", AgentInstallCommand.Build(origin, "tok123"));
    }

    // T004-TC03: neither argument may be null or empty.
    [Theory]
    [InlineData(null, "tok123")]
    [InlineData("", "tok123")]
    [InlineData("https://wolai.example", null)]
    [InlineData("https://wolai.example", "")]
    public void RejectsMissingInputs(string? origin, string? token)
    {
        Assert.ThrowsAny<ArgumentException>(() => AgentInstallCommand.Build(origin!, token!));
    }

    // T004-TC01: command and dismiss share the pairing-token conditional.
    [Fact]
    public void CommandIsInsideDismissiblePairingDisplay()
    {
        var root = ThemeFoundationTests.WebProjectRoot();
        var razor = File.ReadAllText(Path.Combine(root, "Components", "Pages", "Machines.razor"));
        Assert.Matches(new Regex(@"@if \(_pairingToken is not null && _pairingTokenMachineId == machine.Id\)\s*\{[^}]*@_pairingToken[^}]*DismissPairingToken[^}]*AgentInstallCommand\.Build\(Navigation\.BaseUri, _pairingToken\)[^}]*\}", RegexOptions.Singleline), razor);
    }

    // T004-TC04: lifecycle remains intact and documentation covers the release prerequisites.
    [Fact]
    public void PairingLifecycleAndDocumentationRemainConnected()
    {
        var root = ThemeFoundationTests.WebProjectRoot();
        var code = File.ReadAllText(Path.Combine(root, "Components", "Pages", "Machines.razor.cs"));
        Assert.Contains("_pairingToken = await tokens.GeneratePairingTokenAsync(machine.Id)", code);
        Assert.Contains("_pairingTokenMachineId = machine.Id", code);
        Assert.Contains("DismissPairingToken() { _pairingToken = null; _pairingTokenMachineId = Guid.Empty; }", code);
        var repo = Directory.GetParent(Directory.GetParent(root)!.FullName)!.FullName;
        var guide = File.ReadAllText(Path.Combine(repo, "docs", "agent.md"));
        var readme = File.ReadAllText(Path.Combine(repo, "README.md"));
        Assert.Contains("install-agent.sh", guide);
        Assert.Contains("main", guide);
        Assert.Contains("published release", guide);
        Assert.Contains("install-agent.sh", readme);
        Assert.Contains("ghcr.io/chrisahx/wolai-web", readme);
    }
}
