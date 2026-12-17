using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MiniRockBot.Bridge.Mcp;

/// <summary>
/// Keeps the connections in step with <c>Bridge:Servers</c>: connects new and changed servers,
/// drops removed ones, retries those that are down, and refreshes tool lists. Rewritten from
/// RockBot's <c>McpBridgeService</c> connect path, after the audit's lessons 1–9.
/// </summary>
internal sealed class McpConnector(
    McpServerConnections connections,
    McpOAuth oauth,
    Operations.TaskOperations operations,
    McpUrlSteps urlSteps,
    IOptionsMonitor<BridgeOptions> options,
    ILoggerFactory loggerFactory,
    TimeProvider time) : BackgroundService
{
    /// <summary>Attempts per connect; the sweep tries again later.</summary>
    private const int ConnectAttempts = 2;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>Folds a burst of changes (a config file written twice, several list_changed) into one pass.</summary>
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(30);

    private readonly ILogger _logger = loggerFactory.CreateLogger<McpConnector>();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly ConcurrentDictionary<string, byte> _stale = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastCheck = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _lastError = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Why the server is not connected, when its last attempt failed.</summary>
    public string? LastError(string name) => _lastError.GetValueOrDefault(name);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var subscription = options.OnChange(_ => Wake());
        while (!stoppingToken.IsCancellationRequested)
        {
            await ReconcileAsync(stoppingToken);
            var sweep = TimeSpan.FromSeconds(Math.Max(1, options.CurrentValue.ReconnectSweepSeconds));
            try
            {
                if (await _wake.WaitAsync(sweep, stoppingToken))
                {
                    await Task.Delay(Debounce, time, stoppingToken);
                    while (_wake.Wait(0)) { }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await connections.RetireAllAsync(TimeSpan.FromSeconds(5));
    }

    private void Wake() => _wake.Release();

    /// <summary>One pass: every server's settings applied, every server that is down tried, stale lists refreshed.</summary>
    internal async Task ReconcileAsync(CancellationToken ct)
    {
        var wanted = options.CurrentValue.Servers;
        var work = new List<Task>();

        foreach (var name in connections.ConfiguredNames.Where(n => !wanted.ContainsKey(n)))
            work.Add(RemoveAsync(name, "it was removed from the configuration", ct));

        var refreshAfter = TimeSpan.FromMinutes(Math.Max(1, options.CurrentValue.SurfaceRefreshMinutes));
        foreach (var (name, settings) in wanted)
        {
            if (settings.Problem() is { } problem)
            {
                var error = $"its configuration is unusable: {problem}";
                // Logged once per problem, not on every pass.
                if (_lastError.GetValueOrDefault(name) != error)
                    _logger.LogError("MCP server {Name} is not connected: {Problem}", name, problem);
                _lastError[name] = error;
                oauth.Forget(name);
                if (connections.TryGetConfig(name, out _))
                    work.Add(RemoveAsync(name, error, ct, keepError: true));
                continue;
            }

            var known = connections.TryGetConfig(name, out var current);
            if (!known || current!.Signature() != settings.Signature())
                work.Add(ConnectAsync(name, settings, ct));
            // While it waits for the user, only rarely: a refused refresh token stays refused, but a
            // refresh that failed because the authorization server was down deserves another try.
            else if (!connections.TryGet(name, out _) && (!oauth.IsRequired(name) || oauth.TakeRetry(name)))
                work.Add(ConnectAsync(name, settings, ct, onlyIfDisconnected: true));
            else if (_stale.TryRemove(name, out _) || time.GetUtcNow() - _lastCheck.GetValueOrDefault(name) >= refreshAfter)
                work.Add(RefreshAsync(name, ct));
        }

        try
        {
            await Task.WhenAll(work);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "MCP reconcile pass failed");
        }
    }

    /// <summary>
    /// Connects <paramref name="name"/> and publishes it. With <paramref name="replacing"/>, does
    /// nothing when another caller already replaced that client; with
    /// <paramref name="onlyIfDisconnected"/>, nothing when it is connected.
    /// </summary>
    public async Task ConnectAsync(
        string name, McpServerSettings settings, CancellationToken ct,
        McpClient? replacing = null, bool onlyIfDisconnected = false)
    {
        using var serverLock = await connections.LockAsync(name, ct);

        connections.TryGet(name, out var previous);
        // A replacement only replaces that client: if it is gone (another caller reconnected, or
        // the server was removed meanwhile), there is nothing to replace.
        if ((replacing is not null && (previous is null || !ReferenceEquals(previous.Client, replacing)))
            || (onlyIfDisconnected && previous is not null))
            return;

        // Recorded before connecting, so the sweep retries a server that never connected (lesson 2).
        connections.SetConfig(name, settings);

        if (!settings.UsesOAuth)
        {
            oauth.Forget(name);
        }
        else if (!await oauth.Tokens.HasTokensAsync(settings, ct))
        {
            // Lesson 12: without tokens there is nothing to try. Nothing serves in the meantime,
            // not a connection made under other credentials either (lesson 13).
            oauth.MarkRequired(name);
            if (previous is not null)
                connections.Remove(name, forgetConfig: false);
            return;
        }

        var signInRequired = false;
        for (var attempt = 1; attempt <= ConnectAttempts && !signInRequired; attempt++)
        {
            McpClient? client = null;
            // Bounded, so a server that never answers can't hold the lock and stall every pass.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.CurrentValue.ConnectTimeoutSeconds)));
            try
            {
                client = await McpClient.CreateAsync(CreateTransport(name, settings, signIn: null), ClientOptions(name, settings), loggerFactory, timeout.Token);

                // Discovered before publishing, so a failure leaves the current snapshot serving (lesson 5).
                var listed = (await client.ListToolsAsync(cancellationToken: timeout.Token)).ToList();
                var server = new ConnectedServer
                {
                    Name = name,
                    Settings = settings,
                    Client = client,
                    Listed = listed,
                    Tools = ConnectedServer.Filter(listed, settings),
                    Fingerprint = McpSurfaceFingerprint.Of(listed.Select(t => t.ProtocolTool)),
                    Title = client.ServerInfo?.Title ?? client.ServerInfo?.Name,
                    Version = client.ServerInfo?.Version,
                    Instructions = client.ServerInstructions,
                    Resources = new ConnectionResources(client),
                };
                connections.Publish(server);
                client = null;
                _lastCheck[name] = time.GetUtcNow();
                _lastError.TryRemove(name, out _);
                oauth.Clear(name);
                _logger.LogInformation("Connected to MCP server {Name} ({Title} {Version}): {Offered} of {Listed} tools offered",
                    name, server.Title ?? "unnamed", server.Version ?? "", server.Tools.Count, listed.Count);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (McpOAuth.IsSignInRequired(ex))
            {
                // The tokens were refused and could not be refreshed: no retry helps until the user signs in.
                signInRequired = true;
                _logger.LogWarning("MCP server {Name} refused the stored sign-in", name);
            }
            catch (Exception ex)
            {
                if (attempt < ConnectAttempts)
                {
                    _logger.LogWarning("Could not connect to MCP server {Name} (attempt {Attempt}): {Error}", name, attempt, ex.Message);
                    await Task.Delay(RetryDelay, time, ct);
                }
                else
                {
                    _logger.LogError("Could not connect to MCP server {Name}: {Error}", name, ex.Message);
                    _lastError[name] = Describe(ex);
                }
            }
            finally
            {
                if (client is not null)
                    await DisposeQuietlyAsync(client);
            }
        }

        // Every attempt failed. A connection that was being replaced has failed already: drop it, so
        // the sweep retries the server and search reports the error instead of a dead "connected".
        // So does one whose credentials are refused.
        if (replacing is not null || (signInRequired && previous is not null))
        {
            connections.Remove(name, forgetConfig: false);
            _logger.LogWarning("MCP server {Name}: the failed connection was dropped; the sweep will retry it", name);
        }
        // Otherwise the previous connection (if any) keeps serving under the new settings' filters,
        // unless the endpoint or credentials changed: then it cannot serve at all.
        else if (previous is not null && !ReferenceEquals(previous.Settings, settings))
        {
            if (previous.Settings.Identity() != settings.Identity())
            {
                connections.Remove(name, forgetConfig: false);
                _logger.LogWarning("MCP server {Name}: the old connection was dropped, its endpoint or credentials changed", name);
            }
            else
            {
                connections.Publish(previous with { Settings = settings, Tools = ConnectedServer.Filter(previous.Listed, settings) });
            }
        }
    }

    /// <summary>Lists the server's tools again and republishes when they changed; reconnects when listing fails.</summary>
    private async Task RefreshAsync(string name, CancellationToken ct)
    {
        McpClient? failed = null;
        McpServerSettings? settings = null;
        using (await connections.LockAsync(name, ct))
        {
            if (!connections.TryGet(name, out var server))
                return;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ListTimeout);
                var listed = (await server.Client.ListToolsAsync(cancellationToken: timeout.Token)).ToList();
                _lastCheck[name] = time.GetUtcNow();
                var fingerprint = McpSurfaceFingerprint.Of(listed.Select(t => t.ProtocolTool));
                if (fingerprint != server.Fingerprint)
                {
                    connections.Publish(server with
                    {
                        Listed = listed,
                        Tools = ConnectedServer.Filter(listed, server.Settings),
                        Fingerprint = fingerprint,
                    });
                    _logger.LogInformation("MCP server {Name} changed its tools: {Count} listed", name, listed.Count);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("MCP server {Name} did not list its tools ({Error}); reconnecting", name, ex.Message);
                failed = server.Client;
                settings = server.Settings;
            }
        }

        if (failed is not null)
            await ConnectAsync(name, settings!, ct, replacing: failed);
    }

    /// <summary>
    /// Takes the server's connection out of service (only <paramref name="client"/>'s, when given)
    /// and keeps its configuration: its credentials were revoked, or the user signed out.
    /// </summary>
    public async Task DropAsync(string name, McpClient? client, string reason)
    {
        using (await connections.LockAsync(name, CancellationToken.None))
        {
            // Someone may have reconnected it meanwhile (a sign-in that just completed).
            if (!connections.TryGet(name, out var current) || (client is not null && !ReferenceEquals(current.Client, client)))
                return;
            connections.Remove(name, forgetConfig: false);
        }
        _lastCheck.TryRemove(name, out _);
        _logger.LogInformation("Disconnected MCP server {Name}: {Reason}", name, reason);
    }

    private async Task RemoveAsync(string name, string reason, CancellationToken ct, bool keepError = false)
    {
        oauth.Forget(name);
        using (await connections.LockAsync(name, ct))
            connections.Remove(name, forgetConfig: true);
        _lastCheck.TryRemove(name, out _);
        _stale.TryRemove(name, out _);
        if (!keepError)
            _lastError.TryRemove(name, out _);
        _logger.LogInformation("Disconnected MCP server {Name}: {Reason}", name, reason);
    }

    // A server may ask the user questions only with its own grant; without it the bridge doesn't
    // say it can take them (lessons 29, 37).
    private McpClientOptions ClientOptions(string name, McpServerSettings settings) => new()
    {
        ClientInfo = new Implementation { Name = "mini-rockbot", Version = typeof(McpConnector).Assembly.GetName().Version?.ToString() ?? "0" },
        Capabilities = settings.AsksUser ? new ClientCapabilities { Elicitation = new ElicitationCapability { Form = new(), Url = new() } } : null,
        Handlers = new McpClientHandlers
        {
            ElicitationHandler = settings.AsksUser ? (request, ct) => operations.HandleElicitationAsync(name, request, ct) : null,
            NotificationHandlers =
            [
                new(NotificationMethods.ToolListChangedNotification, (_, _) =>
                {
                    _stale[name] = 0;
                    Wake();
                    return ValueTask.CompletedTask;
                }),
                // A watch's listen stream: its acknowledgement and its updates (TaskOperations.Watches.cs).
                new(NotificationMethods.SubscriptionsAcknowledgedNotification, (n, _) => operations.OnListenNotificationAsync(name, n)),
                new(NotificationMethods.ResourceUpdatedNotification, (n, _) => operations.OnListenNotificationAsync(name, n)),
                // A browser step the server asked the user for (-32042) is done.
                new(NotificationMethods.ElicitationCompleteNotification, (n, _) => urlSteps.OnCompleteAsync(name, n)),
            ],
        },
    };

    // Its own HttpClient with no overall timeout (the default is 100 seconds): each call's own
    // timeout, TimeoutSeconds, is what bounds it. Owned by the transport, disposed with the client.
    // A sign-in's connect passes its PendingSignIn; every other connect, null.
    internal HttpClientTransport CreateTransport(string name, McpServerSettings settings, PendingSignIn? signIn) =>
        new(new HttpClientTransportOptions
        {
            Endpoint = new Uri(settings.Url!),
            Name = name,
            // Per server (lesson 9): stateless servers misbehave under the wrong mode.
            TransportMode = settings.TransportMode?.ToLowerInvariant() switch
            {
                "sse" => HttpTransportMode.Sse,
                "streamable-http" or "streamable" or "http" => HttpTransportMode.StreamableHttp,
                _ => HttpTransportMode.AutoDetect,
            },
            AdditionalHeaders = settings.Headers.Count == 0 ? null : new Dictionary<string, string>(settings.Headers),
            OAuth = settings.UsesOAuth ? oauth.OptionsFor(name, settings, signIn) : null,
        },
        new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
        loggerFactory,
        ownsHttpClient: true);

    /// <summary>A connection failure, for the model: no headers, no URL query.</summary>
    internal static string Describe(Exception ex)
    {
        // The SDK wraps transport failures; the HTTP one inside says the most.
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case HttpRequestException { StatusCode: { } status }:
                    return $"the server answered HTTP {(int)status}";
                case HttpRequestException:
                    return "the server could not be reached";
                case OperationCanceledException or TimeoutException:
                    return "the server did not answer in time";
            }
        }
        return ex.Message;
    }

    private static async Task DisposeQuietlyAsync(IAsyncDisposable disposable)
    {
        try { await disposable.DisposeAsync(); }
        catch { /* Best-effort cleanup. */ }
    }
}
