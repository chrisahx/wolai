using Wolai.Agent;

namespace Wolai.Web.Tests;

/// <summary>
/// T007 token file store tests (supporting TC01/TC12): 0600 persistence with round-trip,
/// missing/corrupt handling and the loose-permission warning signal.
/// </summary>
public sealed class AgentTokenStoreTests
{
    [Fact]
    public void SavePersistsIdentityWithOwnerOnlyPermissionsAndRoundTrips()
    {
        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "nested", "agent-token.json");
            var identity = new AgentIdentity(Guid.NewGuid(), "token-value");

            new AgentTokenStore(path).Save(identity);

            Assert.True(File.Exists(path));
            Assert.Equal(identity, new AgentTokenStore(path).Load());
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void LoadReturnsNullForMissingAndCorruptFiles()
    {
        var directory = CreateTempDirectory();
        try
        {
            Assert.Null(new AgentTokenStore(Path.Combine(directory, "missing.json")).Load());

            var corrupt = Path.Combine(directory, "corrupt.json");
            File.WriteAllText(corrupt, "{ not json");
            Assert.Null(new AgentTokenStore(corrupt).Load());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void IsLooselyPermissionedDetectsGroupAndOtherAccess()
    {
        if (OperatingSystem.IsWindows())
            return; // Unix file modes only.

        var directory = CreateTempDirectory();
        try
        {
            var path = Path.Combine(directory, "agent-token.json");
            var store = new AgentTokenStore(path);
            store.Save(new AgentIdentity(Guid.NewGuid(), "token-value"));
            Assert.False(store.IsLooselyPermissioned());

            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
            Assert.True(store.IsLooselyPermissioned());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void DefaultPathLivesUnderTheAgentConfigDirectory()
    {
        Assert.EndsWith(Path.Combine("wolai-agent", "agent-token.json"), AgentTokenStore.DefaultPath);
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "wolai-agent-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}