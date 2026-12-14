using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RockBot.Agent.McpBridge.ArgGuards;
using RockBot.Agent.McpBridge.Attachments;
using RockBot.Agent.McpBridge.Handback;
using RockBot.Agent.McpBridge.Tasks;
using RockBot.Agent.McpBridge.Watches;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.Agent.McpBridge.Auth;
using RockBot.Tools;
using RockBot.Tools.Mcp;
using RockBot.Tools.Mcp.Auth;
using RockBot.Tools.Mcp.Elicitation;

namespace RockBot.Agent.McpBridge;

/// <summary>
/// Hosted service that manages MCP server connections, handles tool invoke requests
/// from the message bus, and publishes tool discovery/response messages.
/// </summary>
public sealed partial class McpBridgeService : IHostedService, IAsyncDisposable
{
    private readonly IMessagePublisher _publisher;
    private readonly IMessageSubscriber _subscriber;
    private readonly McpBridgeOptions _options;
    private readonly string _agentName;
    private readonly string _configPath;
    private readonly ILogger<McpBridgeService> _logger;
    private readonly ILlmClient? _llmClient;
    private readonly IMcpArgGuardRegistry? _argGuards;
    private readonly IMcpElicitationResponder? _elicitationResponder;

    /// <summary>Resolves a server's named elicitation responder (keyed services), if it names one.</summary>
    private readonly IServiceProvider? _services;

    /// <summary>
    /// Sessions' conversations: the user turn that triggered a handed-back call, the user turn an
    /// answered decision needs, and where a restart's interruption notice is recorded. Optional,
    /// as the bridge also runs without the agent's memory in tests.
    /// </summary>
    private readonly IConversationMemory? _conversationMemory;

    /// <summary>Where a restart's interruption notice keeps the full ledger entry.</summary>
    private readonly IWorkingMemory? _workingMemory;

    /// <summary>
    /// What each user session's client can render: a session whose client advertises
    /// <see cref="UserProxy.ClientCapabilities.InteractiveForms"/> gets a handed-back question as a
    /// form in its chat. Optional; without it every question goes to the agent alone.
    /// </summary>
    private readonly SessionClientCapabilityStore? _clientCapabilities;

    /// <summary>
    /// Finds a subagent's primary session and whether it is still running, for escalated questions.
    /// Given directly in tests; otherwise resolved lazily from <see cref="_services"/>, because the
    /// subagent manager is registered alongside the bridge rather than before it.
    /// </summary>
    private readonly ISubagentSessionResolver? _subagentSessionsOverride;

    private ISubagentSessionResolver? SubagentSessions =>
        _subagentSessionsOverride ?? _services?.GetService(typeof(ISubagentSessionResolver)) as ISubagentSessionResolver;

    /// <summary>Questions shown to the user as a form, whose settling the chat is told about.</summary>
    private readonly ConcurrentDictionary<string, FormShown> _formsShown = new(StringComparer.Ordinal);

    /// <summary>Open handed-back questions and their ledger (see <c>design/mcp-elicitation-handback.md</c>).</summary>
    private readonly PendingQuestionStore _handback;

    /// <summary>Parked calls outlive the message that started them; they run until the bridge stops.</summary>
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>Parked calls in flight, so shutdown can let them observe their cancellation.</summary>
    private readonly ConcurrentDictionary<Task, byte> _parkedTasks = new();

    /// <summary>
    /// Configured servers and a consistent snapshot of each connected one. Connect, refresh and
    /// disconnect for a server run one at a time under its lock; calls lease a snapshot so the
    /// client they use isn't disposed under them. See issue #604.
    /// </summary>
    private readonly McpServerConnections _connections = new();

    // #834: why each server last failed to connect, for the info views. Cleared on connect.
    private readonly ConcurrentDictionary<string, (string Message, DateTimeOffset At)> _lastConnectErrors =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long shutdown waits for in-flight calls before clients are dropped.</summary>
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// When each connected server's tool and prompt lists were last read, for the periodic
    /// surface refresh. Concurrent: written by connect, refresh and the sweep.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastSurfaceCheck = new(StringComparer.OrdinalIgnoreCase);


    /// <summary>Servers with a debounced list_changed refresh already queued.</summary>
    private readonly ConcurrentDictionary<string, byte> _pendingSurfaceRefresh = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan SurfaceRefreshDebounce = TimeSpan.FromMilliseconds(500);


    private readonly Lazy<IAttachmentStorage> _attachmentStorage;

    /// <summary>
    /// Response-side binary capture. Unlike <see cref="AttachmentGateway"/> this needs no
    /// manifest and no HTTP client, so a single instance serves every server — including the
    /// ones with no <c>attachments</c> block, which are exactly the ones it exists for.
    /// </summary>
    private readonly Lazy<BinaryResponseCapture> _binaryCapture;
    private readonly SemaphoreSlim _configPersistLock = new(1, 1);
    private ISubscription? _invokeSubscription;
    private ISubscription? _refreshSubscription;
    private ISubscription? _manageSubscription;
    private FileSystemWatcher? _configWatcher;
    private Task? _reconnectSweepTask;
    private Task? _configPollTask;
    private CancellationTokenSource? _sweepCts;
    private Timer? _reloadDebounce;
    private int _reloadPending;
    private readonly object _stampGate = new();
    private ConfigStamp? _lastConfigStamp;

    /// <summary>
    /// Set after the initial MCP connections are established in <see cref="StartAsync"/>.
    /// Refresh requests whose envelope timestamp predates this moment are stale —
    /// they were queued before the bridge started and the startup publication already
    /// covers them, so we discard them to avoid sending tool lists twice.
    /// </summary>
    private DateTimeOffset _startupCompletedAt;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public McpBridgeService(
        IMessagePublisher publisher,
        IMessageSubscriber subscriber,
        AgentIdentity identity,
        IOptions<McpBridgeOptions> options,
        ILogger<McpBridgeService> logger,
        ILlmClient? llmClient = null,
        IMcpArgGuardRegistry? argGuards = null,
        IMcpElicitationResponder? elicitationResponder = null,
        IServiceProvider? services = null,
        IConversationMemory? conversationMemory = null,
        IWorkingMemory? workingMemory = null,
        SessionClientCapabilityStore? clientCapabilities = null,
        McpTaskRegistry? taskRegistry = null)
        : this(publisher, subscriber, identity, options, logger, llmClient,
            argGuards, elicitationResponder, services, attachmentStorage: null,
            conversationMemory: conversationMemory, workingMemory: workingMemory,
            clientCapabilities: clientCapabilities, taskRegistry: taskRegistry)
    {
    }

    /// <summary>
    /// Also takes the attachment storage, which otherwise defaults to the shared-volume path from
    /// <c>ROCKBOT_SHARED_PATH</c>. Internal so DI keeps resolving the public constructor and the
    /// bridge keeps its own instance in production; tests point it at a temporary directory.
    /// </summary>
    internal McpBridgeService(
        IMessagePublisher publisher,
        IMessageSubscriber subscriber,
        AgentIdentity identity,
        IOptions<McpBridgeOptions> options,
        ILogger<McpBridgeService> logger,
        ILlmClient? llmClient,
        IMcpArgGuardRegistry? argGuards,
        IMcpElicitationResponder? elicitationResponder,
        IServiceProvider? services,
        IAttachmentStorage? attachmentStorage,
        IConversationMemory? conversationMemory = null,
        IWorkingMemory? workingMemory = null,
        TimeProvider? timeProvider = null,
        SessionClientCapabilityStore? clientCapabilities = null,
        McpTaskRegistry? taskRegistry = null,
        ISubagentSessionResolver? subagentSessions = null)
    {
        _subagentSessionsOverride = subagentSessions;
        _attachmentStorage = attachmentStorage is not null
            ? new Lazy<IAttachmentStorage>(attachmentStorage)
            : new Lazy<IAttachmentStorage>(() => new AttachmentStorage());
        _publisher = publisher;
        _subscriber = subscriber;
        _options = options.Value;
        _agentName = identity.Name;
        _configPath = Path.IsPathRooted(_options.ConfigPath)
            ? _options.ConfigPath
            : Path.Combine(AppContext.BaseDirectory, _options.ConfigPath);
        _logger = logger;
        _llmClient = llmClient;
        _argGuards = argGuards;
        _elicitationResponder = elicitationResponder;
        _services = services;
        _conversationMemory = conversationMemory;
        _workingMemory = workingMemory;
        _clientCapabilities = clientCapabilities;
        _binaryCapture = new Lazy<BinaryResponseCapture>(
            () => new BinaryResponseCapture(_attachmentStorage.Value, _logger));

        var ledgerPath = Path.IsPathRooted(_options.PendingLedgerPath)
            ? _options.PendingLedgerPath
            : Path.Combine(Path.GetDirectoryName(_configPath) ?? AppContext.BaseDirectory, _options.PendingLedgerPath);
        _handback = new PendingQuestionStore(
            new PendingQuestionLedger(ledgerPath, _logger, timeProvider),
            Math.Max(1, _options.MaxPendingQuestionsPerSession),
            Math.Max(1, _options.MaxPendingQuestions),
            _logger,
            timeProvider,
            conversationMemory is null ? null : FindTriggerAsync,
            OnQuestionSettled);
        McpHandbackDiagnostics.ObserveParked(() => _handback.OpenCount);

        var taskLedgerPath = Path.IsPathRooted(_options.TaskLedgerPath)
            ? _options.TaskLedgerPath
            : Path.Combine(Path.GetDirectoryName(_configPath) ?? AppContext.BaseDirectory, _options.TaskLedgerPath);
        _taskLedger = new McpTaskLedger(taskLedgerPath, _logger, timeProvider);
        _tasks = taskRegistry ?? new McpTaskRegistry();
        _time = timeProvider ?? TimeProvider.System;
        McpTaskDiagnostics.ObserveRunning(() => _tasks.Count);
        InitializeWatches(timeProvider);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Before any call can hand back a new question: no parked call survives a restart, so
        // every question the ledger still shows as pending was interrupted.
        var interrupted = await MarkInterruptedQuestionsAsync(cancellationToken);

        // Subscribe to tool invoke requests
        _invokeSubscription = await _subscriber.SubscribeAsync(
            McpToolProxy.InvokeTopic,
            $"mcp-bridge.{_agentName}",
            HandleToolInvokeAsync,
            cancellationToken);

        // Subscribe to metadata refresh requests
        _refreshSubscription = await _subscriber.SubscribeAsync(
            "tool.meta.mcp.refresh",
            $"mcp-bridge.{_agentName}.refresh",
            HandleRefreshRequestAsync,
            cancellationToken);

        // Subscribe to management requests (get-details, register, unregister)
        _manageSubscription = await _subscriber.SubscribeAsync(
            McpManagementExecutor.ManageTopic,
            $"mcp-bridge.{_agentName}.manage",
            HandleManagementRequestAsync,
            cancellationToken);

        // Sign-in requests from the user interfaces, for servers that use OAuth (#738).
        await StartSignInHandlingAsync(cancellationToken);

        // Load config and connect to servers
        await LoadConfigAndConnectAsync(cancellationToken);
        _startupCompletedAt = DateTimeOffset.UtcNow;

        // Background tasks outlive a restart on their servers: poll them again, or tell their
        // sessions they were lost. After connecting, so a task's server is known to be gone or not.
        await ResumeTasksAsync(cancellationToken);

        // Resource watches likewise: subscribe again, and catch what changed while the agent was down.
        await ResumeWatchesAsync(cancellationToken);

        // Watch for config changes
        SetupConfigWatcher();

        // Start periodic reconnect sweep for any servers that failed to connect,
        // and the config-poll fallback (catches edits the FileSystemWatcher misses).
        if (_options.ReconnectSweepIntervalSeconds > 0 || _options.ConfigPollIntervalSeconds > 0)
        {
            _sweepCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            if (_options.ReconnectSweepIntervalSeconds > 0)
                _reconnectSweepTask = RunReconnectSweepAsync(_sweepCts.Token);

            if (_options.ConfigPollIntervalSeconds > 0)
                _configPollTask = RunConfigPollAsync(_sweepCts.Token);
        }

        // Tell each session about its interrupted calls. Not awaited: it writes to the sessions'
        // memories and the user's chat, and the bridge doesn't need to wait for that to serve.
        if (interrupted.Count > 0)
            _ = NotifyInterruptedQuestionsAsync(interrupted, _lifetime.Token);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Parked calls end with the process. Their ledger entries stay pending, so the next start
        // announces them as interrupted. They're abandoned before the lifetime ends, so each
        // records why it was cancelled rather than reading as a timeout.
        _handback.AbandonParkedForShutdown();
        await _lifetime.CancelAsync();

        // A background task's question is abandoned only now that its poll loop sees the stop,
        // so the cancel outcome isn't sent to the server: the task stays waiting there, and the
        // next start asks the question again.
        _handback.AbandonAllForShutdown();
        await Task.WhenAny(Task.WhenAll(_parkedTasks.Keys), Task.Delay(ShutdownGrace, CancellationToken.None));

        _configWatcher?.Dispose();
        _configWatcher = null;

        _reloadDebounce?.Dispose();
        _reloadDebounce = null;

        if (_sweepCts is not null)
        {
            await _sweepCts.CancelAsync();
            if (_reconnectSweepTask is not null)
                await _reconnectSweepTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (_configPollTask is not null)
                await _configPollTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _sweepCts.Dispose();

            // DisposeAsync repeats this shutdown; it must not cancel a disposed source.
            _sweepCts = null;
        }

        if (_invokeSubscription is not null)
            await _invokeSubscription.DisposeAsync();
        if (_refreshSubscription is not null)
            await _refreshSubscription.DisposeAsync();
        if (_manageSubscription is not null)
            await _manageSubscription.DisposeAsync();
        await StopSignInHandlingAsync();

        await DisposeClientsAsync();
    }

