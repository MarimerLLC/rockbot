using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RockBot.Bridge.Servers;

/// <summary>
/// The MCP servers and A2A agents the user adds, changes and removes in the web UI: kept in
/// <c>servers.json</c> under the bridge's data directory, in the shapes of bridge.json's
/// <c>Bridge:Servers</c> and <c>Bridge:Agents</c>. <see cref="ManagedServerOptionsConfiguration"/>
/// merges them into <see cref="BridgeOptions"/> — a name bridge.json or the environment defines
/// wins — and <see cref="ManagedServerChangeTokenSource"/> reloads the options when they change.
/// The model never writes here; only the Host's token opens the endpoints that do.
/// </summary>
public sealed class ManagedServerStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private readonly string _path;
    private Dictionary<string, McpServerSettings> _servers = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, A2AAgentSettings> _agents = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Fires after a change is in the snapshot and on disk, never while the snapshot is being
    /// read: a reload that follows it sees the new snapshot, not the old one.
    /// </summary>
    public event Action? Changed;

    public ManagedServerStore(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, "servers.json");
        Load();
    }

    /// <summary>The servers the store holds, by name.</summary>
    public IReadOnlyDictionary<string, McpServerSettings> Servers
    {
        get { lock (_gate) return new Dictionary<string, McpServerSettings>(_servers, StringComparer.OrdinalIgnoreCase); }
    }

    /// <summary>The agents the store holds, by name.</summary>
    public IReadOnlyDictionary<string, A2AAgentSettings> Agents
    {
        get { lock (_gate) return new Dictionary<string, A2AAgentSettings>(_agents, StringComparer.OrdinalIgnoreCase); }
    }

    /// <summary>Adds or replaces a server; true when it replaced one.</summary>
    public bool SetServer(string name, McpServerSettings settings)
    {
        bool existed;
        lock (_gate)
        {
            existed = _servers.ContainsKey(name);
            _servers[name] = settings;
            Save();
        }
        Changed?.Invoke();
        return existed;
    }

    /// <summary>Removes a server; false when there was none.</summary>
    public bool RemoveServer(string name)
    {
        bool removed;
        lock (_gate)
        {
            removed = _servers.Remove(name);
            if (removed)
                Save();
        }
        if (removed)
            Changed?.Invoke();
        return removed;
    }

    /// <summary>Adds or replaces an agent; true when it replaced one.</summary>
    public bool SetAgent(string name, A2AAgentSettings settings)
    {
        bool existed;
        lock (_gate)
        {
            existed = _agents.ContainsKey(name);
            _agents[name] = settings;
            Save();
        }
        Changed?.Invoke();
        return existed;
    }

    /// <summary>Removes an agent; false when there was none.</summary>
    public bool RemoveAgent(string name)
    {
        bool removed;
        lock (_gate)
        {
            removed = _agents.Remove(name);
            if (removed)
                Save();
        }
        if (removed)
            Changed?.Invoke();
        return removed;
    }

    private void Load()
    {
        if (!File.Exists(_path))
            return;
        try
        {
            var file = JsonSerializer.Deserialize<FileContents>(File.ReadAllText(_path), Json) ?? new FileContents();
            _servers = file.Servers is { } servers ? new(servers, StringComparer.OrdinalIgnoreCase) : [];
            _agents = file.Agents is { } agents ? new(agents, StringComparer.OrdinalIgnoreCase) : [];
            // JSON gives Headers the default comparer; header names are not case-sensitive.
            foreach (var server in _servers.Values)
                server.Headers = new(server.Headers, StringComparer.OrdinalIgnoreCase);
            foreach (var agent in _agents.Values)
                agent.Headers = new(agent.Headers, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException ex)
        {
            // Failing loudly beats starting with nothing and overwriting the file on the first
            // change: the user's servers are here, and a typo is theirs to fix.
            throw new InvalidOperationException($"'{_path}' could not be read: {ex.Message}", ex);
        }
    }

    /// <summary>The caller holds the gate. Atomic, as the OAuth token store writes: a temporary
    /// file renamed over the old one, so a crash mid-write cannot leave half a file behind.</summary>
    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var json = JsonSerializer.Serialize(new FileContents { Servers = _servers, Agents = _agents }, Json);
        var temp = _path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(temp, options))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            writer.Write(json);
        File.Move(temp, _path, overwrite: true);
    }

    private sealed class FileContents
    {
        public Dictionary<string, McpServerSettings> Servers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, A2AAgentSettings> Agents { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}