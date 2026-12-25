using System.Text.Json;

namespace Wolai.Agent;

/// <summary>The persisted agent identity: the machine/agent id (D004) and its agent token.</summary>
public sealed record AgentIdentity(Guid AgentId, string AgentToken);

/// <summary>
/// Reads and writes the persisted agent token file with owner-only permissions (0600 on
/// Unix). Tokens are never logged; a missing or corrupt file is treated as absent so the
/// agent can re-pair. A loosely permissioned file warns but does not block.
/// </summary>
public sealed class AgentTokenStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The platform-appropriate default token path under the user's config directory.</summary>
    public static string DefaultPath =>
        OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "wolai-agent", "agent-token.json")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "wolai-agent", "agent-token.json");

    private readonly string _path;

    public AgentTokenStore(string? tokenFilePath = null) =>
        _path = string.IsNullOrWhiteSpace(tokenFilePath) ? DefaultPath : tokenFilePath;

    /// <summary>The absolute path of the token file.</summary>
    public string FilePath => _path;

    /// <summary>Loads the persisted identity; returns null when the file is missing, unreadable or corrupt.</summary>
    public AgentIdentity? Load()
    {
        try
        {
            var identity = JsonSerializer.Deserialize<AgentIdentity>(File.ReadAllText(_path), SerializerOptions);
            return identity is { AgentToken.Length: > 0 } ? identity : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
    }

    /// <summary>Persists the identity, creating the directory and writing the file with
    /// owner-only permissions (0600) on Unix.</summary>
    public void Save(AgentIdentity identity)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(_path, JsonSerializer.Serialize(identity, SerializerOptions));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>True when the token file exists but grants any group/other permission (Unix
    /// only). Callers warn but do not block.</summary>
    public bool IsLooselyPermissioned()
    {
        if (OperatingSystem.IsWindows() || !File.Exists(_path))
            return false;
        var mode = File.GetUnixFileMode(_path);
        return (mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                      | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0;
    }
}