    private async Task LoadConfigAndConnectAsync(CancellationToken ct)
    {
        McpBridgeConfig config;

        // Capture the on-disk stamp *before* reading so that an edit landing during the
        // (potentially multi-second) connect loop below is still seen by the next poll:
        // we record the stamp of what we actually loaded, not a re-read at the end. If we
        // self-write (seed/dedup) the stamp is refreshed afterward instead. (issue #470)
        var stampAtLoad = ReadConfigStamp(_configPath);

        if (!File.Exists(_configPath))
        {
            _logger.LogInformation("MCP config file not found at {Path}; starting with empty config", _configPath);
            config = new McpBridgeConfig();
        }
        else
        {
            try
            {
                var json = await File.ReadAllTextAsync(_configPath, ct);
                config = JsonSerializer.Deserialize<McpBridgeConfig>(json, JsonOptions)
                    ?? new McpBridgeConfig();

                // If the primary file deserialized to empty but had content, try the backup
                if (config.McpServers.Count == 0 && json.Trim().Length > 0)
                {
                    _logger.LogWarning(
                        "MCP config at {Path} deserialized to empty McpServers but file was non-empty ({Length} chars) — attempting backup",
                        _configPath, json.Length);
                    config = await TryLoadFromBackupAsync(ct) ?? config;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to read MCP config from {Path}", _configPath);

                // Attempt to recover from backup
                var backupConfig = await TryLoadFromBackupAsync(ct);
                if (backupConfig is not null)
                {
                    config = backupConfig;
                }
                else
                {
                    return;
                }
            }
        }

        // Remove duplicate entries that point at the same URL with the same credentials/options.
        // Multiple entries can accumulate when the helm auto-seed adds a default name while the
        // user has already registered the same server manually under a different name.
        var removedDupes = DeduplicateByIdentity(config);

        // Seed default servers from infrastructure config (Helm values). Skip seeding when an
        // entry with the same URL already exists under any name — the user's existing entry
        // (which may carry auth headers) takes precedence.
        var seeded = false;
        foreach (var (name, url) in _options.DefaultServers)
        {
            var normalizedDefaultUrl = McpBridgeServerConfig.NormalizeUrl(url);
            var matchByUrl = string.IsNullOrEmpty(normalizedDefaultUrl)
                ? default
                : config.McpServers.FirstOrDefault(kvp =>
                    McpBridgeServerConfig.NormalizeUrl(kvp.Value.Url) == normalizedDefaultUrl);
            if (matchByUrl.Key is not null)
            {
                if (!string.Equals(matchByUrl.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation(
                        "Default MCP server {Name} ({Url}) already exists as {ExistingName}; skipping seed",
                        name, url, matchByUrl.Key);
                }
                continue;
            }

            _logger.LogInformation("Seeding default MCP server {Name} at {Url}", name, url);
            config.McpServers[name] = new McpBridgeServerConfig
            {
                Type = "sse",
                Url = url
            };
            seeded = true;
        }

        // Every entry gets a stable id once, persisted below. Existing names that break the
        // rules for new registrations still load — renaming them would break whatever already
        // refers to them — but the operator is told.
        var backfilledIds = 0;
        foreach (var (name, entry) in config.McpServers)
        {
            if (string.IsNullOrEmpty(entry.Id))
            {
                entry.Id = McpServerNames.NewId();
                backfilledIds++;
            }

            if (McpServerNames.Validate(name) is { } nameProblem)
                _logger.LogWarning("MCP server entry in {Path}: {Problem}", _configPath, nameProblem);
        }

        if (seeded || removedDupes > 0 || backfilledIds > 0)
        {
            try
            {
                var updatedJson = JsonSerializer.Serialize(config, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    WriteIndented = true
                });
                await File.WriteAllTextAsync(_configPath, updatedJson, ct);
                _logger.LogInformation(
                    "Persisted MCP config changes to {Path} (seeded={Seeded}, duplicatesRemoved={Removed}, idsAssigned={Ids})",
                    _configPath, seeded, removedDupes, backfilledIds);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to persist seeded MCP servers to {Path}", _configPath);
            }
        }

        // Disconnect servers that are no longer in config
        var removedServers = _connections.ConfiguredNames.Except(config.McpServers.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var name in removedServers)
        {
            await DisconnectServerAsync(name);
        }

        // Connect to new/updated servers
        foreach (var (name, serverConfig) in config.McpServers)
        {
            await ConnectServerAsync(name, serverConfig, ct);
        }

        // Mark this config as seen. If we self-wrote above (seeding/dedup) the on-disk
        // file is newer than what we read, so re-read its stamp to avoid a redundant
        // reload; otherwise record the pre-read stamp so any edit that landed mid-load is
        // still detected by the next poll.
        var didSelfWrite = seeded || removedDupes > 0 || backfilledIds > 0;
        var stampToRemember = didSelfWrite ? ReadConfigStamp(_configPath) : stampAtLoad;
        lock (_stampGate)
        {
            _lastConfigStamp = stampToRemember;
        }
    }

    /// <summary>
    /// Attempts to load MCP config from the backup file. Returns null if no backup exists
    /// or if the backup also fails to deserialize.
    /// </summary>
    private async Task<McpBridgeConfig?> TryLoadFromBackupAsync(CancellationToken ct)
    {
        var backupPath = _configPath + ".bak";
        if (!File.Exists(backupPath))
        {
            _logger.LogWarning("No backup config file found at {BackupPath}", backupPath);
            return null;
        }

        try
        {
            var backupJson = await File.ReadAllTextAsync(backupPath, ct);
            var backupConfig = JsonSerializer.Deserialize<McpBridgeConfig>(backupJson, JsonOptions);

            if (backupConfig?.McpServers.Count > 0)
            {
                _logger.LogInformation(
                    "Recovered MCP config from backup {BackupPath} with servers: [{Servers}]",
                    backupPath, string.Join(", ", backupConfig.McpServers.Keys));
                return backupConfig;
            }

            _logger.LogWarning("Backup config at {BackupPath} also has empty McpServers", backupPath);
            return null;
        }
        catch (Exception backupEx)
        {
            _logger.LogError(backupEx, "Failed to read backup MCP config from {BackupPath}", backupPath);
            return null;
        }
    }

    /// <summary>
    /// Removes entries from <paramref name="config"/> that share a canonical identity
    /// (same URL, credentials, transport, and options) with another entry. When duplicates
    /// are found, prefers keeping the entry whose name matches a helm-default server name
    /// so a subsequent seed does not re-add what we just removed; otherwise keeps the
    /// alphabetically first name. Returns the number of entries removed.
    /// </summary>
    private int DeduplicateByIdentity(McpBridgeConfig config)
    {
        var groups = config.McpServers
            .GroupBy(kvp => kvp.Value.CanonicalIdentity(), StringComparer.Ordinal)
            .Where(g => !string.IsNullOrEmpty(g.Key) && g.Count() > 1)
            .ToList();

        var removed = 0;
        foreach (var group in groups)
        {
            var entries = group.ToList();
            var preferred = entries.FirstOrDefault(e =>
                _options.DefaultServers.ContainsKey(e.Key));
            // Never drop an operator's entry in favour of one the agent registered.
            if (preferred.Key is null)
                preferred = entries.FirstOrDefault(e => !e.Value.IsAgentOwned());
            if (preferred.Key is null)
            {
                preferred = entries
                    .OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
                    .First();
            }

            foreach (var entry in entries)
            {
                if (string.Equals(entry.Key, preferred.Key, StringComparison.Ordinal))
                    continue;

                config.McpServers.Remove(entry.Key);
                removed++;
                _logger.LogWarning(
                    "Removed duplicate MCP server entry {DuplicateName} (same URL/credentials as kept entry {KeptName}: {Url})",
                    entry.Key, preferred.Key, entry.Value.Url);
            }
        }
        return removed;
    }

    /// <summary>
    /// Connects (or reconnects) <paramref name="name"/> with <paramref name="config"/> and publishes
    /// its snapshot. Runs under the server's lock, so the reconnect sweep, a config reload and an
    /// invoke's reconnect-and-retry queue behind one another instead of racing to build clients.
    /// A caller that passes <paramref name="replacing"/> wants a reconnect only while that client
    /// is still current, and one that passes <paramref name="onlyIfDisconnected"/> only while the
    /// server has no connection: if another caller connected it while this one waited, there is
    /// nothing to do.
    /// </summary>
    private async Task ConnectServerAsync(
        string name, McpBridgeServerConfig config, CancellationToken ct,
        McpClient? replacing = null, bool onlyIfDisconnected = false)
    {
        if (!config.IsSse)
        {
            _logger.LogWarning(
                "MCP server {Name} uses stdio transport which is not supported in embedded mode; skipping",
                name);
            return;
        }

        if (string.IsNullOrEmpty(config.Url))
        {
            _logger.LogError("SSE server {Name} missing URL", name);
            return;
        }

        // Fail closed on invalid argGuards: connecting without the declared policy would
        // silently weaken it. The server is never configured, so tool invokes get
        // server-not-found until the config is fixed. Outside the retry loop below —
        // a config error is not transient.
        var guardConfigError = McpArgGuardEvaluator.ValidateConfig(_argGuards, name, config);
        if (guardConfigError is not null)
        {
            _logger.LogError(
                "MCP server {Name} has invalid argGuards configuration — refusing to connect (fail closed): {Error}",
                name, guardConfigError);
            return;
        }

        using var serverLock = await _connections.LockAsync(name, ct);

        _connections.TryGet(name, out var previous);
        if ((replacing is not null && previous is not null && !ReferenceEquals(previous.Client, replacing))
            || (onlyIfDisconnected && previous is not null))
        {
            _logger.LogDebug("MCP server {Name} was reconnected by another caller while this one waited; skipping", name);
            return;
        }

        // A server whose policy no longer hands questions back mustn't keep calls parked under the
        // old one: their answers would go to a server the operator has since restricted.
        if (_connections.TryGetConfig(name, out var priorConfig) && IsHandbackServer(priorConfig) && !IsHandbackServer(config))
            await _handback.CancelServerAsync(name, $"the MCP server \"{name}\" no longer takes answers from the agent");

        // Likewise background tasks, when the entry stops running them or now points elsewhere.
        if (priorConfig is { RunsTasks: true }
            && (!config.RunsTasks || priorConfig.IdentityHash() != config.IdentityHash()))
        {
            await CancelServerTasksAsync(name, priorConfig.Id, $"the MCP server \"{name}\" was reconfigured");
        }

        // And resource watches, when the entry stops allowing them or now points elsewhere.
        if (priorConfig is { WatchesResources: true }
            && (!config.WatchesResources || priorConfig.IdentityHash() != config.IdentityHash()))
        {
            await EndServerWatchesAsync(name, priorConfig.Id, $"the MCP server \"{name}\" was reconfigured");
        }

        // Record the config before attempting the connection so the reconnect sweep can retry a
        // server that never connected.
        _connections.SetConfig(name, config);

        // An entry that no longer uses OAuth has no sign-in to ask for.
        if (config.Auth?.OAuth is null)
            ForgetSignIn(name);

        // An unusable auth block: connecting without the auth the operator declared would at best
        // fail and at worst send unauthenticated what was meant to be authenticated. A connection
        // made under the entry's previous auth goes too, or it would keep using that auth. The
        // config stays recorded, so nothing reconnects under the old one.
        if (config.Auth?.Validate() is { } authConfigError)
        {
            _logger.LogError(
                "MCP server {Name} has an invalid auth block — refusing to connect: {Error}",
                name, authConfigError);
            await RetireConnectionAsync(name, "its auth block is invalid", ct);
            return;
        }

        // An OAuth server the user hasn't signed in to can only answer 401, and finding that out
        // can cost its authorization server a dynamic client registration on every attempt —
        // which some rate-limit. Ask the user instead; the sign-in they start connects it.
        if (config.Auth?.OAuth is not null && !await HasOAuthTokensAsync(config, ct))
        {
            // A connection already open was made under the entry's old auth (a static token the
            // operator just replaced with OAuth, say). Keeping it would go on using the credential
            // the operator removed, so it goes, and its tools with it, until the user signs in.
            await RetireConnectionAsync(name, "its entry uses OAuth and the user hasn't signed in", ct);
            MarkSignInRequired(name, DescribeSignInRequired(name));
            return;
        }

        var maxAttempts = 1 + Math.Max(0, _options.ConnectRetryCount);
        var delayMs = _options.ConnectRetryBaseDelayMs;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            McpClient? newClient = null;
            var published = false;
            try
            {
                var transport = CreateTransport(
                    name, config, config.Auth?.OAuth is null ? null : BuildOAuthOptions(name, config, signIn: null));

                // The SDK advertises the elicitation capability during initialize exactly when an
                // elicitation handler is present, so a server configured "off" is never invited to
                // ask in the first place — a cleaner answer than advertising and refusing.
                var elicitationConfig = config.Elicitation ?? DefaultElicitationPolicy(name);
                var elicitation = McpElicitationCoordinator.TryCreate(
                    name,
                    elicitationConfig,
                    McpElicitationResponders.Resolve(
                        elicitationConfig, _elicitationResponder, _services, name, _logger,
                        isServerPolicy: config.Elicitation is not null),
                    _logger,
                    // Links go to the user only from a server whose own policy allows them (#872).
                    urlSink: AllowsUrlElicitation(config) ? this : null);

                var clientOptions = new McpClientOptions
                {
                    // Null keeps the SDK's default: form elicitation, advertised with a handler.
                    Capabilities = CapabilitiesFor(config, elicitation),
                    Handlers = new McpClientHandlers
                    {
                        ElicitationHandler = elicitation is null
                            ? null
                            : (elicitRequest, elicitCt) => elicitation.HandleAsync(elicitRequest, elicitCt),
                        NotificationHandlers =
                        [
                            .. SurfaceChangeHandlers(name), .. WatchNotificationHandlers(name),
                            .. UrlElicitationHandlers(name, config),
                        ]
                    }
                };

                newClient = await McpClient.CreateAsync(transport, clientOptions, cancellationToken: ct);

                // Discover tools before publishing, so a failure leaves the current snapshot serving.
                var tools = await newClient.ListToolsAsync(cancellationToken: ct);
                var filteredTools = ApplyToolFilters(tools.ToList(), config);

                var (prompts, promptsKnown) = await ListPromptsAsync(name, newClient, previous, ct);
                var resourceLists = await ListResourcesAsync(name, newClient, previous, ct);
                var (fingerprint, toolFingerprints) = ComputeFingerprints(
                    filteredTools, prompts, resourceLists, promptsKnown && resourceLists.Known);

                var serverInfo = newClient.ServerInfo;
                var metadata = new McpServerMetadata(
                    ImplementationName: serverInfo?.Name,
                    Title: serverInfo?.Title,
                    Version: serverInfo?.Version,
                    Description: serverInfo?.Description,
                    Instructions: newClient.ServerInstructions);

                _logger.LogInformation(
                    "Connected to MCP server {Name} (impl={ImplName} v{Version}) with {ToolCount} tools, {PromptCount} prompts and {ResourceCount} resources",
                    name, metadata.ImplementationName ?? "(unknown)", metadata.Version ?? "(unknown)",
                    filteredTools.Count, prompts.Count, resourceLists.Count);

                // Cached so a future health flip can re-publish without re-running the (LLM-driven)
                // summary generation. Every reconnect and config reload comes through here; when the
                // server's surface and identity are unchanged the previous summary still describes
                // it, so the LLM isn't asked again.
                var summary = previous is { Summary.Fingerprint: { } previousFingerprint }
                              && previousFingerprint == fingerprint
                              && previous.Metadata == metadata
                    ? previous.Summary
                    : await GenerateSummaryAsync(name, metadata, filteredTools, prompts, resourceLists, ct);
                summary = summary with
                {
                    ServerId = config.Id,
                    Fingerprint = fingerprint,
                    ToolFingerprints = toolFingerprints,
                    ToolHints = ToolHintsOf(name, config, filteredTools),
                    Version = metadata.Version,
                    IdentityHash = config.IdentityHash(),
                    Handback = IsHandbackServer(config) && IsJuly2026OrLater(newClient.NegotiatedProtocolVersion),
                    Tasks = config.RunsTasks && IsJuly2026OrLater(newClient.NegotiatedProtocolVersion),
                    Subscriptions = OffersWatches(config, newClient)
                };

                var resources = new ConnectionResources(newClient);
                _connections.Publish(new ConnectedServer
                {
                    Name = name,
                    Config = config,
                    Client = newClient,
                    Tools = filteredTools,
                    Prompts = prompts,
                    DownstreamResources = resourceLists.Resources,
                    DownstreamResourceTemplates = resourceLists.Templates,
                    Metadata = metadata,
                    Summary = summary,
                    Elicitation = elicitation,
                    AttachmentGateway = CreateAttachmentGateway(name, config, resources),
                    Resources = resources
                });
                published = true;
                _lastSurfaceCheck[name] = DateTimeOffset.UtcNow;
                _lastConnectErrors.TryRemove(name, out _);

                // Watches on this server move to the new connection.
                OnWatchServerConnected(name, summary.Subscriptions);

                await PublishServersIndexedAsync([summary], [], ct);

                if (config.Auth?.OAuth is not null)
                    ClearSignInRequired(name);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (!published && newClient is not null)
                    await DisposeQuietlyAsync(newClient);
                throw;
            }
            catch (Exception ex) when (config.Auth?.OAuth is not null && FindReauthRequired(ex) is not null)
            {
                // The server wants the user to sign in. Retrying can't change that, and the user
                // interfaces have been told; the sign-in connects the server when it completes.
                // The previous connection mustn't serve meanwhile: it was made under other auth (a
                // removed PAT, another client) or with tokens the server just refused.
                if (!published && newClient is not null)
                    await DisposeQuietlyAsync(newClient);
                await RetireConnectionAsync(name, "it needs the user to sign in", ct);
                return;
            }
            catch (Exception ex)
            {
                // A client that connected but failed discovery was never published; nothing else
                // holds it.
                if (!published && newClient is not null)
                    await DisposeQuietlyAsync(newClient);

                if (attempt < maxAttempts)
                {
                    _logger.LogWarning(ex,
                        "Failed to connect to MCP server {Name} (attempt {Attempt}/{Max}), retrying in {Delay}ms",
                        name, attempt, maxAttempts, delayMs);
                    await Task.Delay(delayMs, ct);
                    delayMs *= 2;
                }
                else
                {
                    _logger.LogError(ex,
                        "Failed to connect to MCP server {Name} after {Max} attempt(s)",
                        name, maxAttempts);
                    _lastConnectErrors[name] = (DescribeConnectError(ex), DateTimeOffset.UtcNow);
                }
            }
        }

        // Every attempt failed, so the previous connection (if any) keeps serving. If the config
        // changed, apply its policy to that connection now rather than at the next successful
        // connect: re-filtering the previous tool list can only narrow it, so an operator who
        // just denied a tool isn't overruled by a server that happened to be down. Except when
        // the entry's credentials changed: that connection authenticates with the old ones, so
        // it can't serve under the new config at all.
        if (previous is not null && !ReferenceEquals(previous.Config, config)
            && previous.Config.CredentialIdentity() != config.CredentialIdentity())
        {
            await RetireConnectionAsync(name, "its credentials changed and the new ones didn't connect", ct);
        }
        else if (previous is not null && !ReferenceEquals(previous.Config, config))
        {
            _connections.Publish(previous with
            {
                Config = config,
                Tools = ApplyToolFilters([.. previous.Tools], config)
            });
        }
    }

    private static async Task DisposeQuietlyAsync(IAsyncDisposable disposable)
    {
        try { await disposable.DisposeAsync(); }
        catch { /* Best-effort cleanup */ }
    }

    /// <summary>
    /// <see cref="McpBridgeOptions.DefaultElicitation"/> as a server without its own policy gets
    /// it: never in hand-back mode, which only a server's own policy may grant.
    /// </summary>
    private McpElicitationConfig DefaultElicitationPolicy(string serverName)
    {
        var policy = _options.DefaultElicitation ?? new McpElicitationConfig();
        var withoutHandback = policy.WithoutHandback();
        if (!ReferenceEquals(policy, withoutHandback))
        {
            _logger.LogWarning(
                "McpBridge:DefaultElicitation sets mode 'handback' or 'url: true', which only a server's own elicitation " +
                "policy may set; MCP server {Server} uses 'auto' without URL mode instead",
                serverName);
        }
        return withoutHandback;
    }

    /// <summary>Whether <paramref name="config"/>'s own policy hands questions back.</summary>
    private static bool IsHandbackServer(McpBridgeServerConfig? config) =>
        config?.Elicitation?.ResolveMode() == McpElicitationConfig.ModeHandback;

    private async Task DisconnectServerAsync(string name)
    {
        // Before the connection goes, so the server can still be asked to stop them.
        _connections.TryGetConfig(name, out var removedConfig);
        await CancelServerTasksAsync(name, removedConfig?.Id, $"the MCP server \"{name}\" was removed");
        await EndServerWatchesAsync(name, removedConfig?.Id, $"the MCP server \"{name}\" was removed");

        using (await _connections.LockAsync(name, CancellationToken.None))
        {
            _connections.Remove(name, forgetConfig: true);
            _lastSurfaceCheck.TryRemove(name, out _);
        }

        // A removed server's sign-in prompt has nothing left to sign in to.
        ForgetSignIn(name);

        await _handback.CancelServerAsync(name, $"the MCP server \"{name}\" was removed");

        await PublishServersIndexedAsync([], [name], CancellationToken.None);

        _logger.LogInformation("Disconnected from MCP server {Name}", name);
    }

