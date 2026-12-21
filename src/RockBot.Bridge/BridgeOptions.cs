using System.Security.Cryptography;
using System.Text;

namespace RockBot.Bridge;

/// <summary>The bridge's settings, bound from the <c>Bridge</c> configuration section.</summary>
public sealed class BridgeOptions
{
    /// <summary>The token the Host presents. Required.</summary>
    public string? HostToken { get; set; }

    /// <summary>
    /// The token <c>rb</c> presents from the sandbox: MCP search, call, read and prompt only, through the same
    /// path and the same approval gate as the Host's. Optional; without it the sandbox has no bridge.
    /// </summary>
    public string? SandboxToken { get; set; }

    /// <summary>Model providers by alias: the real keys, which no other container holds.</summary>
    public Dictionary<string, UpstreamModel> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>MCP servers by name. Edited by the user only; the model can see them but never change them.</summary>
    public Dictionary<string, McpServerSettings> Servers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A2A agents by name, with their keys. Edited by the user only, like the servers; a name that is
    /// also a server's is not used.
    /// </summary>
    public Dictionary<string, A2AAgentSettings> Agents { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Inbound A2A: which agents may ask rockbot for something, and where they reach it.</summary>
    public InboundSettings Inbound { get; set; } = new();

    /// <summary>How often servers that are not connected are tried again.</summary>
    public int ReconnectSweepSeconds { get; set; } = 60;

    /// <summary>How often a connected server's tool list is checked, for servers that cannot say it changed.</summary>
    public int SurfaceRefreshMinutes { get; set; } = 5;

    /// <summary>Most one connect attempt (initialize and the first tools/list) may take.</summary>
    public int ConnectTimeoutSeconds { get; set; } = 30;

    /// <summary>Where the bridge keeps what it must not lose, such as OAuth tokens. <c>/data</c> in the container.</summary>
    public string DataDirectory { get; set; } = "data";

    /// <summary>How long the user has to finish an OAuth sign-in in the browser.</summary>
    public double SignInMinutes { get; set; } = 10;

    /// <summary>
    /// How often a server that needs a new sign-in is tried anyway, while it still has tokens: a
    /// refresh can fail because the authorization server was down, not only because the grant was revoked.
    /// </summary>
    public double SignedOutRetryMinutes { get; set; } = 10;

    /// <summary>
    /// What the agent may do without asking: calls that change something and match a rule run at
    /// once. Edited by the user only; the bridge proposes rules, it never adds one.
    /// </summary>
    public List<AutonomyRule> Autonomy { get; set; } = [];

    /// <summary>Where the Host takes events, such as an approved call's result (<c>http://host:8080</c>). Without it, results stay with their approval.</summary>
    public string? HostUrl { get; set; }

    /// <summary>How long an approval waits for the user before it expires.</summary>
    public double ApprovalDays { get; set; } = 7;

    /// <summary>How many approvals of the same call, within 30 days, make the bridge propose a rule for it.</summary>
    public int ProposalThreshold { get; set; } = 3;

    /// <summary>Push notifications to the user's phone (ntfy).</summary>
    public Push.PushSettings Push { get; set; } = new();

    /// <summary>The user's location source (an OwnTracks Recorder); the kernel follows its time zone (#973).</summary>
    public Location.LocationSettings Location { get; set; } = new();

    /// <summary>Most operations (tasks on servers) running at once, in all.</summary>
    public int MaxOperations { get; set; } = 20;

    /// <summary>Most operations one session may have running.</summary>
    public int MaxOperationsPerSession { get; set; } = 5;

    /// <summary>Shortest and longest wait between polls of a task, whatever the server suggests.</summary>
    public int TaskPollMinMs { get; set; } = 1000;

    public int TaskPollMaxMs { get; set; } = 30_000;

    /// <summary>Polls in a row that may fail before a task is reported lost.</summary>
    public int TaskPollFailureLimit { get; set; } = 20;

    /// <summary>How long a question waits for the user before it lapses (the server is told "cancel").</summary>
    public double QuestionHours { get; set; } = 24;

    /// <summary>How often undelivered endings are sent again and unanswered questions checked.</summary>
    public double OperationSweepSeconds { get; set; } = 30;

    /// <summary>How long a watch runs before it must be set again, and the most it can be renewed to.</summary>
    public double WatchDays { get; set; } = 14;

    public double WatchMaxDays { get; set; } = 90;

    /// <summary>Most watches one session may have.</summary>
    public int MaxWatchesPerSession { get; set; } = 10;

    /// <summary>A burst of change notifications within this time is read once.</summary>
    public int WatchDebounceMs { get; set; } = 2000;

    /// <summary>A change a session's own call made within this time before it is not delivered to it as news.</summary>
    public double WatchEchoGraceSeconds { get; set; } = 10;

    /// <summary>How long a server has to acknowledge a listen stream, and the longest the bridge keeps one open.</summary>
    public double ListenAckSeconds { get; set; } = 10;

    public double ListenMaxMinutes { get; set; } = 20;

    /// <summary>Wait before opening a failed listen stream again, doubling up to the maximum.</summary>
    public int ListenRetryMinMs { get; set; } = 500;

    public int ListenRetryMaxMs { get; set; } = 60_000;

    /// <summary>Most questions one call may ask; a server asking more is declined.</summary>
    public int MaxQuestionsPerCall { get; set; } = 3;

    /// <summary>The sandbox's file API, for servers that move files (<see cref="McpServerSettings.Files"/>).</summary>
    public WorkspaceSettings Workspace { get; set; } = new();

    /// <summary>The cheap decision model behind <c>/decide</c> (<c>rb decide</c>).</summary>
    public DecisionSettings Decision { get; set; } = new();
}

/// <summary>Where the bridge reads and saves workspace files, with a token that can do only that.</summary>
public sealed class WorkspaceSettings
{
    /// <summary>The sandbox's URL (<c>http://sandbox:8080</c>).</summary>
    public string? Url { get; set; }

