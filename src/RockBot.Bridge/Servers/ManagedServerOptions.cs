using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace RockBot.Bridge.Servers;

/// <summary>
/// Adds the store's servers and agents into <see cref="BridgeOptions"/>, only where the name is
/// not already present: bridge.json and the environment win a name clash. Registered after the
/// configuration binding; the check makes the order matter less than it looks, since config
/// entries are already in the dictionaries by then either way.
/// </summary>
internal sealed class ManagedServerOptionsConfiguration(ManagedServerStore store) : IConfigureOptions<BridgeOptions>
{
    public void Configure(BridgeOptions options)
    {
        foreach (var (name, settings) in store.Servers)
            if (!options.Servers.ContainsKey(name))
                options.Servers[name] = settings;
        foreach (var (name, settings) in store.Agents)
            if (!options.Agents.ContainsKey(name))
                options.Agents[name] = settings;
    }
}

/// <summary>
/// The store's change token: fires when the store changes, so <see cref="IOptionsMonitor{T}"/>
/// reloads and its listeners (McpConnector, the A2A agents) see the new servers. The store has
/// the new snapshot in place before it fires, so the reload — and every listener the reload runs
/// — reads the new one, never the old.
/// </summary>
internal sealed class ManagedServerChangeTokenSource : IOptionsChangeTokenSource<BridgeOptions>
{
    private CancellationTokenSource _tokenSource = new();

    public ManagedServerChangeTokenSource(ManagedServerStore store) => store.Changed += OnStoreChanged;

    /// <summary>The name of the options instance being changed: the default one, so the monitor
    /// refreshes <see cref="IOptionsMonitor{TOptions}.CurrentValue"/> — not a named instance.</summary>
    public string Name => string.Empty;

    public IChangeToken GetChangeToken() => new SourceToken(_tokenSource);

    private void OnStoreChanged()
    {
        // A new token for the next change: the monitor re-arms with it after this one fires. The
        // spent source is left to the garbage collector: it holds no timer and nothing else to
        // dispose, and the monitor's registration on it is still being unwound.
        var previous = Interlocked.Exchange(ref _tokenSource, new CancellationTokenSource());
        previous.Cancel();
    }

    /// <summary>A cancellation source as a change token: <see cref="CancellationToken"/> is not one.</summary>
    private sealed class SourceToken(CancellationTokenSource source) : IChangeToken
    {
        public bool HasChanged => source.IsCancellationRequested;

        public bool Active => !source.IsCancellationRequested;

        public bool ActiveChangeCallbacks => true;

        public IDisposable RegisterChangeCallback(Action<object?> callback, object? state) => source.Token.Register(callback, state);
    }
}