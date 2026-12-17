// Ported from MarimerLLC/rockbot src/RockBot.Agent/McpBridge/McpServerConnections.cs at dee954a.
// Trimmed to what mini-rockbot uses: no prompts, resources, elicitation or attachments.
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using ModelContextProtocol.Client;

namespace MiniRockBot.Bridge.Mcp;

/// <summary>
/// The bridge's per-server state: which servers are configured, and an immutable
/// <see cref="ConnectedServer"/> snapshot of each connected one.
/// <para>
/// Readers take one snapshot and use it for the whole operation, so the client, tools and settings
/// they see always come from the same connect. Writers (connect, refresh, disconnect) hold the
/// server's lock from <see cref="LockAsync"/>, so at most one runs per server at a time, and swap
/// the snapshot with <see cref="Publish"/>. A replaced connection is retired: its client is
/// disposed once the last call holding a <see cref="ServerLease"/> on it finishes, never under a
/// running call.
/// </para>
/// </summary>
internal sealed class McpServerConnections
{
    private readonly ConcurrentDictionary<string, McpServerSettings> _configured = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConnectedServer> _connected = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names of every configured server, connected or not.</summary>
    public IReadOnlyCollection<string> ConfiguredNames => [.. _configured.Keys];

    /// <summary>The latest settings for <paramref name="name"/>, whether or not it is connected.</summary>
    public bool TryGetConfig(string name, [MaybeNullWhen(false)] out McpServerSettings settings) =>
        _configured.TryGetValue(name, out settings);

    /// <summary>Records <paramref name="settings"/> as the latest for <paramref name="name"/>.</summary>
    public void SetConfig(string name, McpServerSettings settings) => _configured[name] = settings;

    /// <summary>
    /// The current snapshot for <paramref name="name"/>, for reading. To <i>use</i> its client,
    /// take a <see cref="Lease"/> instead, so the client can't be disposed mid-call.
    /// </summary>
    public bool TryGet(string name, [MaybeNullWhen(false)] out ConnectedServer server) =>
        _connected.TryGetValue(name, out server);

    /// <summary>
    /// Leases the current snapshot for the duration of a call. The snapshot's client stays
    /// undisposed until the lease is disposed, even if the server reconnects meanwhile. Returns
    /// null when the server isn't connected.
    /// </summary>
    public ServerLease? Lease(string name)
    {
        // A snapshot can be retired between the read and the acquire; the map already holds its
        // replacement (or nothing) by then, so the retry sees current state and the loop ends.
        while (_connected.TryGetValue(name, out var server))
        {
            if (server.Resources.TryAcquire())
                return new ServerLease(server);
        }
        return null;
    }

    /// <summary>
    /// Serialises connect, refresh and disconnect for one server. Dispose the result to release.
    /// Not reentrant: code holding the lock must not call anything that takes it again.
    /// </summary>
    public async Task<IDisposable> LockAsync(string name, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }

    /// <summary>
    /// Makes <paramref name="next"/> the server's current snapshot. When it replaces a snapshot
    /// with a different connection, that connection is retired. The caller must hold the
    /// server's <see cref="LockAsync"/>.
    /// </summary>
    public void Publish(ConnectedServer next)
    {
        _connected.TryGetValue(next.Name, out var previous);
        _connected[next.Name] = next;
        if (previous is not null && !ReferenceEquals(previous.Resources, next.Resources))
            previous.Resources.Retire();
    }

    /// <summary>
    /// Drops the server's snapshot, retiring its connection, and (when <paramref name="forgetConfig"/>)
    /// its settings too. The caller must hold the server's <see cref="LockAsync"/>.
    /// </summary>
    public ConnectedServer? Remove(string name, bool forgetConfig)
    {
        if (forgetConfig)
            _configured.TryRemove(name, out _);

        if (!_connected.TryRemove(name, out var removed))
            return null;

        removed.Resources.Retire();
        return removed;
    }