    /// <summary>The sandbox's <c>Sandbox:BridgeToken</c>: read any file, write under <c>inbox/</c>.</summary>
    public string? Token { get; set; }
}

/// <summary>
/// A server that moves files through its own <c>/attachments</c> endpoints, as MarimerLLC/onedrive-mcp
/// and Adjutant do: the bridge sends workspace files to it and saves files from it in <c>inbox/</c>,
/// so the bytes never pass through the model.
/// </summary>
public sealed class McpFileSettings
{
    /// <summary>The staging endpoint, relative to the server's URL: <c>POST</c> stages a file, <c>GET</c>/<c>DELETE {id}</c> fetch and drop one.</summary>
    public string EndpointPath { get; set; } = "/attachments";

    /// <summary>Files up to this size go inline as <c>base64Content</c>; larger ones are staged and sent as <c>attachmentId</c>.</summary>
    public long InlineMaxBytes { get; set; } = 256 * 1024;

    /// <summary>
    /// Tool to the array argument whose items may name a workspace file as <c>{"path": "..."}</c>, such as
    /// <c>upload_file</c> to <c>files</c>. The bridge reads the file when the call runs, after any approval.
    /// </summary>
    public Dictionary<string, string> Uploads { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Tool to the arguments set on every call to it, such as <c>download_file</c> to <c>{"mode": "stash"}</c>.
    /// A result naming an <c>attachmentId</c> is fetched and saved under <c>inbox/</c>.
    /// </summary>
    public Dictionary<string, Dictionary<string, string>> Downloads { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Why these settings cannot be used, or null. The staging path stays on the server's own
    /// origin: an absolute or protocol-relative path would carry the server's keys to another host,
    /// so it is refused here (and again, in <c>McpFiles.SendServerAsync</c>, before any header is sent).
    /// </summary>
    internal string? Problem() =>
        !EndpointPath.StartsWith('/') || EndpointPath.StartsWith("//", StringComparison.Ordinal)
        || EndpointPath.Contains("://", StringComparison.Ordinal) || EndpointPath.Contains('\\')
        || EndpointPath.Contains('?') || EndpointPath.Contains('#')
        || !Uri.TryCreate(EndpointPath, UriKind.Relative, out _)
            ? "its Files EndpointPath must be a path on the server, such as /attachments"
        : null;

    internal bool Moves(string tool) => Uploads.ContainsKey(tool) || Downloads.ContainsKey(tool);
}

/// <summary>
/// One autonomy rule: calls to <see cref="Tool"/> on <see cref="Server"/> run without approval
/// when every argument named in <see cref="Arguments"/> matches its pattern.
/// </summary>
public sealed class AutonomyRule
{
    /// <summary>Shown in the log when the rule lets a call through.</summary>
    public string? Name { get; set; }

    public string? Server { get; set; }

    /// <summary>A tool name, or <c>*</c> for every tool on the server.</summary>
    public string? Tool { get; set; }

    /// <summary>
    /// Argument name to pattern: <c>*</c> matches any run of characters and <c>?</c> one, ignoring
    /// case. A string argument is matched as it is; any other value as its JSON. Arguments not
    /// named here may be anything.
    /// </summary>
    public Dictionary<string, string> Arguments { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>Where one model alias's calls go, and with which key.</summary>
public sealed class UpstreamModel
{
    /// <summary><c>Anthropic</c> or <c>OpenAICompatible</c>.</summary>
    public string Provider { get; set; } = "Anthropic";

    /// <summary>Base URL. Default for Anthropic: <c>https://api.anthropic.com</c>. Required for <c>OpenAICompatible</c>.</summary>
    public string? Endpoint { get; set; }

    /// <summary>The provider key. Optional for a local OpenAI-compatible server.</summary>
    public string? ApiKey { get; set; }
}

/// <summary>
/// A watch the bridge sets for the calling session after a call to one of <see cref="Tools"/>
/// succeeds, unless the session watches that resource already: what the user wants watched
/// whether or not the model thinks of it (a poll the agent organizes, for its milestones).
/// </summary>
public sealed class McpAutoWatch
{
    public List<string> Tools { get; set; } = [];

    /// <summary>The resource, with <c>{name}</c> filled from the result's JSON (the first property of that name) or the call's arguments.</summary>
    public string? Uri { get; set; }

    public string? Purpose { get; set; }

    /// <summary>What the agent does on a change, quoted as the user's: this configuration is theirs.</summary>
    public string? Instructions { get; set; }

    /// <summary>A yes/no question the decision model asks of each change; a confident no doesn't wake the session.</summary>
    public string? Condition { get; set; }

    /// <summary>How sure a no must be to skip a change (default 0.9).</summary>
    public double? MinConfidence { get; set; }

    /// <summary>Changes in a row that may be skipped before one wakes the session anyway (default 6; 0: no limit).</summary>
    public int? MaxSkips { get; set; }
}

/// <summary>One MCP server the bridge connects to.</summary>
public sealed class McpServerSettings
{
    /// <summary>The server's HTTP endpoint. Required.</summary>
    public string? Url { get; set; }

    /// <summary><c>auto</c> (default), <c>sse</c> or <c>streamable-http</c>.</summary>
    public string? TransportMode { get; set; }

    /// <summary>Headers sent with every request, such as an API key. Kept in user-secrets or the environment.</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When not empty, only these tools are offered.</summary>
    public List<string> AllowedTools { get; set; } = [];

    /// <summary>Tools never offered, even when allowed.</summary>
    public List<string> DeniedTools { get; set; } = [];

    /// <summary>Seconds the bridge waits for one call.</summary>
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// Whether the tools' own <c>readOnlyHint</c> and <c>destructiveHint</c> decide what needs
    /// approval. Set it to false for a server that relays other servers' tools (an aggregator), whose
    /// hints say nothing about the tools behind them: then every tool needs approval unless
    /// <see cref="ToolEffects"/> says otherwise.
    /// </summary>
    public bool TrustAnnotations { get; set; } = true;

    /// <summary>Tool name to effect (<c>read-only</c>, <c>writes</c> or <c>destructive</c>), overriding what the tool says.</summary>
    public Dictionary<string, string> ToolEffects { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether calls with a session to tell are sent as tasks (the Tasks extension), so a slow tool
    /// runs in the background as an operation. The server decides per tool: one that doesn't run as
    /// a task answers at once as usual.
    /// </summary>
    public bool Tasks { get; set; }

    /// <summary>How long a task may run before the bridge cancels it and reports it timed out.</summary>
    public double TaskTimeoutMinutes { get; set; } = 60;

    /// <summary>
    /// <c>ask-user</c>: the server may ask the user questions during a call (MCP elicitation), which
    /// the bridge hands to the user and only the user answers. Default: <c>off</c>, and the bridge
    /// doesn't tell the server it can ask. Questions asking for a secret are declined unseen.
    /// </summary>
    public string? Elicitation { get; set; }

    internal bool AsksUser => string.Equals(Elicitation?.Trim(), "ask-user", StringComparison.OrdinalIgnoreCase);

    /// <summary><c>oauth</c>: the user signs in, and the bridge keeps and refreshes the tokens. Default: none.</summary>
    public string? Auth { get; set; }

    /// <summary>The OAuth client, when the server's authorization server doesn't register one itself.</summary>
    public McpOAuthSettings OAuth { get; set; } = new();

    /// <summary>How the server takes and gives files, when it does; see <see cref="McpFileSettings"/>.</summary>
    public McpFileSettings Files { get; set; } = new();

    /// <summary>Watches the bridge sets itself after certain calls; see <see cref="McpAutoWatch"/>.</summary>
    public List<McpAutoWatch> AutoWatch { get; set; } = [];

    internal bool UsesOAuth => string.Equals(Auth?.Trim(), "oauth", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What the connection itself depends on: endpoint, transport, headers and OAuth client (the
    /// credentials). A connection made under another identity must not serve under this one.
    /// </summary>
    internal string Identity() => Hash(
        $"{Url}\u001f{TransportMode?.ToLowerInvariant()}\u001f" +
        string.Join('\u001e', Headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase)
            .Select(h => $"{h.Key.ToLowerInvariant()}\u001f{h.Value}")) +
        (UsesOAuth ? $"\u001foauth\u001f{OAuth.ClientIdentity()}\u001f{OAuth.ClientSecret}\u001f{string.Join(' ', OAuth.Scopes)}" : ""));

    /// <summary>Everything in the settings; a change means the server is connected again.</summary>
    internal string Signature() => Hash(
        $"{Identity()}\u001d{string.Join('\u001e', AllowedTools.Order(StringComparer.Ordinal))}" +
        $"\u001d{string.Join('\u001e', DeniedTools.Order(StringComparer.Ordinal))}\u001d{TimeoutSeconds}\u001d{AsksUser}");

    /// <summary>Whether the tool may be offered and called under these settings.</summary>
    internal bool Offers(string tool) =>
        (AllowedTools.Count == 0 || AllowedTools.Contains(tool, StringComparer.Ordinal))
        && !DeniedTools.Contains(tool, StringComparer.Ordinal);

    /// <summary>Why these settings cannot be used, or null.</summary>
    internal string? Problem() =>
        string.IsNullOrWhiteSpace(Url) ? "it has no Url"
        : !Uri.TryCreate(Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ? "its Url is not an http or https URL"
        : !string.IsNullOrWhiteSpace(Auth) && !UsesOAuth ? $"its Auth is \"{Auth}\"; the only value is \"oauth\""
        // Unknown modes fail closed (lesson 29) rather than quietly meaning off.
        : !string.IsNullOrWhiteSpace(Elicitation) && !AsksUser && !string.Equals(Elicitation.Trim(), "off", StringComparison.OrdinalIgnoreCase)
            ? $"its Elicitation is \"{Elicitation}\"; the values are \"ask-user\" and \"off\""
        // A static token beside OAuth would decide which credentials a request carries (lesson 13).
        : UsesOAuth && Headers.ContainsKey("Authorization") ? "it has both Auth \"oauth\" and an Authorization header"
        : UsesOAuth && OAuth.Problem() is { } oauth ? oauth
        // A staging path that left the server's origin would carry its keys to another host.
        : Files.Problem();

    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

/// <summary>One A2A agent the bridge sends messages to.</summary>
public sealed class A2AAgentSettings
{
    /// <summary>
    /// The agent's JSON-RPC endpoint. Required. Messages, and the keys in <see cref="Headers"/>, go
    /// only here, whatever the agent's card names; the card is read from this URL's origin.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>Headers sent with every request, such as an API key. Kept in user-secrets or the environment.</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// <c>read-only</c>, <c>writes</c> (default) or <c>destructive</c>: whether a message to it needs the
    /// user's approval, as for MCP tools. An agent can act on what it is told, and the bridge can't see
    /// inside a message, so the default is to ask.
    /// </summary>
    public string Effect { get; set; } = "writes";

    /// <summary>Seconds the bridge waits for the agent to answer or accept a message.</summary>
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>How long a task may run before the bridge cancels it and reports it timed out.</summary>
    public double TaskTimeoutMinutes { get; set; } = 60;

    /// <summary>Why these settings cannot be used, or null.</summary>
    internal string? Problem() =>
        string.IsNullOrWhiteSpace(Url) ? "it has no Url"
        : !Uri.TryCreate(Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ? "its Url is not an http or https URL"
        : Effect is not ("read-only" or "writes" or "destructive") ? $"its Effect is \"{Effect}\"; the values are \"read-only\", \"writes\" and \"destructive\""
        : null;
}

/// <summary>Inbound A2A. Off until <see cref="Port"/> is set; a change takes a restart.</summary>
public sealed class InboundSettings
{
    /// <summary>The listener's own port, which serves only the agent card and the A2A endpoint (0 picks one, for tests).</summary>
    public int? Port { get; set; }

    /// <summary>The endpoint URL the card names, as callers reach it (behind a proxy, say). Default: localhost and the port.</summary>
    public string? PublicUrl { get; set; }

    public string Name { get; set; } = "rockbot";

    public string Description { get; set; } =
        "A personal assistant agent. Ask in plain language; it may ask you for details, and anything consequential waits for its user's approval.";

    /// <summary>Callers by name, each with the key it presents (<c>X-Api-Key</c> or a bearer token). Unknown callers are refused.</summary>
    public Dictionary<string, InboundCaller> Callers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long a caller's task waits for the agent's reply before it fails.</summary>
    public double ReplyTimeoutMinutes { get; set; } = 30;
}

public sealed class InboundCaller
{
    /// <summary>The caller's key. Kept in user-secrets or the environment.</summary>
    public string? Key { get; set; }
}

/// <summary>The OAuth client for a server. All optional: by default the bridge registers itself.</summary>
public sealed class McpOAuthSettings
{
    /// <summary>A client registered with the authorization server ahead of time.</summary>
    public string? ClientId { get; set; }

    /// <summary>That client's secret, for a confidential client.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>An https URL of a client ID metadata document, for servers that take one.</summary>
    public string? ClientMetadataUrl { get; set; }

    /// <summary>Scopes to ask for when the server doesn't say which it wants.</summary>
    public List<string> Scopes { get; set; } = [];

    /// <summary>Which client the tokens belong to: tokens never move to another client.</summary>
    internal string ClientIdentity() =>
        !string.IsNullOrWhiteSpace(ClientId) ? $"id:{ClientId.Trim()}"
        : !string.IsNullOrWhiteSpace(ClientMetadataUrl) ? $"cimd:{ClientMetadataUrl.Trim()}"
        : "registered";

    internal string? Problem() =>
        string.IsNullOrWhiteSpace(ClientMetadataUrl) ? null
        // Lesson 16: the authorization server fetches it, and only over https.
        : !Uri.TryCreate(ClientMetadataUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            ? "its OAuth ClientMetadataUrl is not an https URL"
        : null;
}