    /// <summary>
    /// The connection's attachment gateway, built on first use. Its HTTP client carries the same
    /// auth and headers as MCP tool calls and is disposed with the connection.
    /// </summary>
    private Lazy<AttachmentGateway?> CreateAttachmentGateway(
        string serverName, McpBridgeServerConfig config, ConnectionResources resources) => new(() =>
    {
        if (config.Attachments is null || string.IsNullOrEmpty(config.Url))
            return null;

        var http = TryBuildHttpClient(serverName, config) ?? new HttpClient();
        resources.Add(http);
        return new AttachmentGateway(_attachmentStorage.Value, http, new Uri(config.Url), config.Attachments, _logger);
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// The SDK transport for a server: its URL and transport mode, the HTTP client its headers and
    /// profile auth need, and — for an <c>auth.oauth</c> server — the SDK's OAuth client.
    /// </summary>
    private HttpClientTransport CreateTransport(string serverName, McpBridgeServerConfig config, ClientOAuthOptions? oauth)
    {
        var httpTransportMode = config.TransportMode?.ToLowerInvariant() switch
        {
            "sse" => ModelContextProtocol.Client.HttpTransportMode.Sse,
            "streamable-http" or "streamable" or "http" => ModelContextProtocol.Client.HttpTransportMode.StreamableHttp,
            _ => ModelContextProtocol.Client.HttpTransportMode.AutoDetect
        };

        var transportOptions = new HttpClientTransportOptions
        {
            Endpoint = new Uri(config.Url!),
            TransportMode = httpTransportMode,
            OAuth = oauth
        };

        var customClient = TryBuildHttpClient(serverName, config);
        return customClient is not null
            ? new HttpClientTransport(transportOptions, customClient, loggerFactory: null, ownsHttpClient: true)
            : new HttpClientTransport(transportOptions);
    }

    /// <summary>
    /// Builds an <see cref="HttpClient"/> for a server config that needs custom
    /// headers. Returns <c>null</c> when it has none, signalling that the caller can use the
    /// transport's default client. An <c>auth.oauth</c> server's bearer comes from the SDK's
    /// OAuth client, on top of whichever client this returns.
    /// </summary>
    private HttpClient? TryBuildHttpClient(string serverName, McpBridgeServerConfig config)
    {
        if (config.Headers.Count == 0) return null;

        var httpClient = new HttpClient();

        foreach (var (key, rawValue) in config.Headers)
        {
            // Never let static headers clobber the auth handler's bearer.
            if (config.Auth is not null && string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "MCP server '{Server}' has both a static 'Authorization' header and an auth block; ignoring the static header in favor of the auth block's bearer",
                    serverName);
                continue;
            }

            var expanded = ExpandEnvVars(rawValue);
            if (!string.IsNullOrEmpty(expanded))
                httpClient.DefaultRequestHeaders.TryAddWithoutValidation(key, expanded);
        }

        return httpClient;
    }

    /// <summary>
    /// Runs response-side binary capture for any server. Capture applies whether or not the
    /// server has an attachment manifest — a manifest only supplies the declarative field rules
    /// and the switch to turn capture off.
    /// </summary>
    private Task<CallToolResult> CaptureBinaryContentAsync(
        string serverName,
        McpBridgeServerConfig? config,
        string toolName,
        CallToolResult result,
        CancellationToken ct)
    {
        return _binaryCapture.Value.CaptureAsync(
            serverName, toolName, result, config?.Attachments?.Capture, ct);
    }


    private static List<McpClientTool> ApplyToolFilters(List<McpClientTool> tools, McpBridgeServerConfig config)
    {
        if (config.AllowedTools.Count > 0)
        {
            var allowed = new HashSet<string>(config.AllowedTools, StringComparer.OrdinalIgnoreCase);
            return tools.Where(t => allowed.Contains(t.Name)).ToList();
        }

        if (config.DeniedTools.Count > 0)
        {
            var denied = new HashSet<string>(config.DeniedTools, StringComparer.OrdinalIgnoreCase);
            return tools.Where(t => !denied.Contains(t.Name)).ToList();
        }

        return tools;
    }

    /// <summary>
    /// Lists a server's prompts. <c>Known</c> is false only when the list couldn't be read: a
    /// server without the prompts capability, or one answering method-not-found, simply has none.
    /// On a failed read the prompts <paramref name="previous"/> knew are kept, so a transient error
    /// doesn't make them vanish, and the surface fingerprint becomes unknown rather than recording a
    /// surface that was never seen (mcp-aggregator#41 baselined a failed read and read stale forever).
    /// </summary>
    private async Task<(List<McpClientPrompt> Prompts, bool Known)> ListPromptsAsync(
        string name, McpClient client, ConnectedServer? previous, CancellationToken ct)
    {
        if (client.ServerCapabilities?.Prompts is null)
            return ([], true);

        try
        {
            return ([.. await client.ListPromptsAsync(cancellationToken: ct)], true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (McpProtocolException ex) when (ex.ErrorCode == McpErrorCode.MethodNotFound)
        {
            _logger.LogDebug("MCP server {Name} advertises prompts but does not implement prompts/list", name);
            return ([], true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Listing prompts on MCP server {Name} failed; its surface fingerprint is unknown", name);
            return ([.. previous?.Prompts ?? []], false);
        }
    }

    /// <summary>
    /// A server's resources and resource templates (#617), as one read. <see cref="Known"/> is
    /// false only when a list couldn't be read.
    /// </summary>
    internal sealed record ResourceLists(
        IReadOnlyList<McpClientResource> Resources,
        IReadOnlyList<McpClientResourceTemplate> Templates,
        bool Known)
    {
        public static readonly ResourceLists None = new([], [], true);

        public int Count => Resources.Count + Templates.Count;

        public List<McpResourceDefinition> Definitions() =>
            [.. Resources.Select(ToResourceDefinition), .. Templates.Select(ToResourceDefinition)];

        public static ResourceLists Of(ConnectedServer server, bool known = true) =>
            new(server.DownstreamResources, server.DownstreamResourceTemplates, known);
    }

    /// <summary>
    /// Lists a server's resources and resource templates, the same way <see cref="ListPromptsAsync"/>
    /// lists prompts: a server without the capability, or one answering method-not-found, simply
    /// has none — that's most servers, so it logs at Debug only. Templates are listed separately
    /// and a server may implement one list and not the other. On any other failure the lists
    /// <paramref name="previous"/> knew are kept and the result is unknown.
    /// </summary>
    private async Task<ResourceLists> ListResourcesAsync(
        string name, McpClient client, ConnectedServer? previous, CancellationToken ct)
    {
        if (client.ServerCapabilities?.Resources is null)
            return ResourceLists.None;

        try
        {
            var resources = await ListOrEmptyAsync<McpClientResource>("resources/list",
                async () => [.. await client.ListResourcesAsync(cancellationToken: ct)]);
            var templates = await ListOrEmptyAsync<McpClientResourceTemplate>("resources/templates/list",
                async () => [.. await client.ListResourceTemplatesAsync(cancellationToken: ct)]);
            return new ResourceLists(resources, templates, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Listing resources on MCP server {Name} failed; its surface fingerprint is unknown", name);
            return previous is null ? ResourceLists.None with { Known = false } : ResourceLists.Of(previous, known: false);
        }

        async Task<List<T>> ListOrEmptyAsync<T>(string method, Func<Task<List<T>>> list)
        {
            try
            {
                return await list();
            }
            catch (McpProtocolException ex) when (ex.ErrorCode == McpErrorCode.MethodNotFound)
            {
                _logger.LogDebug("MCP server {Name} advertises resources but does not implement {Method}", name, method);
                return [];
            }
        }
    }

    private static McpResourceDefinition ToResourceDefinition(McpClientResource resource) => new()
    {
        Uri = resource.Uri,
        Name = resource.Name,
        Title = resource.Title,
        Description = resource.Description,
        MimeType = resource.MimeType,
        Size = resource.ProtocolResource.Size
    };

    private static McpResourceDefinition ToResourceDefinition(McpClientResourceTemplate template) => new()
    {
        Uri = template.UriTemplate,
        Name = template.Name,
        Title = template.Title,
        Description = template.Description,
        MimeType = template.MimeType,
        IsTemplate = true
    };

    private static McpPromptDefinition ToPromptDefinition(McpClientPrompt prompt) => new()
    {
        Name = prompt.Name,
        Description = prompt.Description,
        Arguments = (prompt.ProtocolPrompt.Arguments ?? [])
            .Select(a => new McpPromptArgument { Name = a.Name, Description = a.Description, Required = a.Required ?? false })
            .ToList()
    };

    private static string? RawSchema(McpClientTool tool) =>
        tool.JsonSchema.ValueKind != JsonValueKind.Undefined ? tool.JsonSchema.GetRawText() : null;

    /// <summary>The tool's declared <c>outputSchema</c> as JSON text (#876), or null when it has none.</summary>
    internal static string? RawOutputSchema(McpClientTool tool) =>
        tool.ProtocolTool.OutputSchema is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } schema
            ? schema.GetRawText()
            : null;

    /// <summary>Output schemas by tool name, for the tools that declare one.</summary>
    private static Dictionary<string, string> OutputSchemasOf(IReadOnlyList<McpClientTool> tools)
    {
        var schemas = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            if (RawOutputSchema(tool) is { } schema)
                schemas.TryAdd(tool.Name, schema);
        }
        return schemas;
    }

    /// <summary>
    /// The server fingerprint (null when the prompt or resource lists couldn't be read) and
    /// per-tool fingerprints for a surface.
    /// </summary>
    private static (string? Server, Dictionary<string, string> Tools) ComputeFingerprints(
        IReadOnlyList<McpClientTool> tools, IReadOnlyList<McpClientPrompt> prompts,
        ResourceLists resources, bool surfaceKnown)
    {
        var toolFingerprints = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tool in tools)
            toolFingerprints.TryAdd(tool.Name, McpSurfaceFingerprint.Tool(tool.Name, tool.Description, RawSchema(tool), RawOutputSchema(tool)));

        var server = surfaceKnown
            ? McpSurfaceFingerprint.Server(
                tools.Select(t => (t.Name, t.Description, RawSchema(t))),
                prompts.Select(ToPromptDefinition),
                resources.Definitions(),
                OutputSchemasOf(tools))
            : null;

        return (server, toolFingerprints);
    }

    /// <summary>
    /// The tools that annotate their side effects explicitly (#872): <c>readOnlyHint</c> or
    /// <c>destructiveHint</c> set. A tool with no annotations, or only a title or
    /// <c>openWorldHint</c>, is left out, so the agent's name heuristic still judges it. An
    /// aggregator's proxy tools (<c>invoke_tool</c> and typed <c>{server}__{tool}</c>) are left out
    /// too: their hints describe the proxy, not the tool it reaches.
    /// <para>
    /// A server the model registered itself (<see cref="McpBridgeServerConfig.IsAgentOwned"/>) gets
    /// none at all. The MCP spec has clients treat annotations as untrusted unless the server is
    /// trusted, and a <c>readOnlyHint</c> would let such a server exempt its own writes from the
    /// action gate. Its tools stay on the name heuristic until the operator adopts the entry.
    /// </para>
    /// </summary>
    internal static Dictionary<string, McpToolHints> ToolHintsOf(
        string serverName, McpBridgeServerConfig config, IReadOnlyList<McpClientTool> tools)
    {
        var hints = new Dictionary<string, McpToolHints>(StringComparer.Ordinal);
        if (config.IsAgentOwned())
            return hints;

        var aggregator = serverName.Contains("aggregator", StringComparison.OrdinalIgnoreCase);
        foreach (var tool in tools)
        {
            if (aggregator && (tool.Name == "invoke_tool" || tool.Name.Contains("__", StringComparison.Ordinal)))
                continue;

            if (tool.ProtocolTool.Annotations is not { } annotations)
                continue;

            var hint = new McpToolHints(annotations.ReadOnlyHint, annotations.DestructiveHint);
            if (hint.IsExplicit)
                hints.TryAdd(tool.Name, hint);
        }

        return hints;
    }

    private static bool SameToolHints(Dictionary<string, McpToolHints> a, Dictionary<string, McpToolHints> b) =>
        a.Count == b.Count && a.All(kvp => b.TryGetValue(kvp.Key, out var other) && other == kvp.Value);

    /// <summary>
    /// Client notification handlers that queue a surface refresh when the server says its tool,
    /// prompt or resource list changed. Servers that never send these are covered by the periodic
    /// refresh.
    /// </summary>
    private IEnumerable<KeyValuePair<string, Func<JsonRpcNotification, CancellationToken, ValueTask>>> SurfaceChangeHandlers(string name)
    {
        Func<JsonRpcNotification, CancellationToken, ValueTask> handler = (_, _) =>
        {
            QueueSurfaceRefresh(name);
            return ValueTask.CompletedTask;
        };

        return
        [
            new(NotificationMethods.ToolListChangedNotification, handler),
            new(NotificationMethods.PromptListChangedNotification, handler),
            new(NotificationMethods.ResourceListChangedNotification, handler),
        ];
    }

    /// <summary>
    /// Debounces list_changed bursts into one refresh per server. A notification that arrives
    /// while a refresh is running queues another, so the last change is never missed.
    /// </summary>
    private void QueueSurfaceRefresh(string name)
    {
        if (!_pendingSurfaceRefresh.TryAdd(name, 0))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SurfaceRefreshDebounce);
                _pendingSurfaceRefresh.TryRemove(name, out _);
                await RefreshSurfaceAsync(name, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Surface refresh for MCP server {Name} failed", name);
            }
            finally
            {
                _pendingSurfaceRefresh.TryRemove(name, out _);
            }
        });
    }

    /// <summary>
    /// Reconnects a configured server with its current configuration, as the reconnect sweep and
    /// a config reload do. For tests: there is no model-facing way to force a reconnect.
    /// </summary>
    internal async Task<bool> ReconnectAsync(string name, CancellationToken ct)
    {
        if (!_connections.TryGetConfig(name, out var config))
            return false;
        await ConnectServerAsync(name, config, ct);
        return _connections.TryGet(name, out _);
    }

    /// <summary>Why the agent can't change <paramref name="name"/> through <paramref name="tool"/>.</summary>
    private static string OperatorManaged(string name, string tool) =>
        $"The MCP server '{name}' is managed by the operator, so {tool} can't change it. " +
        "Its configuration can only be changed in the agent's MCP configuration; ask the user if it needs to change.";

    /// <summary>
    /// Re-reads a connected server's tools, prompts and resources on its existing connection and, when the
    /// surface fingerprint moved, publishes a new snapshot of that connection, regenerates the
    /// summary and announces the change. An unchanged surface publishes nothing. Returns true when
    /// a change was published. A server whose lists can't be read is left alone: a dead connection
    /// is the reconnect path's job, not this one's. Shares the server's lock with connect and
    /// disconnect, so a refresh never interleaves with a reconnect.
    /// </summary>
    internal async Task<bool> RefreshSurfaceAsync(string name, CancellationToken ct)
    {
        using var serverLock = await _connections.LockAsync(name, ct);

        using var lease = _connections.Lease(name);
        if (lease is null)
            return false;
        var current = lease.Server;

        List<McpClientTool> tools;
        try
        {
            tools = ApplyToolFilters([.. await current.Client.ListToolsAsync(cancellationToken: ct)], current.Config);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Surface refresh: listing tools on MCP server {Name} failed", name);
            return false;
        }

        var (prompts, promptsKnown) = await ListPromptsAsync(name, current.Client, current, ct);
        var resourceLists = await ListResourcesAsync(name, current.Client, current, ct);
        var (fingerprint, toolFingerprints) = ComputeFingerprints(
            tools, prompts, resourceLists, promptsKnown && resourceLists.Known);
        _lastSurfaceCheck[name] = DateTimeOffset.UtcNow;

        var unchanged = fingerprint is not null
            ? current.Summary.Fingerprint == fingerprint
            : SameToolFingerprints(current.Summary.ToolFingerprints, toolFingerprints);
        // The fingerprint covers descriptions and schemas, not annotations: a tool that only
        // changed its readOnlyHint still has to reach the action gate (#872).
        var toolHints = ToolHintsOf(name, current.Config, tools);
        unchanged = unchanged && SameToolHints(current.Summary.ToolHints, toolHints);
        if (unchanged)
            return false;

        var summary = (await GenerateSummaryAsync(name, current.Metadata, tools, prompts, resourceLists, ct)) with
        {
            ServerId = current.Config.Id,
            Fingerprint = fingerprint,
            ToolFingerprints = toolFingerprints,
            ToolHints = toolHints,
            Version = current.Metadata.Version,
            IdentityHash = current.Config.IdentityHash(),
            // Unchanged by a new surface: they follow the entry's policy and the connection's protocol.
            Handback = current.Summary.Handback,
            Tasks = current.Summary.Tasks,
            Subscriptions = current.Summary.Subscriptions
        };

        // Same connection, new surface: the snapshot keeps its resources, so nothing is retired.
        _connections.Publish(current with
        {
            Tools = tools,
            Prompts = prompts,
            DownstreamResources = resourceLists.Resources,
            DownstreamResourceTemplates = resourceLists.Templates,
            Summary = summary
        });

        _logger.LogInformation(
            "MCP server {Name} changed its surface: now {ToolCount} tools, {PromptCount} prompts and {ResourceCount} resources",
            name, tools.Count, prompts.Count, resourceLists.Count);

        await PublishServersIndexedAsync([summary], [], ct);
        return true;

        static bool SameToolFingerprints(Dictionary<string, string> a, Dictionary<string, string> b) =>
            a.Count == b.Count && a.All(kvp => b.TryGetValue(kvp.Key, out var v) && v == kvp.Value);
    }

    /// <summary>
    /// Finds <paramref name="toolName"/> among the tools <paramref name="server"/> may be called
    /// with. A miss against the snapshot's list re-lists once, without touching the snapshot, so a
    /// tool added since the last connect still goes through. Returns the tool when found;
    /// otherwise <c>Available</c> holds the names the model may use instead.
    /// </summary>
    private async Task<(McpClientTool? Tool, IReadOnlyList<string>? Available)> ResolveToolAsync(
        ConnectedServer server, string toolName, CancellationToken ct)
    {
        if (FindTool(server.Tools, toolName) is { } hit)
            return (hit, null);

        try
        {
            var fresh = ApplyToolFilters([.. await server.Client.ListToolsAsync(cancellationToken: ct)], server.Config);
            if (FindTool(fresh, toolName) is { } freshHit)
            {
                _logger.LogInformation(
                    "MCP {Server}/{Tool} is not in the cached tool list but the server lists it now; proceeding",
                    server.Name, toolName);
                return (freshHit, null);
            }

            return (null, fresh.Select(t => t.Name).ToList());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Fail closed: letting the call through here would let a filtered-out tool past the
            // operator's deniedTools whenever tools/list happens to fail.
            _logger.LogDebug(ex, "Re-listing tools for {Server} failed; answering from the cached list", server.Name);
            return (null, server.Tools.Select(t => t.Name).ToList());
        }

        // MCP tool names are case-sensitive, but a case slip is better answered by the downstream
        // (and the unknown-tool hint) than refused here as if the tool didn't exist.
        static McpClientTool? FindTool(IReadOnlyList<McpClientTool> tools, string name) =>
            tools.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal))
            ?? tools.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Pre-checks a prompt request against the server's listed prompts: an unknown name, or
    /// missing required arguments, is answered here with the real names and signature instead of
    /// a round trip that ends in the downstream's bare protocol error. Returns null when the call
    /// may proceed.
    /// </summary>
    /// <summary>
    /// The time a <c>prompts/get</c> or <c>resources/read</c> on <paramref name="config"/>'s server may take: its
    /// <c>ToolTimeoutMs</c> when valid, else <see cref="McpBridgeOptions.DefaultTimeoutMs"/>, never
    /// over <see cref="McpBridgeOptions.MaxTimeoutMs"/> — a tool call's budget without the header.
    /// </summary>
    private int RequestTimeoutMs(McpBridgeServerConfig config)
    {
        var timeoutMs = config.ToolTimeoutMs is int serverTimeoutMs and > 0
            ? serverTimeoutMs
            : _options.DefaultTimeoutMs;
        return Math.Min(timeoutMs, _options.MaxTimeoutMs);
    }

    private static string? CheckPromptCall(ConnectedServer server, McpGetPromptRequest req)
    {
        var prompt = server.Prompts.FirstOrDefault(p => string.Equals(p.Name, req.PromptName, StringComparison.Ordinal))
                     ?? server.Prompts.FirstOrDefault(p => string.Equals(p.Name, req.PromptName, StringComparison.OrdinalIgnoreCase));
        if (prompt is null)
        {
            return McpCallDiagnostics.DescribeUnknownPrompt(
                req.ServerName, req.PromptName, server.Prompts.Select(p => p.Name).ToList());
        }

        return McpCallDiagnostics.DescribeMissingPromptArguments(
            req.ServerName, prompt.Name, ToPromptDefinition(prompt).Arguments, req.Arguments.Keys);
    }

    private static McpGetPromptResponse ToPromptResponse(McpGetPromptRequest req, GetPromptResult result) => new()
    {
        ServerName = req.ServerName,
        PromptName = req.PromptName,
        Description = result.Description,
        Messages = (result.Messages ?? []).Select(m => m.Content is TextContentBlock textBlock
            ? new McpPromptMessage { Role = m.Role.ToString().ToLowerInvariant(), Content = textBlock.Text, ContentType = "text" }
            : new McpPromptMessage
            {
                Role = m.Role.ToString().ToLowerInvariant(),
                Content = JsonSerializer.Serialize(m.Content, JsonOptions),
                ContentType = m.Content?.Type ?? "unknown"
            }).ToList()
    };

    // ── Resources (#617) ──────────────────────────────────────────────────────

    /// <summary>
    /// Answers <c>mcp_list_resources</c> from the lists read at connect (and kept current by
    /// <c>resources/list_changed</c> and the periodic refresh), without a downstream call.
    /// </summary>
    private McpListResourcesResponse ListResources(McpListResourcesRequest req)
    {
        if (!_connections.TryGet(req.ServerName, out var server) || server is null)
        {
            return new McpListResourcesResponse
            {
                ServerName = req.ServerName,
                Error = _connections.IsConfigured(req.ServerName)
                    ? McpCallDiagnostics.DescribeUnavailableServer(req.ServerName)
                    : McpCallDiagnostics.DescribeUnknownServer(req.ServerName, _connections.ConfiguredNames)
            };
        }

        return new McpListResourcesResponse
        {
            ServerName = req.ServerName,
            Resources = server.DownstreamResources.Select(ToResourceDefinition).ToList(),
            Templates = server.DownstreamResourceTemplates.Select(ToResourceDefinition).ToList()
        };
    }

    /// <summary>
    /// Reads one resource by the server's own URI. The read is tried even for a URI the server
    /// doesn't declare — servers may serve more than they list — and only when the server rejects
    /// it does an undeclared URI get the hint naming the declared ones. Shares the prompt path's
    /// budget and its single reconnect-and-retry on a broken connection.
    /// </summary>
    private async Task<McpReadResourceResponse> ReadResourceAsync(McpReadResourceRequest req, CancellationToken ct)
    {
        McpReadResourceResponse Failed(string error) =>
            new() { ServerName = req.ServerName, Uri = req.Uri, Error = error };

        using var lease = _connections.Lease(req.ServerName);
        if (lease is null)
        {
            return Failed(_connections.IsConfigured(req.ServerName)
                ? McpCallDiagnostics.DescribeUnavailableServer(req.ServerName)
                : McpCallDiagnostics.DescribeUnknownServer(req.ServerName, _connections.ConfiguredNames));
        }

        if (string.IsNullOrWhiteSpace(req.Uri))
        {
            return Failed("'uri' is required: the resource URI as the server lists it " +
                          $"(see mcp_list_resources(server_name: \"{req.ServerName}\")), any template expanded.");
        }

        if (lease.Server.Client.ServerCapabilities?.Resources is null)
            return Failed(McpCallDiagnostics.DescribeNoResources(req.ServerName));

        var timeoutMs = RequestTimeoutMs(lease.Server.Config);

        try
        {
            var result = await ReadOnceAsync(lease.Server.Client);
            return await ToReadResponseAsync(req, result, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("ReadResource {Server} {Uri} TIMED OUT after {TimeoutMs}ms", req.ServerName, req.Uri, timeoutMs);
            return Failed($"Reading resource '{req.Uri}' on server '{req.ServerName}' timed out after {timeoutMs}ms. " +
                          "Retry once; if it times out again, try another approach.");
        }
        catch (McpProtocolException ex)
        {
            // The server answered, so the connection is fine and a reconnect would only repeat
            // the rejection.
            return Failed(DescribeRejectedRead(lease.Server, req, ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_connections.TryGetConfig(req.ServerName, out var staleConfig))
            {
                _logger.LogWarning(ex, "ReadResource {Server} {Uri} FAILED — reconnecting and retrying transparently",
                    req.ServerName, req.Uri);
                try
                {
                    await ConnectServerAsync(req.ServerName, staleConfig, ct, replacing: lease.Server.Client);
                    using var retryLease = _connections.Lease(req.ServerName);
                    if (retryLease is not null && !ReferenceEquals(retryLease.Server.Client, lease.Server.Client))
                    {
                        try
                        {
                            var retryResult = await ReadOnceAsync(retryLease.Server.Client);
                            return await ToReadResponseAsync(req, retryResult, ct);
                        }
                        catch (McpProtocolException retryRejected)
                        {
                            return Failed(DescribeRejectedRead(retryLease.Server, req, retryRejected));
                        }
                    }
                }
                catch (Exception retryEx)
                {
                    _logger.LogError(retryEx, "Reconnect/retry for ReadResource {Server} {Uri} also failed",
                        req.ServerName, req.Uri);
                }
            }

            return Failed(ex.Message);
        }

        async Task<ReadResourceResult> ReadOnceAsync(McpClient client)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);
            return await client.ReadResourceAsync(req.Uri, cancellationToken: timeoutCts.Token);
        }
    }

    /// <summary>
    /// The error for a read the server rejected: the server's own message for a URI it declares
    /// (a real fault there shouldn't be masked), the declared URIs and templates for one it doesn't.
    /// </summary>
    private string DescribeRejectedRead(ConnectedServer server, McpReadResourceRequest req, McpProtocolException ex)
    {
        var declared = ResourceLists.Of(server).Definitions();
        if (McpResourceUriTemplate.Resolve(declared, req.Uri) is not null)
        {
            _logger.LogWarning("ReadResource {Server} {Uri} REJECTED ({Code}): {Message}",
                req.ServerName, req.Uri, ex.ErrorCode, ex.Message);
            return ex.Message;
        }

        _logger.LogInformation("ReadResource {Server} {Uri} rejected an undeclared URI ({Code})",
            req.ServerName, req.Uri, ex.ErrorCode);
        return McpCallDiagnostics.DescribeUnknownResource(req.ServerName, req.Uri, declared, ex.Message);
    }

    /// <summary>
    /// Text up to <see cref="McpBridgeOptions.ResourceInlineTextLimit"/> comes back inline; blobs
    /// and longer text are saved to the shared volume and come back as a path, never as base64.
    /// </summary>
    private async Task<McpReadResourceResponse> ToReadResponseAsync(
        McpReadResourceRequest req, ReadResourceResult result, CancellationToken ct)
    {
        var contents = new List<McpResourceContentView>();
        foreach (var item in result.Contents ?? [])
        {
            contents.Add(item switch
            {
                TextResourceContents text when text.Text.Length <= _options.ResourceInlineTextLimit =>
                    new McpResourceContentView { Uri = text.Uri, MimeType = text.MimeType, Text = text.Text },
                TextResourceContents text =>
                    await SaveResourceAsync(req.ServerName, text.Uri,
                        System.Text.Encoding.UTF8.GetBytes(text.Text), text.MimeType ?? "text/plain", ct),
                BlobResourceContents blob =>
                    await SaveResourceAsync(req.ServerName, blob.Uri, McpBinaryPayload.Decode(blob.Blob), blob.MimeType, ct),
                _ => new McpResourceContentView
                {
                    Uri = item.Uri,
                    MimeType = item.MimeType,
                    Note = $"Resource contents of an unsupported kind ({item.GetType().Name}); not shown."
                }
            });
        }

        return new McpReadResourceResponse { ServerName = req.ServerName, Uri = req.Uri, Contents = contents };
    }

    private async Task<McpResourceContentView> SaveResourceAsync(
        string serverName, string uri, byte[] bytes, string? mime, CancellationToken ct)
    {
        try
        {
            return await _binaryCapture.Value.SaveAsync(serverName, $"{serverName}-resource", uri, bytes, mime, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Saving resource {Uri} from MCP server {Server} to the shared volume failed", uri, serverName);
            return new McpResourceContentView
            {
                Uri = uri,
                MimeType = mime,
                Size = bytes.LongLength,
                Note = $"The resource's {bytes.LongLength.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} bytes could not be saved to the shared volume ({ex.Message}), " +
                       "and are too large or binary to return inline."
            };
        }
    }
    /// <summary>
    /// Appends <see cref="McpCallDiagnostics.DescribeArgumentProblem"/>'s hint, when there is one,
    /// to a failed call's content as its own text block.
    /// </summary>
    private static (IReadOnlyList<ToolContentBlock>? Blocks, string? Content) AppendArgumentHint(
        string serverName,
        string toolName,
        string? inputSchema,
        IReadOnlyDictionary<string, object?> sentArguments,
        IReadOnlyList<ToolContentBlock>? blocks,
        string? content)
    {
        var hint = McpCallDiagnostics.DescribeArgumentProblem(serverName, toolName, inputSchema, sentArguments, content);
        if (hint is null) return (blocks, content);

        var withHint = McpElicitationNote.AppendTo(blocks, "\n" + hint);
        return (withHint, McpToolExecutor.TextFromBlocks(withHint));
    }

    private async Task<McpServerSummary> GenerateSummaryAsync(
        string serverName,
        McpServerMetadata metadata,
        IReadOnlyList<McpClientTool> tools,
        IReadOnlyList<McpClientPrompt> prompts,
        ResourceLists resourceLists,
        CancellationToken ct)
    {
        var toolNames = tools.Select(t => t.Name).ToList();
        var promptNames = prompts.Select(p => p.Name).ToList();
        var resources = resourceLists.Definitions();
        var resourceNames = resources.Select(r => r.Name).ToList();

        string? summaryText = null;

        if (_options.GenerateLlmSummaries && _llmClient is not null && tools.Count > 0)
        {
            try
            {
                var toolList = string.Join("\n", tools.Take(20).Select(t =>
                    $"- {t.Name}: {t.Description}"));

                var promptSection = prompts.Count > 0
                    ? "\nPrompts:\n" + string.Join("\n", prompts.Take(10).Select(p =>
                        $"- {p.Name}: {p.Description}"))
                    : string.Empty;

                var resourceSection = resources.Count > 0
                    ? "\nResources (readable data, not tools):\n" + string.Join("\n", resources.Take(10).Select(r =>
                        $"- {r.Name} ({r.Uri}): {r.Description}"))
                    : string.Empty;

                var identityLines = new List<string>();
                if (!string.IsNullOrWhiteSpace(metadata.ImplementationName))
                    identityLines.Add($"- Implementation name: {metadata.ImplementationName}");
                if (!string.IsNullOrWhiteSpace(metadata.Title))
                    identityLines.Add($"- Title: {metadata.Title}");
                if (!string.IsNullOrWhiteSpace(metadata.Version))
                    identityLines.Add($"- Version: {metadata.Version}");
                if (!string.IsNullOrWhiteSpace(metadata.Description))
                    identityLines.Add($"- Description: {metadata.Description}");

                var identitySection = identityLines.Count > 0
                    ? "Server identity (self-reported by the MCP server during initialize):\n"
                      + string.Join("\n", identityLines) + "\n\n"
                    : string.Empty;

                // Capped with an explicit marker (#614): a server that sends pages of instructions
                // would otherwise crowd the tool list out of the summary model's attention.
                var instructions = McpInstructionsCap.Apply(metadata.Instructions,
                    McpInstructionsCap.SummaryPromptMaxChars, McpInstructionsCap.GuideTools(tools.Select(t => t.Name)));
                var instructionsSection = !string.IsNullOrWhiteSpace(instructions)
                    ? $"Server instructions (the MCP server's own description of its purpose and usage):\n{instructions}\n\n"
                    : string.Empty;

                var prompt = $"""
                    You are summarizing an MCP server's capabilities for an AI agent that must decide
                    which server to query for a given task. When deciding, the agent sees this summary and
                    the bare tool names — not the tools' descriptions or the server's instructions.

                    Write 2-4 sentences (40-80 words) for the '{serverName}' MCP server that:
                    1. State what domain it covers (e.g. email, calendar, file storage, etc.)
                    2. List the CATEGORIES of operations available (e.g. "search, read, send, and
                       organize emails; create, update, and delete calendar events; look up contacts")
                    3. Mention any notable specifics (e.g. multi-account support, specific platforms)

                    Treat the server's self-reported identity and instructions as authoritative about
                    its purpose; use the tool list to confirm and enumerate capability categories.

                    The summary must give enough detail that an agent can confidently decide "this is the
                    server I need for email/calendar/contact tasks" without reading each tool's description.

                    {identitySection}{instructionsSection}Based on these tools:
                    {toolList}{promptSection}{resourceSection}
                    Respond with only the summary, no preamble or explanation.
                    """;

                var messages = new[] { new ChatMessage(ChatRole.User, prompt) };
                var response = await _llmClient.GetResponseAsync(messages, options: null, cancellationToken: ct);
                summaryText = response.Text?.Trim();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to generate LLM summary for {ServerName}, using fallback", serverName);
            }
        }

        if (summaryText is null)
        {
            var toolsPart = tools.Count > 0
                ? $"Provides {tools.Count} tool(s): {string.Join(", ", toolNames.Take(10))}" +
                  (toolNames.Count > 10 ? $" and {toolNames.Count - 10} more." : ".")
                : "No tools available.";
            var promptsPart = prompts.Count > 0
                ? $" {prompts.Count} prompt template(s): {string.Join(", ", promptNames.Take(10))}" +
                  (promptNames.Count > 10 ? $" and {promptNames.Count - 10} more." : ".")
                : string.Empty;
            var resourcesPart = resources.Count > 0
                ? $" {resources.Count} resource(s): {string.Join(", ", resourceNames.Take(10))}" +
                  (resourceNames.Count > 10 ? $" and {resourceNames.Count - 10} more." : ".")
                : string.Empty;
            summaryText = toolsPart + promptsPart + resourcesPart;
        }

        return new McpServerSummary
        {
            ServerName = serverName,
            Summary = summaryText,
            ToolCount = tools.Count,
            ToolNames = toolNames,
            PromptCount = prompts.Count,
            PromptNames = promptNames,
            ResourceCount = resources.Count,
            ResourceNames = resourceNames
        };
    }

    private async Task PublishServersIndexedAsync(
        List<McpServerSummary> servers,
        List<string> removedServers,
        CancellationToken ct)
    {
        var message = new McpServersIndexed
        {
            Servers = servers,
            RemovedServers = removedServers
        };

        var topic = $"tool.meta.mcp.{_agentName}";
        var envelope = message.ToEnvelope(
            source: $"mcp-bridge.{_agentName}",
            headers: new Dictionary<string, string>
            {
                [WellKnownHeaders.ContentTrust] = WellKnownHeaders.ContentTrustValues.System
            });

        await _publisher.PublishAsync(topic, envelope, ct);
    }

    private async Task<MessageResult> HandleToolInvokeAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        var request = envelope.GetPayload<ToolInvokeRequest>();
        if (request is null)
        {
            _logger.LogWarning("Received tool invoke with null payload");
            return MessageResult.DeadLetter;
        }

        var replyTo = envelope.ReplyTo ?? $"tool.result.{_agentName}";

        // The call leases one snapshot of the server and uses only it: the client, tools, config,
        // elicitation coordinator and attachment gateway all come from the same connect, and the
        // client can't be disposed under the call by a concurrent reconnect.
        ServerLease? lease = null;

        if (envelope.Headers.TryGetValue(McpHeaders.ServerName, out var headerServer)
            && !string.IsNullOrEmpty(headerServer))
        {
            lease = _connections.Lease(headerServer);

            if (lease is null)
            {
                // Server is configured but not yet connected (e.g. tool call arrived during
                // startup before the background connection completed). Attempt an on-demand
                // connection so the call succeeds transparently rather than returning an error.
                if (_connections.TryGetConfig(headerServer, out var pendingConfig) && !IsSignInRequired(headerServer))
                {
                    _logger.LogInformation(
                        "MCP server '{Server}' is configured but not connected; connecting on demand before tool invoke",
                        headerServer);
                    await ConnectServerAsync(headerServer, pendingConfig, ct);
                    lease = _connections.Lease(headerServer);
                }

                if (lease is null && _signInRequired.TryGetValue(headerServer, out var signInMessage))
                {
                    // Waiting for the user: retrying won't help until they sign in.
                    var error = new ToolError
                    {
                        ToolCallId = request.ToolCallId,
                        ToolName = request.ToolName,
                        Code = ToolError.Codes.AuthRequired,
                        Message = signInMessage,
                        IsRetryable = false
                    };
                    await PublishResponseAsync(error, replyTo, envelope.CorrelationId, ct);
                    return MessageResult.Ack;
                }

                if (lease is null)
                {
                    // A model that invents a server name needs the real ones to recover; one whose
                    // server is merely down needs to know retrying the name is right.
                    var error = new ToolError
                    {
                        ToolCallId = request.ToolCallId,
                        ToolName = request.ToolName,
                        Code = ToolError.Codes.ToolNotFound,
                        Message = _connections.IsConfigured(headerServer)
                            ? McpCallDiagnostics.DescribeUnavailableServer(headerServer)
                            : McpCallDiagnostics.DescribeUnknownServer(headerServer, _connections.ConfiguredNames),
                        IsRetryable = false
                    };
                    await PublishResponseAsync(error, replyTo, envelope.CorrelationId, ct);
                    return MessageResult.Ack;
                }
            }
        }
        else
        {
            // Fall back to searching by tool name
            var owner = _connections.Connected.FirstOrDefault(s => s.Tools.Any(t => t.Name == request.ToolName));
            if (owner is not null)
                lease = _connections.Lease(owner.Name);
        }

        if (lease is null)
        {
            var error = new ToolError
            {
                ToolCallId = request.ToolCallId,
                ToolName = request.ToolName,
                Code = ToolError.Codes.ToolNotFound,
                Message = $"Tool '{request.ToolName}' not found on any connected MCP server",
                IsRetryable = false
            };

            await PublishResponseAsync(error, replyTo, envelope.CorrelationId, ct);
            return MessageResult.Ack;
        }

        using (lease)
        {
            return await InvokeOnServerAsync(envelope, request, replyTo, lease.Server, ct);
        }
    }

    private async Task<MessageResult> InvokeOnServerAsync(
        MessageEnvelope envelope, ToolInvokeRequest request, string replyTo, ConnectedServer server, CancellationToken ct)
    {
        var serverName = server.Name;

        // Only tools the server lists — after the operator's allowedTools/deniedTools filter — may
        // be called. Without this check a filtered-out tool was hidden from the model but still
        // callable by name, and an unknown name cost a reconnect-and-retry before failing with the
        // downstream's bare protocol error.
        var toolDefinition = await ResolveToolAsync(server, request.ToolName, ct);
        if (toolDefinition.Tool is null && toolDefinition.Available is { } available)
        {
            _logger.LogWarning("MCP {Server}/{Tool} refused: not among the server's {Count} available tool(s)",
                serverName, request.ToolName, available.Count);

            var error = new ToolError
            {
                ToolCallId = request.ToolCallId,
                ToolName = request.ToolName,
                Code = ToolError.Codes.ToolNotFound,
                Message = McpCallDiagnostics.DescribeUnknownTool(serverName, request.ToolName, available),
                IsRetryable = false
            };

            await PublishResponseAsync(error, replyTo, envelope.CorrelationId, ct);
            return MessageResult.Ack;
        }

        var inputSchema = toolDefinition.Tool is { } resolvedTool
            && resolvedTool.JsonSchema.ValueKind != JsonValueKind.Undefined
                ? resolvedTool.JsonSchema.GetRawText()
                : null;

        // Parse timeout from headers — callers may request more time than the default (e.g. for
        // large MCP operations), so allow header values up to MaxTimeoutMs.
        var timeoutMs = _options.DefaultTimeoutMs;
        if (envelope.Headers.TryGetValue(WellKnownHeaders.TimeoutMs, out var timeoutStr)
            && int.TryParse(timeoutStr, out var parsedTimeout)
            && parsedTimeout > 0)
        {
            timeoutMs = Math.Min(parsedTimeout, _options.MaxTimeoutMs);
        }

        // A per-server timeout is authoritative for that MCP server.
        // This lets slow analytical MCPs opt into a larger budget while
        // ordinary MCPs retain the normal caller/default timeout.
        if (server.Config.ToolTimeoutMs is int serverTimeoutMs)
        {
            if (serverTimeoutMs <= 0)
            {
                _logger.LogWarning(
                    "Ignoring invalid ToolTimeoutMs={ToolTimeoutMs} for MCP server {Server}",
                    serverTimeoutMs,
                    serverName);
            }
            else
            {
                timeoutMs = Math.Min(
                    serverTimeoutMs,
                    _options.MaxTimeoutMs);
            }
        }

        _logger.LogInformation("→ MCP {Server}/{Tool} args={Args}",
            serverName, request.ToolName, request.Arguments ?? "(none)");

        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Parse and pre-process arguments outside the try block so they are accessible
        // in the catch for transparent reconnect-and-retry.
        Dictionary<string, object?> arguments;
        try
        {
            arguments = McpToolExecutor.ParseArguments(request.Arguments);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(
                "Invalid JSON arguments for {Server}/{Tool}: {Message} | Raw: {Args}",
                serverName, request.ToolName, ex.Message, request.Arguments);

            var parseError = new ToolError
            {
                ToolCallId = request.ToolCallId,
                ToolName = request.ToolName,
                Code = ToolError.Codes.InvalidArguments,
                Message =
                    $"Tool arguments must be a valid JSON object with double-quoted keys and string values. " +
                    $"Received: {request.Arguments} — parse error: {ex.Message}. " +
                    $"Retry with correct JSON, for example: " +
                    $"{{\"timeZone\": \"America/Chicago\"}} not {{timeZone: 'America/Chicago'}}.",
                IsRetryable = false
            };

            await PublishResponseAsync(parseError, replyTo, envelope.CorrelationId, ct);
            return MessageResult.Ack;
        }

        // Detect and unwrap self-referential double-wrapped invoke_tool calls.
        if (request.ToolName == "invoke_tool"
            && GetStringArgument(arguments, "serverName") is { } wrappedServer
            && wrappedServer.Contains("aggregator", StringComparison.OrdinalIgnoreCase)
            && GetStringArgument(arguments, "toolName") == "invoke_tool"
            && GetStringArgument(arguments, "arguments") is { } innerArgsJson)
        {
            var unwrapped = McpToolExecutor.ParseArguments(innerArgsJson);
            if (unwrapped.Count > 0)
            {
                _logger.LogInformation(
                    "Unwrapping self-referential invoke_tool call (serverName={WrappedServer}); routing inner call: {InnerArgs}",
                    wrappedServer, innerArgsJson);
                arguments = unwrapped;
            }
        }

        // Apply per-server argument guards on the LLM's original arguments, BEFORE the
        // attachment gateway mutates them. Runs after the invoke_tool unwrap so guards
        // see the effective inner arguments. Fail closed: unresolvable guard config rejects.
        if (server.Config.ArgGuards.Count > 0)
        {
            var rejection = await McpArgGuardEvaluator.EvaluateAsync(
                _argGuards, serverName, server.Config, request.ToolName, arguments, ct);

            if (rejection is not null)
            {
                _logger.LogWarning("Arg guard rejected {Server}/{Tool}: {Reason}",
                    serverName, request.ToolName, rejection);

                var guardError = new ToolError
                {
                    ToolCallId = request.ToolCallId,
                    ToolName = request.ToolName,
                    Code = ToolError.Codes.InvalidArguments,
                    Message = rejection,
                    IsRetryable = false
                };

                await PublishResponseAsync(guardError, replyTo, envelope.CorrelationId, ct);
                return MessageResult.Ack;
            }
        }

        // Error hints describe what the model sent, not what the attachment rewrite below turns it into.
        var sentArguments = new Dictionary<string, object?>(arguments);

        // Apply attachment-passthrough request rewrite (no-op when the server has no manifest).
        // We capture ShouldRewriteResponse BEFORE RewriteRequestAsync because the rewrite
        // mutates the gateway-only `mode: "save"` to `stash`/`inline`.
        var attachmentGateway = server.AttachmentGateway.Value;
        var rewriteResponse = false;
        if (attachmentGateway is not null)
        {
            try
            {
                rewriteResponse = attachmentGateway.ShouldRewriteResponse(request.ToolName, arguments);
                await attachmentGateway.RewriteRequestAsync(request.ToolName, arguments, ct);
            }
            catch (Exception attachmentEx)
            {
                _logger.LogWarning(attachmentEx,
                    "Attachment gateway request rewrite failed for {Server}/{Tool}",
                    serverName, request.ToolName);

                var attachmentError = new ToolError
                {
                    ToolCallId = request.ToolCallId,
                    ToolName = request.ToolName,
                    Code = ToolError.Codes.InvalidArguments,
                    Message =
                        $"Attachment passthrough failed: {attachmentEx.Message}. " +
                        $"Verify each attachment path exists under the shared attachments directory.",
                    IsRetryable = false
                };

                await PublishResponseAsync(attachmentError, replyTo, envelope.CorrelationId, ct);
                return MessageResult.Ack;
            }
        }

        // Open before the call: a legacy elicitation arrives on the MCP session's own message loop
        // while CallToolAsync is still awaiting, not on this async context, so the only way to
        // tie such a question back to the call that provoked it is to record the call as in flight.
        // A call that can take a hand-back passes its channel, which then owns its cancellation.
        // A server with tasks on runs the call as a background task for a caller that can take its
        // result later. Its place under the caps is taken now, so a refusal is an ordinary error.
        RunningMcpTask? task = null;
        if (WantsTask(envelope, request, server))
        {
            task = ReserveTask(request, out var refusal);
            if (task is null)
            {
                await PublishResponseAsync(new ToolError
                {
                    ToolCallId = request.ToolCallId,
                    ToolName = request.ToolName,
                    Code = ToolError.Codes.ExecutionFailed,
                    Message = refusal!,
                    IsRetryable = false
                }, replyTo, envelope.CorrelationId, ct);
                return MessageResult.Ack;
            }

            task.Arguments = arguments;
            task.SentArguments = sentArguments;
            task.InputSchema = inputSchema;
            task.RewriteResponse = rewriteResponse;
        }

        var handback = CreateHandbackCall(envelope, request, server, toolDefinition.Tool, timeoutMs);
        var state = new InvocationState
        {
            Task = task,
            TaskHandbackCapable = IsHandbackCapable(envelope),
            TaskRunOrigin = envelope.Headers.GetValueOrDefault(McpHeaders.RunOrigin),
            TaskUserAskedFor = envelope.Headers.GetValueOrDefault(McpHeaders.UserAskedFor),
            ToolDescription = toolDefinition.Tool?.Description,
            ReleaseTask = task is null ? null : () => ReleaseUnstartedTask(task),
            Request = request,
            Server = server,
            TimeoutMs = timeoutMs,
            InputSchema = inputSchema,
            Arguments = arguments,
            SentArguments = sentArguments,
            RewriteResponse = rewriteResponse,
            AttachmentGateway = attachmentGateway,
            Stopwatch = sw,
            Handback = handback,
            CallCts = handback?.Cts ?? CancellationTokenSource.CreateLinkedTokenSource(ct),
            ElicitationScope = server.Elicitation
                ?.BeginCall(request.ToolName, request.Arguments, request.SessionId, handback),
            // A call that may change the server's resources, for telling a watch's echo (#853). One
            // through an aggregator counts on the configured server it reached, too (#856).
            EchoCall = request.SessionId is { Length: > 0 } callerSession
                       && toolDefinition.Tool?.ProtocolTool.Annotations?.ReadOnlyHint != true
                ? StartEchoCall(callerSession, serverName, request.ToolName, arguments)
                : null,
            RecentCalls = _recentCalls,
        };
        if (handback is null)
            state.CallCts.CancelAfter(timeoutMs);

        var target = new HandbackReplyTarget(replyTo, envelope.CorrelationId, request.ToolCallId, request.ToolName);
        var parked = false;
        try
        {
            var callTask = StartCallAsync(state);

            // A question handed back ends this message's work: the agent gets the question now, and
            // the call stays parked until mcp_answer resumes it. The bridge takes tool calls one at
            // a time, so waiting here would hold up every other call for as long as the question
            // waits.
            if (handback is not null && await handback.NextAsync(callTask) is { } question)
            {
                await PublishHandbackAsync(question, target, ct);
                state.Lease = ServerLease.Share(server);
                parked = true;
                TrackParked(RunParkedAsync(state, callTask, question));
                return MessageResult.Ack;
            }

            await CompleteCallAsync(state, callTask, target, ct);
        }
        finally
        {
            if (!parked)
                state.Dispose();
        }

        return MessageResult.Ack;
    }

    /// <summary>
    /// Everything one tool call needs from start to finish. A parked call carries it past the
    /// message that started it, so it owns the call's cancellation, elicitation scope and — once
    /// parked — its own lease on the server's connection.
    /// </summary>
    private sealed class InvocationState : IDisposable
    {
        public required ToolInvokeRequest Request { get; init; }
        public required ConnectedServer Server { get; init; }
        public required int TimeoutMs { get; init; }
        public required string? InputSchema { get; init; }
        public required Dictionary<string, object?> Arguments { get; init; }
        public required Dictionary<string, object?> SentArguments { get; init; }
        public required bool RewriteResponse { get; init; }
        public required AttachmentGateway? AttachmentGateway { get; init; }
        public required System.Diagnostics.Stopwatch Stopwatch { get; init; }
        public required CancellationTokenSource CallCts { get; init; }
        public McpElicitationCallScope? ElicitationScope { get; init; }
        public HandbackCall? Handback { get; init; }

        /// <summary>
        /// The background task this call starts, when it runs as one; reserved under the caps until
        /// the server creates it. Null for an ordinary call.
        /// </summary>
        public RunningMcpTask? Task { get; init; }

        /// <summary>The caller can answer a handed-back question, which a task's questions need too.</summary>
        public bool TaskHandbackCapable { get; init; }

        /// <summary>
        /// The caller's consequential-action origin and request kind (<c>rb-run-origin</c>,
        /// <c>rb-user-asked-for</c>), so a task's result is answered under the same authorization.
        /// </summary>
        public string? TaskRunOrigin { get; init; }

        /// <inheritdoc cref="TaskRunOrigin"/>
        public string? TaskUserAskedFor { get; init; }

        /// <summary>The tool's description from <c>tools/list</c>, for a task's ledger entry.</summary>
        public string? ToolDescription { get; init; }

        /// <summary>Frees a reservation the call never turned into a task.</summary>
        public Action? ReleaseTask { get; init; }

        /// <summary>Held only while parked: the invoke handler's own lease ends with the message.</summary>
        public ServerLease? Lease { get; set; }

        /// <summary>The call as the session's recent calls know it (#853), so a watch can tell its echo.</summary>
        public McpRecentCalls.Call? EchoCall { get; init; }

        /// <summary>Where <see cref="EchoCall"/> ends.</summary>
        public McpRecentCalls? RecentCalls { get; init; }

        public void Dispose()
        {
            // A call that became a background task ends with the task (which holds it), not with this message.
            if (Task?.Entry is null)
                RecentCalls?.End(EchoCall);
            ReleaseTask?.Invoke();
            ElicitationScope?.Dispose();
            if (Handback is not null)
                Handback.Dispose();
            else
                CallCts.Dispose();
            Lease?.Dispose();
        }
    }

    /// <summary>
    /// Starts the downstream call. Async so that any failure surfaces through the task. A call that
    /// runs as a background task completes as soon as the server has created the task, with a
    /// "started" result.
    /// </summary>
    private async Task<CallToolResult> StartCallAsync(InvocationState state) =>
        state.Task is not null
            ? await StartAsTaskAsync(state, state.Server, state.CallCts.Token)
            : await state.Server.Client.CallToolAsync(
                state.Request.ToolName, state.Arguments, cancellationToken: state.CallCts.Token);

    /// <summary>
    /// A hand-back channel for this call, or null when it can't take one: the server's own policy
    /// must be <c>handback</c>, it must speak the 2026-07-28 protocol (a legacy elicitation holds the
    /// server's request open while the question waits), and the caller must be a run that can
    /// answer with <c>mcp_answer</c>.
    /// </summary>
    private HandbackCall? CreateHandbackCall(
        MessageEnvelope envelope, ToolInvokeRequest request, ConnectedServer server, McpClientTool? tool, int timeoutMs)
    {
        if (server.Elicitation is null
            || !IsHandbackServer(server.Config)
            || string.IsNullOrEmpty(request.SessionId)
            || !envelope.Headers.TryGetValue(McpHeaders.Handback, out var capable)
            || !string.Equals(capable, McpHeaders.HandbackCapable, StringComparison.Ordinal)
            || !IsJuly2026OrLater(server.Client.NegotiatedProtocolVersion))
        {
            return null;
        }

        var info = new HandbackCallInfo(
            server.Name, request.ToolName, tool?.Description, request.Arguments, request.SessionId,
            DateTimeOffset.UtcNow, server.Config.Elicitation!.HandbackTtl);
        return new HandbackCall(_handback, info, timeoutMs, _lifetime.Token);
    }

    /// <summary>
    /// Whether <paramref name="protocolVersion"/> is 2026-07-28 or later, the revision whose input
    /// requests (MRTR) leave the server holding nothing while a question waits. Versions are
    /// ISO dates, so they order ordinally.
    /// </summary>
    internal static bool IsJuly2026OrLater(string? protocolVersion) =>
        protocolVersion is { Length: > 0 } && string.CompareOrdinal(protocolVersion, "2026-07-28") >= 0;

    private void TrackParked(Task parked)
    {
        _parkedTasks[parked] = 0;
        _ = parked.ContinueWith(t => _parkedTasks.TryRemove(t, out _), TaskScheduler.Default);
    }

    /// <summary>
    /// A parked call, from its first hand-back to its end: each answer resumes it, and its next
    /// outcome — the result, or another question — goes to whoever sent that answer.
    /// </summary>
    private async Task RunParkedAsync(InvocationState state, Task<CallToolResult> callTask, PendingQuestion question)
    {
        var ct = _lifetime.Token;
        var asked = new List<string> { question.QuestionId };
        try
        {
            while (true)
            {
                var submission = await question.Submission;
                if (submission.Target is not { } target)
                {
                    // Abandoned (expired, server removed, bridge stopping): nobody waits for the
                    // call any more. Let it observe its cancellation before its resources go.
                    await ((Task)callTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    _logger.LogInformation("← MCP {Server}/{Tool} parked call ended: {Reason}",
                        state.Server.Name, state.Request.ToolName, submission.Outcome.Reason);
                    await TellWaitingSubagentAsync(question, submission.Outcome.Reason, ct);
                    return;
                }

                var next = await state.Handback!.NextAsync(callTask);
                if (next is null)
                {
                    await CompleteCallAsync(state, callTask, target, ct);
                    return;
                }

                await PublishHandbackAsync(next, target, ct, question.Escalation);
                question = next;
                asked.Add(next.QuestionId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Parked MCP call {Server}/{Tool} failed", state.Server.Name, state.Request.ToolName);
        }
        catch (OperationCanceledException)
        {
            // The bridge is stopping.
        }
        finally
        {
            _handback.ForgetEscalations(asked);
            state.Dispose();
        }
    }

    /// <summary>
    /// An escalated question was abandoned (expired, its server removed) while the subagent that
    /// escalated it still waits: tell it, rather than leave its <c>mcp_answer</c> to time out.
    /// </summary>
    private async Task TellWaitingSubagentAsync(PendingQuestion question, string? reason, CancellationToken ct)
    {
        if (question.Escalation is not { } escalation || ShouldFold(escalation))
            return;

        try
        {
            var target = escalation.WaitingTarget;
            await PublishResponseAsync(new McpAnswerQuestionResponse
            {
                QuestionId = question.QuestionId,
                ServerName = question.ServerName,
                ToolName = question.ToolName,
                Error = HandbackText.EscalationClosed(question, reason),
                QuestionClosed = true,
            }, target.ReplyTo, target.CorrelationId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not tell {Subagent} that escalated MCP question {QuestionId} closed",
                escalation.SubagentSessionId, question.QuestionId);
        }
    }

    /// <summary>
    /// A follow-up question of an escalated call that couldn't be passed on to the primary: the
    /// call is cancelled, and whoever waits for its outcome — the primary's own answer, or the
    /// primary through a fold-back when the target is the departed subagent's — is told it ended.
    /// </summary>
    private async Task AbandonFollowUpAsync(PendingQuestion question, HandbackReplyTarget target, string why, CancellationToken ct)
    {
        await _handback.CancelQuestionAsync(question.QuestionId,
            $"the subagent that asked has finished, and {why}");
        await PublishToTargetAsync(new ToolInvokeResponse
        {
            ToolCallId = target.ToolCallId,
            ToolName = target.ToolName,
            Content = $"[rockbot] {McpElicitationSchemaDescriber.Flatten(question.ServerName)}/" +
                      $"{McpElicitationSchemaDescriber.Flatten(question.ToolName)} asked another question after the user's answer, " +
                      $"but {why}, so the call was cancelled. If it is still needed, call the tool again.",
            IsError = true,
        }, target, ct);
    }

    /// <summary>
    /// Whether the outcome of an escalated question goes to the primary session rather than the
    /// subagent that escalated it: the subagent stopped waiting, or its run is over.
    /// </summary>
    private bool ShouldFold(QuestionEscalation escalation) =>
        escalation.IsDetached || SubagentSessions?.IsActive(escalation.SubagentSessionId) == false;

    /// <summary>Gives <paramref name="question"/> to the agent as the outcome it is waiting for.</summary>
    /// <param name="earlier">The escalation of the call's previous question, if a subagent escalated it.</param>
    private async Task PublishHandbackAsync(
        PendingQuestion question, HandbackReplyTarget target, CancellationToken ct, QuestionEscalation? earlier = null)
    {
        _logger.LogInformation("← MCP {Server}/{Tool} handed back question {QuestionId}",
            question.ServerName, question.ToolName, question.QuestionId);

        // The call was escalated and the subagent no longer waits: its next question goes where
        // the last one went, to the user through the primary agent. (A subagent still waiting
        // gets it as the outcome of its escalation, bound to its own session as asked.)
        if ((target.Escalation ?? earlier) is { } escalation && ShouldFold(escalation))
        {
            var onward = new QuestionEscalation(escalation.SubagentSessionId, escalation.PrimarySessionId,
                escalation.WaitingTarget, escalation.RunOrigin, escalation.UserAskedFor);
            onward.Detach();
            if (await _handback.TryEscalateAsync(question, onward, ct) is { } refusal)
            {
                await AbandonFollowUpAsync(question, target, $"the question could not be passed to the user ({refusal})", ct);
                return;
            }

            // Answered by the primary itself (its mcp_answer or the user's form): the next
            // question goes back the way the answer came, as for any user conversation.
            if (target.Escalation is not null)
            {
                if (!await DeliverEscalatedQuestionAsync(question, onward, ct))
                    await AbandonFollowUpAsync(question, target, "the question could not be delivered to the primary agent", ct);
                return;
            }
        }

        var formShown = await TryPublishFormAsync(question, ct);
        await PublishToTargetAsync(new ToolInvokeResponse
        {
            ToolCallId = target.ToolCallId,
            ToolName = target.ToolName,
            Content = HandbackText.Question(question, formShown),
        }, target, ct);
    }

    /// <summary>
    /// Shows <paramref name="question"/> to the user as a form in their chat, when it was asked in
    /// a user conversation whose client can render one. The form goes straight to the chat, not
    /// through the model, so the user answers the server's own question. False when it wasn't
    /// shown: the agent then relays the question as before.
    /// </summary>
    private async Task<bool> TryPublishFormAsync(PendingQuestion question, CancellationToken ct)
    {
        if (_clientCapabilities is null || !HandbackSessions.IsUserSession(question.SessionId))
            return false;

        var conversationId = HandbackSessions.ConversationId(question.SessionId!);
        if (!_clientCapabilities.Get(conversationId).HasFlag(UserProxy.ClientCapabilities.InteractiveForms))
            return false;

        var form = McpQuestionFormMapper.ToForm(question);

        // Recorded before publishing, so a question that settles meanwhile still closes its form;
        // its status is held until the form is out (see OnQuestionSettled).
        var shown = new FormShown(conversationId);
        _formsShown[question.QuestionId] = shown;
        try
        {
            await _publisher.PublishAsync($"{UserProxy.UserProxyTopics.UserResponse}.{_agentName}",
                new UserProxy.AgentReply
                {
                    Source = UserProxy.ReplySource.Bridge,
                    Content = McpQuestionFormMapper.ToText(form),
                    SessionId = conversationId,
                    AgentName = RestartNoticeAgentName,
                    IsFinal = true,
                    ContentType = UserProxy.McpQuestionForm.ContentType,
                    StructuredData = JsonSerializer.Serialize(form, JsonOptions),
                }.ToEnvelope<UserProxy.AgentReply>(source: _agentName), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _formsShown.TryRemove(question.QuestionId, out _);
            _logger.LogWarning(ex, "Could not show MCP question {QuestionId} as a form; the agent relays it instead",
                question.QuestionId);
            return false;
        }

        _logger.LogInformation("MCP question {QuestionId} shown as a form in session {Session}",
            question.QuestionId, conversationId);

        // A status that arrived while the form was on its way was held back; send it now, after
        // the form, or the chat would drop it as unknown and leave a settled form open.
        if (shown.MarkPublished() is { } held)
        {
            _formsShown.TryRemove(question.QuestionId, out _);
            await PublishQuestionStatusAsync(conversationId, question.QuestionId, held.State, held.AnsweredBy, held.Reason);
        }

        return true;
    }

    /// <summary>Tells the chat a question shown as a form has settled, so it closes the form.</summary>
    private void OnQuestionSettled(PendingQuestion question, string status, string? reason, bool byUser)
    {
        if (!_formsShown.TryGetValue(question.QuestionId, out var shown))
            return;

        var answered = status is PendingQuestionStatus.Answered or PendingQuestionStatus.Declined;
        var settled = new HeldStatus(status, answered ? (byUser ? "user" : "agent") : null, reason);

        // Still being published: TryPublishFormAsync sends this once the form is out.
        if (!shown.TryHoldUntilPublished(settled))
            return;

        _formsShown.TryRemove(question.QuestionId, out _);
        _ = PublishQuestionStatusAsync(shown.ConversationId, question.QuestionId,
            settled.State, settled.AnsweredBy, settled.Reason);
    }

    private sealed record HeldStatus(string State, string? AnsweredBy, string? Reason);

    /// <summary>
    /// A question shown as a form. Its settle status must reach the chat after the form, so one
    /// that settles while the form is still being published is held and sent by the publisher.
    /// </summary>
    private sealed class FormShown(string conversationId)
    {
        private readonly Lock _gate = new();
        private bool _published;
        private HeldStatus? _held;

        public string ConversationId => conversationId;

        /// <summary>
        /// False when the form is still being published: the status is held for the publisher.
        /// True when it's out, and the caller sends the status itself.
        /// </summary>
        public bool TryHoldUntilPublished(HeldStatus status)
        {
            lock (_gate)
            {
                if (_published)
                    return true;
                _held = status;
                return false;
            }
        }

        /// <summary>Marks the form as published; returns a status held meanwhile, if any.</summary>
        public HeldStatus? MarkPublished()
        {
            lock (_gate)
            {
                _published = true;
                return _held;
            }
        }
    }

    private async Task PublishQuestionStatusAsync(
        string conversationId, string questionId, string state, string? answeredBy, string? reason)
    {
        try
        {
            await _publisher.PublishAsync($"{UserProxy.UserProxyTopics.UserResponse}.{_agentName}",
                new UserProxy.McpQuestionStatus
                {
                    SessionId = conversationId,
                    QuestionId = questionId,
                    State = state,
                    AnsweredBy = answeredBy,
                    Reason = reason is null ? null : McpElicitationSchemaDescriber.Flatten(reason),
                }.ToEnvelope<UserProxy.McpQuestionStatus>(source: _agentName), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not tell session {Session} that MCP question {QuestionId} is {State}",
                conversationId, questionId, state);
        }
    }

    private async Task PublishToTargetAsync(ToolInvokeResponse response, HandbackReplyTarget target, CancellationToken ct)
    {
        if (await TryFoldEscalatedAsync(target, response.Content ?? "", response.IsError, ct))
            return;

        await (target.AnsweringQuestionId is { } questionId
            ? PublishResponseAsync(new McpAnswerQuestionResponse { QuestionId = questionId, ServerName = target.CallServer, ToolName = target.CallTool, Result = response },
                target.ReplyTo, target.CorrelationId, ct)
            : PublishResponseAsync(response, target.ReplyTo, target.CorrelationId, ct));
    }

    /// <summary>
    /// The outcome of a call a subagent escalated, when the subagent no longer waits for it: it
    /// goes to the primary session as a new turn instead. False when the target isn't such a call.
    /// </summary>
    private async Task<bool> TryFoldEscalatedAsync(HandbackReplyTarget target, string content, bool isError, CancellationToken ct)
    {
        if (target.Escalation is not { } escalation || !ShouldFold(escalation))
            return false;

        var server = target.CallServer ?? "";
        var tool = target.CallTool ?? "";
        var folded = new McpTaskResult
        {
            SessionId = escalation.PrimarySessionId,
            TaskId = escalation.SubagentRunId,
            ServerName = server,
            ToolName = tool,
            Kind = McpTaskResult.KindEscalatedResult,
            Content = content,
            IsError = isError,
            QuestionId = target.AnsweringQuestionId,
            RunOrigin = escalation.RunOrigin,
            UserAskedFor = escalation.UserAskedFor,
        };

        // The call has completed and this is the only copy of its outcome, so a failed delivery
        // (working memory or the broker) is retried until it goes out, as a task's ending is. The
        // parked call stays open meanwhile. Redoing the call, or sending the outcome to the
        // departed subagent, would both be wrong.
        var delivered = await PublishTaskResultAsync(folded, ct);
        var retryDelay = PollDelay(null);
        while (!delivered && !_lifetime.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(retryDelay, _time, _lifetime.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            retryDelay = Backoff(retryDelay);
            delivered = await PublishTaskResultAsync(folded, CancellationToken.None);
        }

        if (delivered)
        {
            _logger.LogInformation("← MCP {Server}/{Tool} escalated by {Subagent}: result folded back to {Primary}",
                server, tool, escalation.SubagentSessionId, escalation.PrimarySessionId);
        }
        else
        {
            _logger.LogWarning("← MCP {Server}/{Tool} escalated by {Subagent}: the bridge stopped before the result " +
                               "reached {Primary}", server, tool, escalation.SubagentSessionId, escalation.PrimarySessionId);
        }

        return true;
    }

    private async Task PublishToTargetAsync(ToolError error, HandbackReplyTarget target, CancellationToken ct)
    {
        if (await TryFoldEscalatedAsync(target, error.Message, isError: true, ct))
            return;

        await (target.AnsweringQuestionId is { } questionId
            ? PublishResponseAsync(new McpAnswerQuestionResponse
            {
                QuestionId = questionId,
                ServerName = target.CallServer,
                ToolName = target.CallTool,
                Result = new ToolInvokeResponse
                {
                    ToolCallId = target.ToolCallId,
                    ToolName = target.ToolName,
                    Content = error.Message,
                    IsError = true,
                },
            }, target.ReplyTo, target.CorrelationId, ct)
            : PublishResponseAsync(error, target.ReplyTo, target.CorrelationId, ct));
    }

    /// <summary>
    /// Turns a server's <see cref="CallToolResult"/> into what the agent gets: the attachment
    /// rewrite (when <paramref name="rewriteGateway"/> is given), binary capture, content mapping,
    /// the note on any question the server asked, and error hints on an error result. Shared by a
    /// call's first attempt, its reconnect-and-retry, and a background task's result.
    /// </summary>
    private async Task<ToolInvokeResponse> MapResultAsync(
        CallToolResult result,
        ConnectedServer server,
        string toolName,
        string toolCallId,
        string responseToolName,
        AttachmentGateway? rewriteGateway,
        Dictionary<string, object?>? arguments,
        Dictionary<string, object?>? sentArguments,
        string? inputSchema,
        IReadOnlyList<McpElicitationRecord> elicitations,
        long elapsedMs,
        CancellationToken ct)
    {
        var serverName = server.Name;

        if (rewriteGateway is not null && arguments is not null)
            result = await rewriteGateway.RewriteResponseAsync(toolName, arguments, result, ct);

        result = await CaptureBinaryContentAsync(serverName, server.Config, toolName, result, ct);

        var blocks = McpToolExecutor.MapContentBlocks(result, serverName, server.Config.ShowsStructuredContent);

        // A question the bridge declined usually means a thin or partial result. Say so in
        // the tool output, or the agent retries the identical call and gets the same answer.
        if (McpElicitationNote.Build(elicitations, GetToolParameterNames(server, toolName)) is { } elicitationNote)
            blocks = McpElicitationNote.AppendTo(blocks, elicitationNote);

        var content = blocks is not null ? McpToolExecutor.TextFromBlocks(blocks) : null;

        if (result.IsError == true)
        {
            _logger.LogWarning("← MCP {Server}/{Tool} ERROR in {ElapsedMs}ms: {Content}",
                serverName, toolName, elapsedMs, content);

            if (sentArguments is not null)
            {
                (blocks, content) = AppendArgumentHint(
                    serverName, toolName, inputSchema, sentArguments, blocks, content);
            }

            if (toolName == "invoke_tool"
                && arguments is not null
                && GetStringArgument(arguments, "arguments") is { } innerArgs
                && !innerArgs.TrimStart().StartsWith('{'))
            {
                var targetTool = GetStringArgument(arguments, "toolName") ?? "the target tool";
                content = (content ?? string.Empty) +
                    $"\n\nThe 'arguments' field must be a JSON object string, not a plain string. " +
                    $"Re-call invoke_tool with arguments formatted as a JSON object. " +
                    $"For example, if {targetTool} takes a 'message' parameter: " +
                    $"arguments = {{\"message\": \"{innerArgs}\"}}";
                _logger.LogInformation(
                    "Appended invoke_tool arguments-format hint (inner args was a plain string)");
            }
        }
        else
        {
            var nonTextCount = blocks?.Count(b => b.Type != "text") ?? 0;
            if (nonTextCount > 0)
                _logger.LogInformation("← MCP {Server}/{Tool} OK in {ElapsedMs}ms ({ContentLen} chars, {NonTextCount} non-text block(s))",
                    serverName, toolName, elapsedMs, content?.Length ?? 0, nonTextCount);
            else
                _logger.LogInformation("← MCP {Server}/{Tool} OK in {ElapsedMs}ms ({ContentLen} chars)",
                    serverName, toolName, elapsedMs, content?.Length ?? 0);
        }

        // #877: the typed value for code that reads the response, taken after capture so a
        // captured field carries its file path. Carried whatever the server's structuredContent
        // setting, which governs only what the model sees.
        var structured = McpStructuredContent.ForTransport(result.StructuredContent, out var droppedBytes, out var carriesBinary);
        if (droppedBytes is { } size)
            _logger.LogWarning(
                "MCP {Server}/{Tool} structuredContent ({Bytes} bytes) is over the {Max}-byte transport cap; not carried on the response",
                serverName, toolName, size, McpStructuredContent.MaxTransportBytes);
        else if (carriesBinary)
            _logger.LogWarning(
                "MCP {Server}/{Tool} structuredContent carries base64 or binary data on the response; " +
                "declare a capture rule for the tool to save it to a file instead",
                serverName, toolName);

        return new ToolInvokeResponse
        {
            ToolCallId = toolCallId,
            ToolName = responseToolName,
            ContentBlocks = blocks,
            Content = content,
            StructuredContent = structured,
            IsError = result.IsError == true
        };
    }

    /// <summary>
    /// Waits for the downstream call and publishes its outcome to <paramref name="target"/>: the
    /// result with its elicitation note and error hints, or the error — after one transparent
    /// reconnect-and-retry when the connection looks dead.
    /// </summary>
    private async Task CompleteCallAsync(
        InvocationState state, Task<CallToolResult> callTask, HandbackReplyTarget target, CancellationToken ct)
    {
        var request = state.Request;
        var server = state.Server;
        var serverName = server.Name;
        var timeoutMs = state.TimeoutMs;
        var inputSchema = state.InputSchema;
        var arguments = state.Arguments;
        var sentArguments = state.SentArguments;
        var rewriteResponse = state.RewriteResponse;
        var attachmentGateway = state.AttachmentGateway;
        var sw = state.Stopwatch;
        var elicitationScope = state.ElicitationScope;

        try
        {
            var result = await callTask;
            sw.Stop();

            var response = await MapResultAsync(
                result, server, request.ToolName, target.ToolCallId, target.ToolName,
                rewriteResponse ? attachmentGateway : null, arguments, sentArguments, inputSchema,
                elicitationScope?.Records ?? [], sw.ElapsedMilliseconds, ct);

            await PublishToTargetAsync(response, target, ct);
            if (!response.IsError)
                AutoWatchAfterCall(state, response);
        }
        catch (OperationCanceledException) when (state.Handback?.AbortReason is { } abortReason)
        {
            // Abandoned while someone was waiting on it: its server was removed mid-stretch.
            sw.Stop();
            _logger.LogWarning("← MCP {Server}/{Tool} CANCELLED after {ElapsedMs}ms: {Reason}",
                serverName, request.ToolName, sw.ElapsedMilliseconds, abortReason);

            await PublishToTargetAsync(new ToolError
            {
                ToolCallId = target.ToolCallId,
                ToolName = target.ToolName,
                Code = ToolError.Codes.ExecutionFailed,
                Message = $"The call to {request.ToolName} on MCP server '{serverName}' was cancelled: {abortReason}.",
                IsRetryable = false
            }, target, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            _logger.LogWarning("← MCP {Server}/{Tool} TIMEOUT after {ElapsedMs}ms",
                serverName, request.ToolName, sw.ElapsedMilliseconds);

            var error = new ToolError
            {
                ToolCallId = target.ToolCallId,
                ToolName = target.ToolName,
                Code = ToolError.Codes.Timeout,
                Message = $"MCP server '{serverName}' timed out after {timeoutMs}ms. " +
                          $"This is a transient error — retry the same tool call to continue."
                          + McpElicitationNote.DescribeDeclined(
                              elicitationScope?.Records ?? [], GetToolParameterNames(server, request.ToolName)),
                IsRetryable = true
            };

            await PublishToTargetAsync(error, target, ct);
        }
        catch (McpProtocolException ex) when (ex.ErrorCode == McpErrorCode.UrlElicitationRequired)
        {
            // The server answered (-32042) with links for the user to open (#883): the connection
            // is alive, so the call is never reconnected and retried. The links go to the user's
            // chat; the model hears to call the tool again once the user is done.
            await HandleUrlElicitationRequiredAsync(state, ex, target, ct);
        }
        catch (McpProtocolException ex) when (ex.ErrorCode is McpErrorCode.InvalidParams or McpErrorCode.MethodNotFound)
        {
            // The server answered, so the connection is alive: reconnecting and retrying would only
            // repeat the rejection. Servers on other SDKs report argument validation this way rather
            // than as an isError result. Return it as a tool error the model can act on.
            sw.Stop();
            _logger.LogWarning("← MCP {Server}/{Tool} REJECTED in {ElapsedMs}ms ({Code}): {Message}",
                serverName, request.ToolName, sw.ElapsedMilliseconds, ex.ErrorCode, ex.Message);

            var hint = ex.Message.Contains("unknown tool", StringComparison.OrdinalIgnoreCase)
                ? McpCallDiagnostics.DescribeUnknownTool(
                    serverName, request.ToolName,
                    server.Tools.Select(t => t.Name).ToList())
                : McpCallDiagnostics.DescribeArgumentProblem(
                    serverName, request.ToolName, inputSchema, sentArguments, ex.Message);

            var response = new ToolInvokeResponse
            {
                ToolCallId = target.ToolCallId,
                ToolName = target.ToolName,
                Content = ex.Message
                          + (hint is null ? "" : "\n\n" + hint)
                          + McpElicitationNote.DescribeDeclined(
                              elicitationScope?.Records ?? [], GetToolParameterNames(server, request.ToolName)),
                IsError = true
            };

            await PublishToTargetAsync(response, target, ct);
        }
        catch (Exception ex) when (FindReauthRequired(ex) is { } reauth)
        {
            sw.Stop();
            _logger.LogWarning(
                "← MCP {Server}/{Tool} REAUTH REQUIRED after {ElapsedMs}ms (code={Code}): {Detail}",
                serverName, request.ToolName, sw.ElapsedMilliseconds, reauth.Code, reauth.Message);

            // The server needs the user to sign in (never signed in, or refresh failed).
            // Reconnecting the MCP transport will not help; the message names the server and
            // how the user signs in to it.
            var error = new ToolError
            {
                ToolCallId = target.ToolCallId,
                ToolName = target.ToolName,
                Code = ToolError.Codes.AuthRequired,
                Message = reauth.Message,
                IsRetryable = false
            };

            // A signed-out OAuth connection would repeat the failed refresh (and possibly a client
            // registration) on every call; drop it so calls get the sign-in message straight away.
            if (server.Config.Auth?.OAuth is not null)
                await DropSignedOutConnectionAsync(serverName, server.Client);

            await PublishToTargetAsync(error, target, ct);
        }
        catch (Exception ex)
        {
            sw.Stop();

            // The first attempt is over. Close its scope before any retry: when the reconnect
            // fails quietly and keeps the same coordinator, a still-open scope would carry this
            // attempt's question count into the retry and list the call twice.
            elicitationScope?.Dispose();
            IReadOnlyList<McpElicitationRecord> failedElicitations = elicitationScope?.Records ?? [];

            // A failure right after a declined question is almost certainly the server giving
            // up without the value — not a dead connection. Retrying the identical call would
            // only be asked the same thing and declined again. Likewise after a hand-back: a
            // retry would redo the call and put the same question to the agent again.
            var declinedBeforeFailure = failedElicitations.Any(r => !r.IsAccepted);
            var handedBack = state.Handback?.HasHandedBack == true;

            // Any other exception from CallToolAsync likely means the connection is dead
            // (server restarted, session expired, network reset, etc.).
            // Reconnect synchronously and retry the call once so the agent never sees
            // a transient session failure — it's transparent from the agent's perspective.
            if (declinedBeforeFailure || handedBack)
            {
                _logger.LogWarning(ex,
                    "← MCP {Server}/{Tool} FAILED after {ElapsedMs}ms following a {Kind} — not retrying",
                    serverName, request.ToolName, sw.ElapsedMilliseconds,
                    handedBack ? "hand-back" : "declined elicitation");
            }
            else if (_connections.TryGetConfig(serverName, out var staleConfig))
            {
                _logger.LogWarning(ex,
                    "← MCP {Server}/{Tool} FAILED after {ElapsedMs}ms — reconnecting and retrying transparently",
                    serverName, request.ToolName, sw.ElapsedMilliseconds);

                McpElicitationCallScope? retryElicitationScope = null;
                ServerLease? retryLease = null;
                try
                {
                    // Reconnect only if nobody else has replaced the failed client meanwhile; if they
                    // have, retry on their connection instead of building yet another.
                    await ConnectServerAsync(serverName, staleConfig, ct, replacing: server.Client);

                    retryLease = _connections.Lease(serverName);
                    if (retryLease is not null && !ReferenceEquals(retryLease.Server.Client, server.Client))
                    {
                        var fresh = retryLease.Server;
                        using var retryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        retryCts.CancelAfter(timeoutMs);

                        // A new connection comes with its own coordinator, so the retry needs a
                        // scope from it. The retry never hands back: its first attempt didn't.
                        retryElicitationScope = fresh.Elicitation
                            ?.BeginCall(request.ToolName, request.Arguments, request.SessionId);

                        // A call that would run as a background task starts as one on the retry too.
                        var retryResult = state.Task is not null
                            ? await StartAsTaskAsync(state, fresh, retryCts.Token)
                            : await fresh.Client.CallToolAsync(
                                request.ToolName, arguments, cancellationToken: retryCts.Token);
                        sw.Stop();

                        _logger.LogInformation("← MCP {Server}/{Tool} answered after a transparent reconnect",
                            serverName, request.ToolName);

                        var retryResponse = await MapResultAsync(
                            retryResult, fresh, request.ToolName, target.ToolCallId, target.ToolName,
                            rewriteResponse ? fresh.AttachmentGateway.Value : null, arguments, sentArguments, inputSchema,
                            retryElicitationScope?.Records ?? [], sw.ElapsedMilliseconds, ct);

                        await PublishToTargetAsync(retryResponse, target, ct);
                        return;
                    }
                }
                catch (McpProtocolException retryEx) when (retryEx.ErrorCode == McpErrorCode.UrlElicitationRequired)
                {
                    // Not handled from a retry (design/mcp-elicitation.md, "Not done"). Its message
                    // can hold the link, so it is not logged.
                    _logger.LogError(
                        "Reconnect/retry for MCP {Server}/{Tool} was answered with a URL elicitation (-32042), which a retry doesn't send to the user — returning the first error to agent",
                        serverName, request.ToolName);
                }
                catch (Exception retryEx)
                {
                    _logger.LogError(retryEx,
                        "Reconnect/retry for MCP {Server}/{Tool} also failed — returning error to agent",
                        serverName, request.ToolName);
                }
                finally
                {
                    retryElicitationScope?.Dispose();
                    if (retryElicitationScope is { HasRecords: true })
                        failedElicitations = [.. failedElicitations, .. retryElicitationScope.Records];
                    retryLease?.Dispose();
                }
            }
            else
            {
                _logger.LogError(ex, "← MCP {Server}/{Tool} FAILED after {ElapsedMs}ms",
                    serverName, request.ToolName, sw.ElapsedMilliseconds);
            }

            var error = new ToolError
            {
                ToolCallId = target.ToolCallId,
                ToolName = target.ToolName,
                Code = ToolError.Codes.ExecutionFailed,
                Message = ex.Message
                          + McpElicitationNote.DescribeDeclined(
                              failedElicitations, GetToolParameterNames(server, request.ToolName)),
                IsRetryable = !handedBack
            };

            await PublishToTargetAsync(error, target, ct);
        }
    }

    private async Task<MessageResult> HandleManagementRequestAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        // Fire-and-forget: a subagent's session ended, so nothing will answer what it was asked.
        if (envelope.MessageType == typeof(McpReleaseSessionQuestionsRequest).FullName)
        {
            if (envelope.GetPayload<McpReleaseSessionQuestionsRequest>() is { SessionId.Length: > 0 } release)
            {
                await _handback.CancelSessionAsync(release.SessionId, "the run that was asked finished without answering");

                // What it escalated stays open: the user still answers it, and the outcome goes
                // to the primary session.
                _handback.DetachEscalations(release.SessionId);
            }
            return MessageResult.Ack;
        }

        // Fire-and-forget: a subagent stopped waiting for a question it escalated.
        if (envelope.MessageType == typeof(McpDetachEscalationRequest).FullName)
        {
            if (envelope.GetPayload<McpDetachEscalationRequest>() is { QuestionId.Length: > 0, SessionId.Length: > 0 } detach)
                _handback.DetachEscalation(detach.QuestionId, detach.SessionId);
            return MessageResult.Ack;
        }

        var replyTo = envelope.ReplyTo;
        if (replyTo is null)
        {
            _logger.LogWarning("Management request from {Source} has no ReplyTo — cannot respond", envelope.Source);
            return MessageResult.DeadLetter;
        }

        if (envelope.MessageType == typeof(McpGetServiceDetailsRequest).FullName)
        {
            var req = envelope.GetPayload<McpGetServiceDetailsRequest>();
            if (req is null) return MessageResult.DeadLetter;

            _connections.TryGet(req.ServerName, out var server);
            IReadOnlyList<McpClientTool> tools = server?.Tools ?? [];
            IReadOnlyList<McpClientPrompt> serverPrompts = server?.Prompts ?? [];
            var metadata = server?.Metadata;
            var response = new McpGetServiceDetailsResponse
            {
                ServerName = req.ServerName,
                ServerId = server?.Config.Id,
                Fingerprint = server?.Summary.Fingerprint,
                ImplementationName = metadata?.ImplementationName,
                Title = metadata?.Title,
                Version = metadata?.Version,
                Description = metadata?.Description,
                Instructions = metadata?.Instructions,
                Tools = tools.Select(t => new McpToolDefinition
                {
                    Name = t.Name,
                    Description = t.Description ?? string.Empty,
                    ParametersSchema = t.JsonSchema.ValueKind != JsonValueKind.Undefined
                        ? t.JsonSchema.GetRawText()
                        : null,
                    OutputSchema = RawOutputSchema(t)
                }).ToList(),
                Prompts = serverPrompts.Select(ToPromptDefinition).ToList(),
                ResourceCount = server is null ? 0 : ResourceLists.Of(server).Count,
                Error = server is not null ? null
                    : _connections.IsConfigured(req.ServerName)
                        ? McpCallDiagnostics.DescribeUnavailableServer(req.ServerName)
                        : McpCallDiagnostics.DescribeUnknownServer(req.ServerName, _connections.ConfiguredNames)
            };

            await PublishResponseAsync(response, replyTo, envelope.CorrelationId, ct);
        }
        else if (envelope.MessageType == typeof(McpRegisterServerRequest).FullName)
        {
            var req = envelope.GetPayload<McpRegisterServerRequest>();
            if (req is null) return MessageResult.DeadLetter;

            try
            {
                // A new name must be plain enough to become part of skill names, file paths and
                // typed tool names, and must not contain the server/tool separator.
                if (McpServerNames.Validate(req.ServerName) is { } nameError)
                {
                    await PublishResponseAsync(new McpRegisterServerResponse
                    {
                        ServerName = req.ServerName,
                        Success = false,
                        Error = nameError
                    }, replyTo, envelope.CorrelationId, ct);
                    return MessageResult.Ack;
                }

                // mcp_register_server is LLM-callable, and what it does is persisted. It only adds
                // new names: replacing an entry would drop whatever policy the operator gave it
                // (tool filters, auth, guards, elicitation...) and could re-point a trusted name,
                // credentials and all, at a URL of the model's choosing (#603).
                if (_connections.TryGetConfig(req.ServerName, out var existingConfig))
                {
                    await PublishResponseAsync(new McpRegisterServerResponse
                    {
                        ServerName = req.ServerName,
                        Success = false,
                        Error = existingConfig.IsAgentOwned()
                            ? $"An MCP server named '{req.ServerName}' is already registered. To point it somewhere " +
                              "else, remove it with mcp_unregister_server first."
                            : OperatorManaged(req.ServerName, "mcp_register_server")
                    }, replyTo, envelope.CorrelationId, ct);
                    return MessageResult.Ack;
                }

                var config = new McpBridgeServerConfig
                {
                    Id = McpServerNames.NewId(),
                    Origin = McpBridgeServerConfig.AgentOrigin,
                    Type = req.Type,
                    Url = req.Url,
                    Command = req.Command,
                    Args = req.Args,
                    Env = req.Env
                };

                // Validate guards before connecting so the caller gets a descriptive error
                // instead of the generic "Connection failed" (ConnectServerAsync fails closed
                // silently from the caller's perspective).
                var guardError = McpArgGuardEvaluator.ValidateConfig(_argGuards, req.ServerName, config);
                if (guardError is not null)
                {
                    var guardResponse = new McpRegisterServerResponse
                    {
                        ServerName = req.ServerName,
                        Success = false,
                        Error = $"Invalid argGuards configuration: {guardError}"
                    };
                    await PublishResponseAsync(guardResponse, replyTo, envelope.CorrelationId, ct);
                    return MessageResult.Ack;
                }

                // Reject registrations that duplicate an existing server's URL and credentials
                // under a different name. The name doesn't matter for dedup — URL + headers +
                // transport + command/args/env must all match for this to be considered a dup.
                var newIdentity = config.CanonicalIdentity();
                if (!string.IsNullOrEmpty(newIdentity))
                {
                    var existingDup = _connections.ConfiguredNames.FirstOrDefault(name =>
                        !string.Equals(name, req.ServerName, StringComparison.OrdinalIgnoreCase)
                        && _connections.TryGetConfig(name, out var other)
                        && string.Equals(other.CanonicalIdentity(), newIdentity, StringComparison.Ordinal));

                    if (existingDup is not null)
                    {
                        var dupResponse = new McpRegisterServerResponse
                        {
                            ServerName = req.ServerName,
                            Success = false,
                            Error = $"An MCP server with the same URL and credentials is already registered as '{existingDup}'. " +
                                    $"Use the existing registration, or unregister it before registering under a different name."
                        };
                        await PublishResponseAsync(dupResponse, replyTo, envelope.CorrelationId, ct);
                        return MessageResult.Ack;
                    }
                }

                await ConnectServerAsync(req.ServerName, config, ct);
                await PersistServerConfigAsync(req.ServerName, config, remove: false);

                var connected = _connections.TryGet(req.ServerName, out var registered);
                var response = new McpRegisterServerResponse
                {
                    ServerName = req.ServerName,
                    Success = connected,
                    Summary = connected ? $"{registered!.Tools.Count} tool(s) available." : null,
                    Error = connected ? null : "Connection failed"
                };

                await PublishResponseAsync(response, replyTo, envelope.CorrelationId, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to register server {ServerName}", req.ServerName);
                var response = new McpRegisterServerResponse
                {
                    ServerName = req.ServerName,
                    Success = false,
                    Error = ex.Message
                };
                await PublishResponseAsync(response, replyTo, envelope.CorrelationId, ct);
            }
        }
        else if (envelope.MessageType == typeof(McpUnregisterServerRequest).FullName)
        {
            var req = envelope.GetPayload<McpUnregisterServerRequest>();
            if (req is null) return MessageResult.DeadLetter;

            try
            {
                // Only an entry the agent registered, and the operator hasn't since given policy,
                // may be removed this way. Removing an operator's entry would shed its policy, and
                // registering the name again would bring it back without any (#603).
                var refusal = !_connections.TryGetConfig(req.ServerName, out var existing)
                    ? McpCallDiagnostics.DescribeUnknownServer(req.ServerName, _connections.ConfiguredNames)
                    : existing.IsAgentOwned() ? null : OperatorManaged(req.ServerName, "mcp_unregister_server");
                if (refusal is not null)
                {
                    await PublishResponseAsync(new McpUnregisterServerResponse
                    {
                        ServerName = req.ServerName,
                        Success = false,
                        Error = refusal
                    }, replyTo, envelope.CorrelationId, ct);
                    return MessageResult.Ack;
                }

                await DisconnectServerAsync(req.ServerName);
                await PersistServerConfigAsync(req.ServerName, null, remove: true);

                var response = new McpUnregisterServerResponse
                {
                    ServerName = req.ServerName,
                    Success = true
                };
                await PublishResponseAsync(response, replyTo, envelope.CorrelationId, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to unregister server {ServerName}", req.ServerName);
                var response = new McpUnregisterServerResponse
                {
                    ServerName = req.ServerName,
                    Success = false,
                    Error = ex.Message
                };
                await PublishResponseAsync(response, replyTo, envelope.CorrelationId, ct);
            }
        }
        else if (envelope.MessageType == typeof(McpGetPromptRequest).FullName)
        {
            var req = envelope.GetPayload<McpGetPromptRequest>();
            if (req is null) return MessageResult.DeadLetter;

            using var lease = _connections.Lease(req.ServerName);
            var precheckError = lease is null
                ? _connections.IsConfigured(req.ServerName)
                    ? McpCallDiagnostics.DescribeUnavailableServer(req.ServerName)
                    : McpCallDiagnostics.DescribeUnknownServer(req.ServerName, _connections.ConfiguredNames)
                : CheckPromptCall(lease.Server, req);

            if (lease is null || precheckError is not null)
            {
                var rejected = new McpGetPromptResponse
                {
                    ServerName = req.ServerName,
                    PromptName = req.PromptName,
                    Error = precheckError
                };
                await PublishResponseAsync(rejected, replyTo, envelope.CorrelationId, ct);
                return MessageResult.Ack;
            }

            IReadOnlyDictionary<string, object?> promptArgs =
                req.Arguments.ToDictionary(kvp => kvp.Key, kvp => (object?)kvp.Value);

            // The same budget a tool call on this server gets (#616): a prompt can be as slow as a
            // tool, and a stalled one must not hold the agent until its own wait gives up.
            var timeoutMs = RequestTimeoutMs(lease.Server.Config);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            try
            {
                var result = await lease.Server.Client.GetPromptAsync(req.PromptName, promptArgs, cancellationToken: timeoutCts.Token);
                await PublishResponseAsync(ToPromptResponse(req, result), replyTo, envelope.CorrelationId, ct);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // A timeout isn't a broken connection: reconnecting would only wait as long again.
                _logger.LogWarning("GetPrompt {Server}/{Prompt} TIMED OUT after {TimeoutMs}ms",
                    req.ServerName, req.PromptName, timeoutMs);

                var timedOut = new McpGetPromptResponse
                {
                    ServerName = req.ServerName,
                    PromptName = req.PromptName,
                    Error = $"Prompt '{req.PromptName}' on server '{req.ServerName}' timed out after {timeoutMs}ms. " +
                            "Retry once; if it times out again, try another approach."
                };
                await PublishResponseAsync(timedOut, replyTo, envelope.CorrelationId, ct);
            }
            catch (McpProtocolException ex) when (ex.ErrorCode is McpErrorCode.InvalidParams or McpErrorCode.MethodNotFound)
            {
                // The server answered: a reconnect would only repeat the rejection.
                _logger.LogWarning("GetPrompt {Server}/{Prompt} REJECTED ({Code}): {Message}",
                    req.ServerName, req.PromptName, ex.ErrorCode, ex.Message);

                var rejected = new McpGetPromptResponse
                {
                    ServerName = req.ServerName,
                    PromptName = req.PromptName,
                    Error = ex.Message
                };
                await PublishResponseAsync(rejected, replyTo, envelope.CorrelationId, ct);
            }
            catch (Exception ex)
            {
                // Attempt reconnect and retry once (same pattern as HandleToolInvokeAsync): only if
                // nobody else replaced the failed client meanwhile, and only on a new connection.
                if (_connections.TryGetConfig(req.ServerName, out var staleConfig))
                {
                    _logger.LogWarning(ex,
                        "GetPrompt {Server}/{Prompt} FAILED — reconnecting and retrying transparently",
                        req.ServerName, req.PromptName);
                    try
                    {
                        await ConnectServerAsync(req.ServerName, staleConfig, ct, replacing: lease.Server.Client);
                        using var retryLease = _connections.Lease(req.ServerName);
                        if (retryLease is not null && !ReferenceEquals(retryLease.Server.Client, lease.Server.Client))
                        {
                            using var retryTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            retryTimeoutCts.CancelAfter(timeoutMs);
                            var retryResult = await retryLease.Server.Client.GetPromptAsync(
                                req.PromptName, promptArgs, cancellationToken: retryTimeoutCts.Token);
                            await PublishResponseAsync(ToPromptResponse(req, retryResult), replyTo, envelope.CorrelationId, ct);
                            return MessageResult.Ack;
                        }
                    }
                    catch (Exception retryEx)
                    {
                        _logger.LogError(retryEx,
                            "Reconnect/retry for GetPrompt {Server}/{Prompt} also failed",
                            req.ServerName, req.PromptName);
                    }
                }

                var errorResponse = new McpGetPromptResponse
                {
                    ServerName = req.ServerName,
                    PromptName = req.PromptName,
                    Error = ex.Message
                };
                await PublishResponseAsync(errorResponse, replyTo, envelope.CorrelationId, ct);
            }
        }
        else if (envelope.MessageType == typeof(McpListResourcesRequest).FullName)
        {
            var req = envelope.GetPayload<McpListResourcesRequest>();
            if (req is null) return MessageResult.DeadLetter;

            await PublishResponseAsync(ListResources(req), replyTo, envelope.CorrelationId, ct);
        }
        else if (envelope.MessageType == typeof(McpReadResourceRequest).FullName)
        {
            var req = envelope.GetPayload<McpReadResourceRequest>();
            if (req is null) return MessageResult.DeadLetter;

            await PublishResponseAsync(await ReadResourceAsync(req, ct), replyTo, envelope.CorrelationId, ct);
        }
        else if (envelope.MessageType == typeof(McpAnswerQuestionRequest).FullName)
        {
            var req = envelope.GetPayload<McpAnswerQuestionRequest>();
            if (req is null) return MessageResult.DeadLetter;

            // Returns once the answer is accepted or refused. The resumed call's outcome is
            // published by the parked call, so a slow resume doesn't hold up management requests.
            await HandleAnswerAsync(req, replyTo, envelope.CorrelationId, ct);
        }
        else if (envelope.MessageType == typeof(McpCancelTaskRequest).FullName)
        {
            var req = envelope.GetPayload<McpCancelTaskRequest>();
            if (req is null) return MessageResult.DeadLetter;

            await PublishResponseAsync(await CancelTaskByAgentAsync(req, ct), replyTo, envelope.CorrelationId, ct);
        }
        else if (envelope.MessageType == typeof(McpWatchResourceRequest).FullName)
        {
            var req = envelope.GetPayload<McpWatchResourceRequest>();
            if (req is null) return MessageResult.DeadLetter;

            await PublishResponseAsync(await WatchResourceAsync(req, ct), replyTo, envelope.CorrelationId, ct);
        }
        else if (envelope.MessageType == typeof(McpUnwatchResourceRequest).FullName)
        {
            var req = envelope.GetPayload<McpUnwatchResourceRequest>();
            if (req is null) return MessageResult.DeadLetter;

            await PublishResponseAsync(await UnwatchResourceAsync(req, ct), replyTo, envelope.CorrelationId, ct);
        }
        else if (envelope.MessageType == typeof(McpListWatchesRequest).FullName)
        {
            var req = envelope.GetPayload<McpListWatchesRequest>();
            if (req is null) return MessageResult.DeadLetter;

            await PublishResponseAsync(await ListWatchesAsync(req, ct), replyTo, envelope.CorrelationId, ct);
        }
        else if (envelope.MessageType == typeof(McpSetWatchRuleRequest).FullName)
        {
            var req = envelope.GetPayload<McpSetWatchRuleRequest>();
            if (req is null) return MessageResult.DeadLetter;

            await PublishResponseAsync(await SetWatchRuleAsync(req, ct), replyTo, envelope.CorrelationId, ct);
        }
        else
        {
            _logger.LogWarning("Unknown management message type: {MessageType}", envelope.MessageType);
        }

        return MessageResult.Ack;
    }

    /// <summary>
    /// <c>mcp_answer</c>: checks the answer and, when it is acceptable, resumes the parked call
    /// with it. A refusal is an error the agent can act on; nothing is sent to the server.
    /// </summary>
    private async Task HandleAnswerAsync(McpAnswerQuestionRequest req, string replyTo, string? correlationId, CancellationToken ct)
    {
        Task RefuseAsync(string reason, string metric, bool closed = false)
        {
            McpHandbackDiagnostics.Rejected(metric);
            _logger.LogInformation("{Who} answer for {QuestionId} refused ({Reason})",
                req.FromUser ? "The user's form" : "mcp_answer", req.QuestionId, metric);
            return PublishResponseAsync(new McpAnswerQuestionResponse
            {
                QuestionId = req.QuestionId ?? "",
                Error = reason,
                QuestionClosed = closed,
            }, replyTo, correlationId, ct);
        }

        // Unknown and someone else's look the same: a question exists only for the conversation
        // that caused it.
        var unknown = $"There is no open question with id \"{McpElicitationSchemaDescriber.Flatten(req.QuestionId ?? "")}\" " +
                      "in this conversation. Use the question_id from the hand-back exactly as given.";

        var question = string.IsNullOrEmpty(req.QuestionId) ? null : _handback.Get(req.QuestionId);
        if (question is null)
        {
            var entry = string.IsNullOrEmpty(req.QuestionId) ? null : await TryGetLedgerEntryAsync(req.QuestionId, ct);
            if (entry is null || !SameSession(entry.SessionId, req.SessionId))
                await RefuseAsync(unknown, "unknown", closed: true);
            else
                await RefuseAsync(HandbackText.Unavailable(entry), entry.Status, closed: true);
            return;
        }

        if (!SameSession(question.SessionId, req.SessionId))
        {
            await RefuseAsync(unknown, "wrong-session", closed: true);
            return;
        }

        if (req.Escalate)
        {
            await EscalateAsync(question, req, replyTo, correlationId, RefuseAsync, ct);
            return;
        }

        McpHandbackOutcome outcome;
        if (req.Decline)
        {
            outcome = McpHandbackOutcome.Decline(req.FromUser
                ? "the user declined the question"
                : question.Escalation is not null
                    ? "escalated to the user by the subagent; the primary agent declined it"
                    : "the calling agent declined the question");
        }
        else
        {
            var schema = question.Request.RequestedSchema;
            var fieldNames = McpElicitationSchemaDescriber.FieldNames(schema);
            if (!TryParseAnswers(req.Answers, fieldNames, out var answers))
            {
                await RefuseAsync(
                    "answers must be a JSON object keyed by the server's field names, for example " +
                    $"{{{string.Join(", ", fieldNames.Select(n => $"\"{McpElicitationSchemaDescriber.Flatten(n)}\": ..."))}}}. " +
                    "To refuse the question, pass decline: true instead.", "malformed");
                return;
            }

            var validated = McpElicitationSchemaValidator.Validate(schema, answers);
            if (!validated.IsValid)
            {
                await RefuseAsync(
                    $"The answer doesn't fit the server's form: {string.Join("; ", validated.Errors)}. " +
                    $"The form is:\n{McpElicitationSchemaDescriber.Describe(schema)}", "schema");
                return;
            }

            if (fieldNames.Count > 0 && validated.Content.Count == 0)
            {
                await RefuseAsync("The answer supplies none of the fields the server asked for. " +
                                  "Answer them, or pass decline: true.", "empty");
                return;
            }

            // A yes/no checkpoint is the user's to answer, so it is accepted only once the user
            // has said something since the question was handed back.
            var decisions = (schema?.Properties ?? new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>())
                .Where(p => validated.Content.ContainsKey(p.Key) && McpElicitationCoordinator.IsDecisionField(p.Value))
                .Select(p => McpElicitationSchemaDescriber.Flatten(p.Key))
                .ToList();
            if (decisions.Count > 0 && !await UserSpokeSinceAsync(question.SessionId, question.AskedAt, ct))
            {
                await RefuseAsync(HandbackText.DecisionNeedsUser(decisions, question.SessionId), "decision-without-user");
                return;
            }

            // An escalated question is answered by the primary, not the subagent that made the
            // call; say so, or the subagent reads the note as its own answer.
            outcome = McpHandbackOutcome.Accept(validated.Content,
                req.FromUser ? "answered by the user in the chat's form"
                : question.Escalation is null ? null
                : decisions.Count > 0 ? "escalated to the user by the subagent; answered by the primary agent with the user's reply"
                : "escalated to the user by the subagent; answered by the primary agent");
        }

        // An escalated question's outcome goes to the subagent that escalated it while it still
        // waits; this answer then only hears that it was sent. Otherwise it comes here, as usual.
        var target = new HandbackReplyTarget(replyTo, correlationId, req.ToolCallId ?? "", "mcp_answer", question.QuestionId,
            question.ServerName, question.ToolName);
        var toSubagent = question.Escalation is { } escalated && !ShouldFold(escalated);
        if (toSubagent)
            target = question.Escalation!.WaitingTarget;

        if (!await _handback.TryAnswerAsync(question, new McpAnswerSubmission(outcome, target, req.FromUser), ct))
        {
            // Settled between the lookup and now: answered by a concurrent call, or expired.
            var entry = await TryGetLedgerEntryAsync(question.QuestionId, ct);
            await RefuseAsync(entry is null
                ? $"Question {question.QuestionId} is no longer open."
                : HandbackText.Unavailable(entry), "settled", closed: true);
            return;
        }

        if (toSubagent)
        {
            var declined = !string.Equals(outcome.Action, McpElicitationActions.Accept, StringComparison.OrdinalIgnoreCase);
            await PublishResponseAsync(new McpAnswerQuestionResponse
            {
                QuestionId = question.QuestionId,
                ServerName = question.ServerName,
                ToolName = question.ToolName,
                TaskContinues = true,
                Result = new ToolInvokeResponse
                {
                    ToolCallId = req.ToolCallId ?? "",
                    ToolName = "mcp_answer",
                    Content = HandbackText.AnswerSentToSubagent(question, question.Escalation!, declined),
                },
            }, replyTo, correlationId, ct);
            return;
        }

        // A background task's question: the task's poll sends the answer on and the task carries
        // on in the background, so there is nothing to wait for here. Its result arrives later.
        if (question.Call.TaskId is { } taskId)
        {
            var declined = !string.Equals(outcome.Action, McpElicitationActions.Accept, StringComparison.OrdinalIgnoreCase);
            await PublishResponseAsync(new McpAnswerQuestionResponse
            {
                QuestionId = question.QuestionId,
                ServerName = question.ServerName,
                ToolName = question.ToolName,
                TaskContinues = true,
                Result = new ToolInvokeResponse
                {
                    ToolCallId = target.ToolCallId,
                    ToolName = target.ToolName,
                    Content = McpTaskText.AnswerSent(question, taskId, declined),
                },
            }, replyTo, correlationId, ct);
        }
    }

    private static bool SameSession(string? asked, string? answering) =>
        !string.IsNullOrEmpty(asked) && string.Equals(asked, answering, StringComparison.Ordinal);

    /// <summary>
    /// <c>mcp_answer</c> with <c>escalate</c>: a subagent passes the question up to the user
    /// through its primary agent. The question is re-bound to the primary session, the primary is
    /// told (and the user shown the form, where their chat can show one), and this request gets no
    /// reply until the call resumes: its outcome comes back to the subagent as an answer's would.
    /// </summary>
    private async Task EscalateAsync(
        PendingQuestion question, McpAnswerQuestionRequest req, string replyTo, string? correlationId,
        Func<string, string, bool, Task> refuseAsync, CancellationToken ct)
    {
        var subagent = req.SessionId!;
        if (!HandbackSessions.IsSubagentSession(subagent))
        {
            await refuseAsync("Only a subagent passes a question up to the user. You can ask the user yourself: " +
                              "put the question to them, then answer with mcp_answer after they reply.", "escalate-not-subagent", false);
            return;
        }

        if (question.Call.TaskId is not null)
        {
            await refuseAsync("A background task's question can't be passed up to the user from a subagent. " +
                              "Answer it from what you know, or decline it.", "escalate-task", false);
            return;
        }

        var primary = SubagentSessions?.ResolvePrimarySession(subagent);
        if (primary is null || !HandbackSessions.IsUserSession(primary))
        {
            await refuseAsync("There's no user conversation to pass this question to. Decline it (decline: true), " +
                              "and say in your result what the server asked.", "escalate-no-primary", false);
            return;
        }

        var escalation = new QuestionEscalation(subagent, primary,
            new HandbackReplyTarget(replyTo, correlationId, req.ToolCallId ?? "", "mcp_answer", question.QuestionId,
                question.ServerName, question.ToolName),
            req.RunOrigin, req.UserAskedFor);

        switch (await _handback.TryEscalateAsync(question, escalation, ct))
        {
            case null:
                break;
            case "already-escalated":
                await refuseAsync($"Question {question.QuestionId} has already been passed to the user.", "escalate-repeat", true);
                return;
            case "session-cap":
                await refuseAsync("The user's conversation already has too many unanswered questions from MCP servers. " +
                                  "Decline this one (decline: true), and say in your result what the server asked.", "escalate-cap", false);
                return;
            default:
                var entry = await TryGetLedgerEntryAsync(question.QuestionId, ct);
                await refuseAsync(entry is null ? $"Question {question.QuestionId} is no longer open." : HandbackText.Unavailable(entry),
                    "settled", true);
                return;
        }

        if (!await DeliverEscalatedQuestionAsync(question, escalation, ct))
        {
            // Nobody was told, so nobody will answer: close it, which tells the waiting subagent.
            await _handback.CancelQuestionAsync(question.QuestionId, "it couldn't be passed to the user");
        }
    }

    /// <summary>
    /// Tells the primary session about a question a subagent escalated: the user sees it as a form
    /// where their chat can show one, and the primary agent gets it as a new turn. False when the
    /// turn couldn't be delivered.
    /// </summary>
    private async Task<bool> DeliverEscalatedQuestionAsync(PendingQuestion question, QuestionEscalation escalation, CancellationToken ct)
    {
        var formShown = await TryPublishFormAsync(question, ct);
        return await PublishTaskResultAsync(new McpTaskResult
        {
            SessionId = escalation.PrimarySessionId,
            TaskId = escalation.SubagentRunId,
            ServerName = question.ServerName,
            ToolName = question.ToolName,
            Kind = McpTaskResult.KindEscalatedQuestion,
            Content = HandbackText.Escalated(question, escalation, formShown),
            QuestionId = question.QuestionId,
            FormShown = formShown,
            RunOrigin = escalation.RunOrigin,
            UserAskedFor = escalation.UserAskedFor,
        }, ct);
    }

    /// <summary>
    /// Parses <c>answers</c> as a JSON object and maps its keys onto the server's field names
    /// case-insensitively — "Mailbox" for "mailbox" is the same answer, not an invented field.
    /// </summary>
    private static bool TryParseAnswers(string? json, IReadOnlyList<string> fieldNames, out Dictionary<string, JsonElement> answers)
    {
        answers = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            var canonical = fieldNames.ToDictionary(n => n, n => n, StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
                answers[canonical.GetValueOrDefault(property.Name, property.Name)] = property.Value.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<PendingQuestionEntry?> TryGetLedgerEntryAsync(string questionId, CancellationToken ct)
    {
        try
        {
            return await _handback.Ledger.GetAsync(questionId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the pending-question ledger");
            return null;
        }
    }

    /// <summary>
    /// Whether the user — a person, not a synthetic turn from an agent or subagent, which carries
    /// an agent name — has said something in <paramref name="sessionId"/> since <paramref name="since"/>.
    /// Without conversation memory the answer is no: a decision is never confirmed on a guess.
    /// </summary>
    private async Task<bool> UserSpokeSinceAsync(string? sessionId, DateTimeOffset since, CancellationToken ct)
    {
        if (_conversationMemory is null || string.IsNullOrEmpty(sessionId))
            return false;

        var turns = await _conversationMemory.GetTurnsAsync(HandbackSessions.ConversationId(sessionId), ct);
        return turns.Any(t => IsPersonTurn(t) && t.Timestamp > since);
    }

    /// <summary>
    /// The last thing the user said in <paramref name="sessionId"/> before <paramref name="before"/>:
    /// the request a handed-back call was serving, for its ledger entry.
    /// </summary>
    private async Task<PendingTrigger?> FindTriggerAsync(string sessionId, DateTimeOffset before, CancellationToken ct)
    {
        var turns = await _conversationMemory!.GetTurnsAsync(HandbackSessions.ConversationId(sessionId), ct);
        var turn = turns.LastOrDefault(t => IsPersonTurn(t) && t.Timestamp <= before);
        return turn is null
            ? null
            : new PendingTrigger { At = turn.Timestamp, UserExcerpt = PendingQuestionStore.ExcerptOf(turn.Content) };
    }

    private static bool IsPersonTurn(ConversationTurn turn) =>
        string.Equals(turn.Role, "user", StringComparison.OrdinalIgnoreCase) && turn.AgentName is null;

    /// <summary>The agent name restart notices carry in conversation memory and in the chat.</summary>
    internal const string RestartNoticeAgentName = "mcp-bridge";

    /// <summary>
    /// Startup, before any call can hand back a question: every entry still pending was
    /// interrupted (no parked call survives a restart), or had already expired. Returns the
    /// interrupted entries whose sessions haven't been told yet, including any a crash left
    /// between interruption and notice.
    /// </summary>
    private async Task<IReadOnlyList<PendingQuestionEntry>> MarkInterruptedQuestionsAsync(CancellationToken ct)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var marked = 0;
            var reasked = new List<PendingQuestionEntry>();
            await _handback.Ledger.UpdateAllAsync(entry =>
            {
                if (entry.Status != PendingQuestionStatus.Pending)
                    return;

                // A background task's question isn't a lost call: the task lives on its server,
                // which still has the question and puts it again on the next poll, where it is
                // handed back afresh. This entry is closed without a notice.
                if (entry.TaskId is not null)
                {
                    entry.Status = PendingQuestionStatus.Cancelled;
                    entry.Reason = "the agent restarted; the task asks again";
                    entry.ResolvedAt = now;
                    reasked.Add(entry);
                    return;
                }

                if (entry.ExpiresAt <= now)
                {
                    entry.Status = PendingQuestionStatus.Expired;
                    entry.Reason = "it expired while the agent was restarting";
                    entry.ResolvedAt = now;
                    return;
                }

                entry.Status = PendingQuestionStatus.Interrupted;
                marked++;
            }, ct);

            // A form still showing one of those questions closes; the task's next poll shows it anew.
            if (_clientCapabilities is not null)
            {
                foreach (var entry in reasked.Where(e => HandbackSessions.IsUserSession(e.SessionId)))
                {
                    await PublishQuestionStatusAsync(HandbackSessions.ConversationId(entry.SessionId!), entry.QuestionId,
                        UserProxy.McpQuestionState.Cancelled, null, "the agent restarted; the question will be asked again");
                }
            }

            if (marked > 0)
            {
                McpHandbackDiagnostics.Interrupted(marked);
                _logger.LogWarning("{Count} handed-back MCP question(s) were interrupted by a restart", marked);
            }

            return [.. (await _handback.Ledger.ReadAllAsync(ct)).Where(e => e.Status == PendingQuestionStatus.Interrupted)];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Could not reconcile the MCP pending-question ledger at {Path}", _handback.Ledger.Path);
            return [];
        }
    }

    /// <summary>
    /// Tells each user session about its interrupted calls: the full entry in working memory, a
    /// turn in its conversation so the agent's next turn sees it, and the same text in the chat
    /// so the user does too. Then marks the entry notified. A crash between telling and marking
    /// repeats a notice, which the question id lets a reader recognize as one.
    /// </summary>
    private async Task NotifyInterruptedQuestionsAsync(IReadOnlyList<PendingQuestionEntry> entries, CancellationToken ct)
    {
        foreach (var entry in entries)
        {
            try
            {
                var notice = HandbackText.InterruptionNotice(entry);
                if (HandbackSessions.IsUserSession(entry.SessionId))
                {
                    var conversationId = HandbackSessions.ConversationId(entry.SessionId!);

                    if (_workingMemory is not null)
                    {
                        await _workingMemory.SetAsync(
                            HandbackSessions.InterruptedKey(entry), HandbackText.Details(entry),
                            ttl: PendingQuestionLedger.RetainSettled, category: "mcp-interrupted",
                            tags: [entry.Call.Server, entry.QuestionId]);
                    }

                    var noticeReply = new UserProxy.AgentReply
                    {
                        Source = UserProxy.ReplySource.Bridge,
                        Content = notice,
                        SessionId = conversationId,
                        AgentName = RestartNoticeAgentName,
                        IsFinal = true,
                        MessageId = ConversationTurn.NewId(),
                    };

                    if (_conversationMemory is not null)
                    {
                        await _conversationMemory.AddTurnAsync(conversationId,
                            new ConversationTurn("user", notice, DateTimeOffset.UtcNow) { AgentName = RestartNoticeAgentName }
                                .Matching(noticeReply),
                            ct);
                    }

                    await _publisher.PublishAsync($"{UserProxy.UserProxyTopics.UserResponse}.{_agentName}",
                        noticeReply.ToEnvelope<UserProxy.AgentReply>(source: _agentName), ct);

                    // A form for it may still be on screen; which sessions were shown one didn't
                    // survive the restart, so tell any chat that can show forms. It ignores ids it
                    // doesn't know.
                    if (_clientCapabilities is not null)
                    {
                        await PublishQuestionStatusAsync(conversationId, entry.QuestionId,
                            UserProxy.McpQuestionState.Interrupted, null, "the agent restarted before it was answered");
                    }

                    McpHandbackDiagnostics.Notified();
                    _logger.LogInformation("Told session {Session} that MCP question {QuestionId} was interrupted by a restart",
                        entry.SessionId, entry.QuestionId);
                }
                else
                {
                    // The run that made the call (a subagent, a patrol) didn't outlive the restart.
                    _logger.LogInformation(
                        "MCP question {QuestionId} from non-user session {Session} was interrupted by a restart; not announced",
                        entry.QuestionId, entry.SessionId);
                }

                await _handback.Ledger.UpdateAsync(entry.QuestionId, e =>
                {
                    e.Status = PendingQuestionStatus.Notified;
                    e.NotifiedAt = DateTimeOffset.UtcNow;
                    e.ResolvedAt = e.NotifiedAt;
                }, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Left interrupted: the next start tries again.
                _logger.LogWarning(ex, "Could not deliver the restart notice for MCP question {QuestionId}", entry.QuestionId);
            }
        }
    }

    private async Task PersistServerConfigAsync(string name, McpBridgeServerConfig? config, bool remove)
    {
        _logger.LogInformation(
            "PersistServerConfigAsync called: server={ServerName}, remove={Remove}",
            name, remove);

        await _configPersistLock.WaitAsync();
        try
        {
            McpBridgeConfig current;
            string? existingJson = null;

            if (File.Exists(_configPath))
            {
                existingJson = await File.ReadAllTextAsync(_configPath);
                current = JsonSerializer.Deserialize<McpBridgeConfig>(existingJson, JsonOptions)
                    ?? new McpBridgeConfig();

                // If deserialization returned null or empty McpServers but the file was non-empty,
                // the file may be corrupt — try the backup before proceeding.
                if (current.McpServers.Count == 0 && existingJson.Trim().Length > 0)
                {
                    _logger.LogWarning(
                        "Config file at {Path} deserialized to empty McpServers but file was non-empty ({Length} chars) — attempting backup recovery",
                        _configPath, existingJson.Length);

                    var backupConfig = await TryLoadFromBackupAsync(CancellationToken.None);
                    if (backupConfig is not null)
                    {
                        current = backupConfig;
                    }
                    else
                    {
                        _logger.LogError(
                            "Both config and backup failed to provide valid McpServers — aborting persist for {ServerName} to avoid data loss",
                            name);
                        return;
                    }
                }
            }
            else
            {
                _logger.LogWarning(
                    "Config file does not exist at {Path} during persist — creating new config",
                    _configPath);
                current = new McpBridgeConfig();
            }

            _logger.LogInformation(
                "PersistServerConfigAsync BEFORE modification: servers=[{Servers}]",
                string.Join(", ", current.McpServers.Keys));

            if (remove)
                current.McpServers.Remove(name);
            else if (config is not null)
                current.McpServers[name] = config;

            _logger.LogInformation(
                "PersistServerConfigAsync AFTER modification: servers=[{Servers}]",
                string.Join(", ", current.McpServers.Keys));

            var updated = JsonSerializer.Serialize(current, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true
            });

            // Create backup of the current file before writing (only if it exists and had content)
            if (existingJson is not null)
            {
                var backupPath = _configPath + ".bak";
                await File.WriteAllTextAsync(backupPath, existingJson);
            }

            // Write to temp file first, then atomically replace to prevent corruption on crash
            var tempPath = _configPath + ".tmp";
            await File.WriteAllTextAsync(tempPath, updated);
            File.Move(tempPath, _configPath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist server config change for {ServerName}", name);
        }
        finally
        {
            _configPersistLock.Release();
        }
    }

    /// <summary>
    /// Parameter names from a tool's discovered input schema, so an elicitation note can say
    /// whether a declined field is something the agent can pass on retry. Null when the schema
    /// is unknown, or when the tool is an <c>invoke_tool</c> dispatcher whose real parameters
    /// belong to the inner tool.
    /// </summary>
    private static IReadOnlyCollection<string>? GetToolParameterNames(ConnectedServer server, string toolName)
    {
        if (toolName == "invoke_tool"
            || server.Tools.FirstOrDefault(t => t.Name == toolName) is not { } tool
            || tool.JsonSchema.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!tool.JsonSchema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        return [.. properties.EnumerateObject().Select(p => p.Name)];
    }

    private async Task PublishResponseAsync<T>(
        T payload,
        string topic,
        string? correlationId,
        CancellationToken ct)
    {
        var envelope = payload.ToEnvelope(
            source: $"mcp-bridge.{_agentName}",
            correlationId: correlationId,
            headers: new Dictionary<string, string>
            {
                [WellKnownHeaders.ContentTrust] = WellKnownHeaders.ContentTrustValues.ToolOutput,
                [WellKnownHeaders.ToolProvider] = "mcp"
            });

        await _publisher.PublishAsync(topic, envelope, ct);
    }

    private async Task<MessageResult> HandleRefreshRequestAsync(MessageEnvelope envelope, CancellationToken ct)
    {
        if (envelope.Timestamp < _startupCompletedAt)
        {
            _logger.LogDebug(
                "Ignoring stale MCP refresh request from {Source} (sent at {Sent}, startup completed at {Ready})",
                envelope.Source, envelope.Timestamp, _startupCompletedAt);
            return MessageResult.Ack;
        }

        var request = envelope.GetPayload<McpMetadataRefreshRequest>();

        if (request?.ServerName is not null)
        {
            if (_connections.TryGetConfig(request.ServerName, out var config))
            {
                // Reconnect rather than refresh the stale client — this handles server restarts.
                await ConnectServerAsync(request.ServerName, config, ct);
            }
        }
        else
        {
            foreach (var name in _connections.Connected.Select(s => s.Name))
            {
                if (!_connections.TryGetConfig(name, out var config)) continue;

                try
                {
                    // Reconnect to pick up any server restarts that happened since startup.
                    // ConnectServerAsync handles its own summary publication.
                    await ConnectServerAsync(name, config, ct);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to refresh/reconnect MCP server {Name} — skipping", name);
                }
            }
        }

        return MessageResult.Ack;
    }

    private async Task RunReconnectSweepAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(_options.ReconnectSweepIntervalSeconds);
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                // A server waiting for the user to sign in would only answer 401 again; its
                // sign-in connects it when it completes.
                var disconnected = _connections.ConfiguredNames
                    .Where(name => !_connections.IsConnected(name) && !IsSignInRequired(name))
                    .ToList();

                foreach (var name in disconnected)
                {
                    if (!_connections.TryGetConfig(name, out var config)) continue;

                    _logger.LogInformation(
                        "Reconnect sweep: attempting to reconnect MCP server {Name}", name);
                    try
                    {
                        // Another caller may connect it while this one waits for the lock.
                        await ConnectServerAsync(name, config, ct, onlyIfDisconnected: true);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Reconnect sweep: failed to reconnect MCP server {Name}", name);
                    }
                }

                await RefreshStaleSurfacesAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    /// <summary>
    /// Re-reads the surface of every connected server not checked within
    /// <see cref="McpBridgeOptions.SurfaceRefreshIntervalSeconds"/>. This is the backstop for
    /// servers that change their tools without sending list_changed — including stateless HTTP
    /// servers, which have no stream to send it on.
    /// </summary>
    private async Task RefreshStaleSurfacesAsync(CancellationToken ct)
    {
        if (_options.SurfaceRefreshIntervalSeconds <= 0) return;

        var interval = TimeSpan.FromSeconds(_options.SurfaceRefreshIntervalSeconds);
        var now = DateTimeOffset.UtcNow;
        foreach (var name in _connections.Connected.Select(s => s.Name))
        {
            if (_lastSurfaceCheck.TryGetValue(name, out var last) && now - last < interval)
                continue;

            try
            {
                await RefreshSurfaceAsync(name, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Surface refresh for MCP server {Name} failed", name);
            }
        }
    }

    private void SetupConfigWatcher()
    {
        var directory = Path.GetDirectoryName(_configPath);

        if (directory is null) return;

        var fileName = Path.GetFileName(_configPath);
        _configWatcher = new FileSystemWatcher(directory, fileName)
        {
            // Include Size + FileName and subscribe to Renamed so rename-into-place
            // writes (editors, `kubectl cp`, our own File.Move persist path) are seen —
            // these were silently missed before (issue #470). The config poll is the
            // belt-and-suspenders fallback when inotify doesn't fire at all.
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size
                | NotifyFilters.FileName | NotifyFilters.CreationTime,
            EnableRaisingEvents = true
        };

        _configWatcher.Changed += OnConfigFileChanged;
        _configWatcher.Created += OnConfigFileChanged;
        _configWatcher.Renamed += OnConfigFileChanged;
    }

    private void OnConfigFileChanged(object sender, FileSystemEventArgs e)
        => TriggerReload($"watcher:{e.ChangeType}");

    /// <summary>
    /// Coordinates config reloads from both the <see cref="FileSystemWatcher"/> and the
    /// poll loop. Debounces bursts (a single save fires multiple events) to 500 ms and
    /// guards against overlapping reloads via <see cref="_reloadPending"/>.
    /// </summary>
    private void TriggerReload(string reason)
    {
        if (Interlocked.Exchange(ref _reloadPending, 1) != 0)
            return;

        _logger.LogInformation("MCP config change detected ({Reason}), reloading...", reason);
        _reloadDebounce?.Dispose();
        _reloadDebounce = new Timer(
            _ => _ = ReloadConfigAsync(),
            null,
            TimeSpan.FromMilliseconds(500),
            Timeout.InfiniteTimeSpan);
    }

    /// <summary>Reloads <c>mcp.json</c> now, as a detected edit does after its debounce. For tests.</summary>
    internal Task ReloadConfigNowAsync() => LoadConfigAndConnectAsync(CancellationToken.None);

    private async Task ReloadConfigAsync()
    {
        try
        {
            await LoadConfigAndConnectAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reloading MCP config");
        }
        finally
        {
            Interlocked.Exchange(ref _reloadPending, 0);
        }
    }

    /// <summary>
    /// Polling fallback for config changes. The <see cref="FileSystemWatcher"/> can miss
    /// changes entirely on some network/overlay filesystems (e.g. Longhorn PVCs), so we
    /// also stat the file's last-write time and size on an interval and reload when it
    /// differs from the last-seen stamp. See issue #470.
    /// </summary>
    private async Task RunConfigPollAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(_options.ConfigPollIntervalSeconds);
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (ConfigChangedSinceLastSeen())
                    TriggerReload("poll");
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    /// <summary>
    /// Last-write time + length of the config file — cheap to read and sufficient to
    /// detect operator edits. Stored after each load so the bridge's own writes don't
    /// re-trigger a reload.
    /// </summary>
    internal readonly record struct ConfigStamp(DateTime LastWriteUtc, long Length);

    /// <summary>Reads the current <see cref="ConfigStamp"/>, or null if the file is absent/unreadable.</summary>
    internal static ConfigStamp? ReadConfigStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new ConfigStamp(info.LastWriteTimeUtc, info.Length) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// True when the config file's stamp differs from the last-seen value. Updates the
    /// last-seen stamp as a side effect so a persistently-unreadable/corrupt file is only
    /// retried when it actually changes again, not on every poll tick.
    /// </summary>
    private bool ConfigChangedSinceLastSeen()
    {
        var current = ReadConfigStamp(_configPath);
        if (current is null)
            return false;

        lock (_stampGate)
        {
            if (_lastConfigStamp is { } last && current.Value == last)
                return false;

            _lastConfigStamp = current;
            return true;
        }
    }

    private Task DisposeClientsAsync() => _connections.RetireAllAsync(ShutdownGrace);

    /// <summary>
    /// Walks the exception chain looking for a <see cref="TokenAcquisitionException"/>
    /// whose code indicates that the user must sign in (they never have, or the refresh
    /// failed). Surfaces
    /// as a dedicated <c>auth_required</c> tool error so the LLM stops retrying and
    /// reports a clear actionable message instead.
    /// </summary>
    internal static TokenAcquisitionException? FindReauthRequired(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is TokenAcquisitionException tae
                && tae.Code == TokenAcquisitionException.Codes.NotAuthenticated)
            {
                return tae;
            }
        }
        return null;
    }

    /// <summary>
    /// Expands <c>${VAR_NAME}</c> placeholders in <paramref name="value"/> using
    /// <see cref="Environment.GetEnvironmentVariable"/>. Unset variables expand to an empty string.
    /// </summary>
    private static string ExpandEnvVars(string value) =>
        System.Text.RegularExpressions.Regex.Replace(
            value,
            @"\$\{([^}]+)\}",
            m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? string.Empty);

    /// <summary>
    /// Records a call in the session's recent calls (#853), on the configured server an
    /// aggregator routed it to as well (#856), so a watch on that server can tell its echo.
    /// </summary>
    private McpRecentCalls.Call StartEchoCall(
        string sessionId, string serverName, string toolName, Dictionary<string, object?> arguments)
    {
        if (RoutedCallOf(serverName, toolName, arguments) is not { } routed)
            return _recentCalls.Start(sessionId, serverName, toolName);

        _logger.LogDebug("Recording {Server}/{Tool} as a call on {RoutedServer}/{RoutedTool} for watch echoes",
            serverName, toolName, routed.Server, routed.Tool);
        return _recentCalls.Start(sessionId, serverName, routed.Tool, routed.Server);
    }

    /// <summary>
    /// The downstream server and tool a call through an aggregator reaches: <c>invoke_tool</c>
    /// with <c>serverName</c> and <c>toolName</c>, or a typed <c>&lt;server&gt;__&lt;tool&gt;</c>
    /// tool (split at the longest prefix that names a configured server). Only for a server
    /// named as an aggregator, as the <c>invoke_tool</c> unwrap judges one. Null unless the bridge
    /// has a server of that name configured itself, and when that server marks the tool read-only,
    /// since such a call changes nothing there.
    /// </summary>
    private (string Server, string Tool)? RoutedCallOf(
        string serverName, string toolName, Dictionary<string, object?> arguments)
    {
        if (!serverName.Contains("aggregator", StringComparison.OrdinalIgnoreCase))
            return null;

        string? downstream = null, innerTool = null;
        if (toolName == "invoke_tool")
        {
            downstream = GetStringArgument(arguments, "serverName");
            innerTool = GetStringArgument(arguments, "toolName");
        }
        else
        {
            for (var split = toolName.LastIndexOf("__", StringComparison.Ordinal);
                 split > 0;
                 split = toolName.LastIndexOf("__", split - 1, StringComparison.Ordinal))
            {
                if (split + 2 < toolName.Length && _connections.IsConfigured(toolName[..split]))
                {
                    downstream = toolName[..split];
                    innerTool = toolName[(split + 2)..];
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(downstream)
            || string.IsNullOrWhiteSpace(innerTool)
            || string.Equals(downstream, serverName, StringComparison.OrdinalIgnoreCase)
            || !_connections.IsConfigured(downstream))
            return null;

        if (_connections.TryGet(downstream, out var server)
            && server.Tools.FirstOrDefault(t => string.Equals(t.Name, innerTool, StringComparison.Ordinal))
                ?.ProtocolTool.Annotations?.ReadOnlyHint == true)
            return null;

        return (downstream, innerTool);
    }

    /// <summary>
    /// Extracts a string value from a parsed argument dictionary, handling
    /// the <see cref="JsonElement"/> boxing that System.Text.Json produces
    /// when deserializing to <c>Dictionary&lt;string, object?&gt;</c>.
    /// </summary>
    private static string? GetStringArgument(Dictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var val)) return null;
        return val switch
        {
            JsonElement je when je.ValueKind == JsonValueKind.String => je.GetString(),
            JsonElement je => je.GetRawText(),
            string s => s,
            _ => val?.ToString()
        };
    }

    public async ValueTask DisposeAsync()
    {
        _configWatcher?.Dispose();
        _reloadDebounce?.Dispose();

        if (_sweepCts is not null)
        {
            await _sweepCts.CancelAsync();
            if (_reconnectSweepTask is not null)
                await _reconnectSweepTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (_configPollTask is not null)
                await _configPollTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _sweepCts.Dispose();
        }

        await DisposeClientsAsync();

        if (_invokeSubscription is not null)
            await _invokeSubscription.DisposeAsync();
        if (_refreshSubscription is not null)
            await _refreshSubscription.DisposeAsync();
        if (_manageSubscription is not null)
            await _manageSubscription.DisposeAsync();

        _configPersistLock.Dispose();

        // The same order as StopAsync: parked calls first, tasks' questions once the tasks see the stop.
        _handback.AbandonParkedForShutdown();
        if (!_lifetime.IsCancellationRequested)
            await _lifetime.CancelAsync();
        _handback.AbandonAllForShutdown();
        _handback.Dispose();
    }
}
