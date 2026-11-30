namespace RockBot.Tools.Mcp;

/// <summary>
/// Thread-safe in-memory cache of MCP server summaries.
/// Updated by <see cref="McpServersIndexedHandler"/> whenever the bridge publishes
/// a new index. Used by <c>mcp_list_services</c> without a bridge round-trip.
/// </summary>
public sealed class McpServerIndex
{
    private readonly object _lock = new();
    private List<McpServerSummary> _servers = [];
    private int _version;

    /// <summary>
    /// Bumped by every <see cref="Apply"/>, so a cache derived from the summaries (the typed-name
    /// lookups in <see cref="McpToolEffectHints"/>) knows when to start over.
    /// </summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>
    /// Whether the management tools have been registered in <see cref="IToolRegistry"/>.
    /// Stored here (singleton) because the handler is scoped (created per message).
    /// </summary>
    public bool ManagementToolsRegistered { get; set; }

    public IReadOnlyList<McpServerSummary> Servers
    {
        get { lock (_lock) { return _servers; } }
    }

    /// <summary>A copy of the current summaries, safe to enumerate while updates arrive.</summary>
    public IReadOnlyList<McpServerSummary> Snapshot()
    {
        lock (_lock) { return [.. _servers]; }
    }

    /// <summary>The current summary for <paramref name="serverName"/> (case-insensitive), or null.</summary>
    public McpServerSummary? TryGet(string serverName)
    {
        lock (_lock)
        {
            return _servers.FirstOrDefault(s =>
                string.Equals(s.ServerName, serverName, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// Applies an index update: adds/updates servers in <see cref="McpServersIndexed.Servers"/>
    /// and removes any servers listed in <see cref="McpServersIndexed.RemovedServers"/>.
    /// </summary>
    public void Apply(McpServersIndexed message)
    {
        lock (_lock)
        {
            if (message.RemovedServers.Count > 0)
            {
                var removed = new HashSet<string>(message.RemovedServers, StringComparer.OrdinalIgnoreCase);
                _servers = _servers.Where(s => !removed.Contains(s.ServerName)).ToList();
            }

            foreach (var incoming in message.Servers)
            {
                var idx = _servers.FindIndex(s =>
                    string.Equals(s.ServerName, incoming.ServerName, StringComparison.OrdinalIgnoreCase));

                if (idx >= 0)
                    _servers[idx] = incoming;
                else
                    _servers.Add(incoming);
            }

            Interlocked.Increment(ref _version);
        }
    }
}