    /// <summary>
    /// Retires every connection (shutdown) and waits up to <paramref name="grace"/> for calls
    /// still holding leases to finish and the clients to be disposed.
    /// </summary>
    public async Task RetireAllAsync(TimeSpan grace)
    {
        var retiring = _connected.Values.ToList();
        _connected.Clear();
        foreach (var server in retiring)
            server.Resources.Retire();

        await Task.WhenAny(Task.WhenAll(retiring.Select(s => s.Resources.Disposed)), Task.Delay(grace));
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                gate.Release();
        }
    }
}

/// <summary>
/// Everything the bridge knows about one connected server, all from the same connect (or the same
/// surface refresh on that connection). Immutable: a change publishes a new snapshot.
/// </summary>
internal sealed record ConnectedServer
{
    public required string Name { get; init; }

    /// <summary>The settings this snapshot applies: tool filters and the timeout.</summary>
    public required McpServerSettings Settings { get; init; }

    public required McpClient Client { get; init; }

    /// <summary>Every tool the server lists.</summary>
    public required IReadOnlyList<McpClientTool> Listed { get; init; }

    /// <summary>The tools <see cref="Settings"/> offers, from <see cref="Listed"/>. Only these can be called.</summary>
    public required IReadOnlyList<McpClientTool> Tools { get; init; }

    /// <summary>Fingerprint of <see cref="Listed"/>; a refresh republishes only when it moves.</summary>
    public required string Fingerprint { get; init; }

    public string? Title { get; init; }

    public string? Version { get; init; }

    public string? Instructions { get; init; }

    /// <summary>
    /// Owns the client and disposes it once the connection is retired and no call holds a lease.
    /// Shared by snapshots of the same connection (a refresh republishes with the same resources).
    /// </summary>
    public required ConnectionResources Resources { get; init; }

    public static IReadOnlyList<McpClientTool> Filter(IEnumerable<McpClientTool> listed, McpServerSettings settings) =>
        [.. listed.Where(t => settings.Offers(t.Name))];
}

/// <summary>
/// A call's hold on a <see cref="ConnectedServer"/> snapshot: its connection isn't disposed until
/// every lease on it is disposed.
/// </summary>
internal sealed class ServerLease(ConnectedServer server) : IDisposable
{
    private int _released;

    public ConnectedServer Server { get; } = server;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
            Server.Resources.Release();
    }
}

/// <summary>
/// Disposables owned by one connection, with lease counting: <see cref="Retire"/> marks the
/// connection replaced or removed, and the owned objects are disposed when it is retired and the
/// last lease is released, whichever happens second.
/// </summary>
internal sealed class ConnectionResources(params object[] owned)
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _leases;
    private bool _retired;
    private bool _disposing;

    /// <summary>Completes once the owned objects have been disposed.</summary>
    public Task Disposed => _disposed.Task;

    public bool IsRetired { get { lock (_gate) return _retired; } }

    public int ActiveLeases { get { lock (_gate) return _leases; } }

    /// <summary>Takes a lease, unless the connection has been retired.</summary>
    public bool TryAcquire()
    {
        lock (_gate)
        {
            if (_retired) return false;
            _leases++;
            return true;
        }
    }

    public void Release()
    {
        bool dispose;
        lock (_gate)
        {
            _leases--;
            dispose = StartDisposingIfDone();
        }

        if (dispose)
            _ = DisposeOwnedAsync();
    }

    /// <summary>Marks the connection replaced or removed. Idempotent.</summary>
    public void Retire()
    {
        bool dispose;
        lock (_gate)
        {
            if (_retired) return;
            _retired = true;
            dispose = StartDisposingIfDone();
        }

        if (dispose)
            _ = DisposeOwnedAsync();
    }

    private bool StartDisposingIfDone()
    {
        if (!_retired || _leases > 0 || _disposing) return false;
        _disposing = true;
        return true;
    }

    private async Task DisposeOwnedAsync()
    {
        foreach (var item in owned)
        {
            try
            {
                switch (item)
                {
                    case IAsyncDisposable asyncDisposable:
                        await asyncDisposable.DisposeAsync();
                        break;
                    case IDisposable disposable:
                        disposable.Dispose();
                        break;
                }
            }
            catch
            {
                // Best-effort cleanup: a failing dispose must not block the others.
            }
        }

        _disposed.TrySetResult();
    }
}
