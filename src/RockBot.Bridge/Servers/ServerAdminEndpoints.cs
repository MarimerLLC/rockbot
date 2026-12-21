using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using RockBot.Bridge.Mcp;

namespace RockBot.Bridge.Servers;

/// <summary>One MCP server or A2A agent the user manages, with its settings masked.</summary>
/// <param name="Source"><c>config</c> (bridge.json or the environment: read-only here) or <c>user</c> (added here).</param>
/// <param name="Settings">The settings, with every secret shown as <see cref="ServerAdminEndpoints.SecretMask"/>.</param>
/// <param name="Status">Why it is not connected or usable, in words, or null when it is fine.</param>
public sealed record ServerEntry(string Name, string Source, JsonElement Settings, string? Status);

/// <summary>GET /servers: every MCP server and A2A agent the bridge knows.</summary>
public sealed record ServersView(IReadOnlyList<ServerEntry> Mcp, IReadOnlyList<ServerEntry> A2a);

/// <summary>
/// The user's MCP servers and A2A agents, added and removed through the web UI and kept in the
/// bridge's data directory. Only the Host's token opens these; the model never reaches them, and
/// no secret here ever leaves the bridge: reads show <see cref="SecretMask"/>, and a write that
/// sends the mask back keeps the value stored.
/// </summary>
public static class ServerAdminEndpoints
{
    /// <summary>What a secret shows as on every read. Sending it back on a write keeps the value
    /// stored for that header (or the OAuth client secret); the web UI shows the same mask.</summary>
    public const string SecretMask = "••••••";

    private const string Config = "config";
    private const string User = "user";

    private static readonly Regex NamePattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled);

    // Settings go out masked and into the store as they are written in bridge.json: property
    // names as declared, header and tool names untouched — no naming policy on dictionary keys.
    private static readonly JsonSerializerOptions SettingsJson = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static IEndpointRouteBuilder MapServerAdminEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/servers", (IOptionsMonitor<BridgeOptions> options, IConfiguration configuration,
                McpServerConnections connections, McpConnector connector, McpOAuth oauth) =>
            Results.Ok(View(options.CurrentValue, configuration, connections, connector, oauth)))
            .RequireHostToken();

        // Only names and actions are logged, never what the body carried.
        app.MapPut("/servers/mcp/{name}", (string name, McpServerSettings body, ManagedServerStore store,
                IOptionsMonitor<BridgeOptions> options, IConfiguration configuration, ILoggerFactory loggers) =>
            PutMcp(name, body, store, options.CurrentValue, configuration, loggers.CreateLogger("ServerAdminEndpoints")))
            .RequireHostToken();

        app.MapDelete("/servers/mcp/{name}", (string name, ManagedServerStore store,
                IConfiguration configuration, ILoggerFactory loggers) =>
            DeleteMcp(name, store, configuration, loggers.CreateLogger("ServerAdminEndpoints")))
            .RequireHostToken();

        app.MapPut("/servers/a2a/{name}", (string name, A2AAgentSettings body, ManagedServerStore store,
                IOptionsMonitor<BridgeOptions> options, IConfiguration configuration, ILoggerFactory loggers) =>
            PutA2a(name, body, store, options.CurrentValue, configuration, loggers.CreateLogger("ServerAdminEndpoints")))
            .RequireHostToken();

        app.MapDelete("/servers/a2a/{name}", (string name, ManagedServerStore store,
                IConfiguration configuration, ILoggerFactory loggers) =>
            DeleteA2a(name, store, configuration, loggers.CreateLogger("ServerAdminEndpoints")))
            .RequireHostToken();

        return app;
    }

    private static ServersView View(BridgeOptions current, IConfiguration configuration,
        McpServerConnections connections, McpConnector connector, McpOAuth oauth)
    {
        var configServers = DefinedIn(configuration, "Bridge:Servers");
        var configAgents = DefinedIn(configuration, "Bridge:Agents");
        return new ServersView(
            [.. current.Servers.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase)
                .Select(s => new ServerEntry(s.Key, configServers.Contains(s.Key) ? Config : User,
                    Masked(s.Value), McpStatus(s.Key, connections, connector, oauth)))],
            [.. current.Agents.OrderBy(a => a.Key, StringComparer.OrdinalIgnoreCase)
                .Select(a => new ServerEntry(a.Key, configAgents.Contains(a.Key) ? Config : User,
                    Masked(a.Value), AgentStatus(current, a.Key, a.Value)))]);
    }

    private static string McpStatus(string name, McpServerConnections connections, McpConnector connector, McpOAuth oauth) =>
        connections.TryGet(name, out var server) ? $"connected ({server.Tools.Count} tools)"
        : oauth.IsRequired(name) ? "needs sign-in"
        : connector.LastError(name) ?? "not connected yet";

    private static string? AgentStatus(BridgeOptions current, string name, A2AAgentSettings settings) =>
        current.Servers.ContainsKey(name) ? "its name is also an MCP server's, so it is not used"
        : settings.Problem();

    /// <summary>The names bridge.json or the environment defines under <paramref name="section"/>.
    /// The store is not a configuration source, so these are exactly the read-only ones. A child's
    /// <see cref="IConfigurationSection.Path"/> is the full path; its Key is only the last segment.</summary>
    private static HashSet<string> DefinedIn(IConfiguration configuration, string section) =>
        [.. configuration.GetSection(section).GetChildren()
            .Select(child => child.Path[(section.Length + 1)..].Split(':', 2)[0])
            .ToHashSet(StringComparer.OrdinalIgnoreCase)];

    private static IResult PutMcp(string name, McpServerSettings body, ManagedServerStore store, BridgeOptions current,
        IConfiguration configuration, ILogger logger)
    {
        if (!IsValidName(name))
            return BadName(name);
        if (DefinedIn(configuration, "Bridge:Servers").Contains(name))
            return ReadOnly(name, "MCP server");
        if (current.Agents.ContainsKey(name))
            return Results.Problem($"MCP server '{name}' cannot take a name an A2A agent already uses.",
                statusCode: StatusCodes.Status409Conflict);
        if (Normalize(body) is { } duplicate)
            return Results.Problem(duplicate, statusCode: StatusCodes.Status400BadRequest);
        var stored = TryGet(store.Servers, name);
        // A write may send the URL back as every read shows it — the userinfo, the query and the
        // fragment masked — and the stored URL, the key in it and all, is what the server keeps.
        // A mask anywhere else in the URL is a key that only applies to the original URL: it is
        // refused rather than stored, so it can never travel to a destination the bridge cannot
        // restore it for (a changed host, say), just as a masked header is not.
        if (stored is { } s && body.Url == ShownUrl(s.Url))
            body.Url = s.Url;
        else if (body.Url is not null && body.Url.Contains(SecretMask, StringComparison.Ordinal))
            return Results.Problem("type the URL again: it held a key that only applies to the original URL",
                statusCode: StatusCodes.Status400BadRequest);
        if (RestoreSecrets(body, stored) is { } secret)
            return Results.Problem(secret, statusCode: StatusCodes.Status400BadRequest);
        if (body.Problem() is { } problem)
            return Results.Problem($"MCP server '{name}' is not usable: {problem}.", statusCode: StatusCodes.Status400BadRequest);

        var replaced = store.SetServer(name, body);
        logger.LogInformation("MCP server {Name} {Action} by the user", name, replaced ? "updated" : "added");
        return Results.Ok(Masked(body));
    }

    private static IResult DeleteMcp(string name, ManagedServerStore store, IConfiguration configuration, ILogger logger)
    {
        if (!IsValidName(name))
            return BadName(name);
        var removed = store.RemoveServer(name);
        if (DefinedIn(configuration, "Bridge:Servers").Contains(name))
        {
            // The name is the configuration's, but the store may still hold an entry from an
            // earlier life, shadowed by it: removing that is not editing the configuration,
            // and the entry's secrets should not linger. Only a name the store does not hold
            // is read-only.
            if (!removed)
                return ReadOnly(name, "MCP server");
        }
        else if (!removed)
            return Results.Problem($"There is no MCP server '{name}'.", statusCode: StatusCodes.Status404NotFound);
        logger.LogInformation("MCP server {Name} removed by the user", name);
        return Results.NoContent();
    }

    private static IResult PutA2a(string name, A2AAgentSettings body, ManagedServerStore store, BridgeOptions current,
        IConfiguration configuration, ILogger logger)
    {
        if (!IsValidName(name))
            return BadName(name);
        if (DefinedIn(configuration, "Bridge:Agents").Contains(name))
            return ReadOnly(name, "A2A agent");
        if (current.Servers.ContainsKey(name))
            return Results.Problem($"A2A agent '{name}' cannot take a name an MCP server already uses.",
                statusCode: StatusCodes.Status409Conflict);
        if (Normalize(body) is { } duplicate)
            return Results.Problem(duplicate, statusCode: StatusCodes.Status400BadRequest);
        var stored = TryGet(store.Agents, name);
        // As for an MCP server: the URL may come back as every read shows it (userinfo, query and
        // fragment masked) and keep its stored key; a mask anywhere else in it is refused.
        if (stored is { } s && body.Url == ShownUrl(s.Url))
            body.Url = s.Url;
        else if (body.Url is not null && body.Url.Contains(SecretMask, StringComparison.Ordinal))
            return Results.Problem("type the URL again: it held a key that only applies to the original URL",
                statusCode: StatusCodes.Status400BadRequest);
        if (RestoreSecrets(body, stored) is { } secret)
            return Results.Problem(secret, statusCode: StatusCodes.Status400BadRequest);
        if (body.Problem() is { } problem)
            return Results.Problem($"A2A agent '{name}' is not usable: {problem}.", statusCode: StatusCodes.Status400BadRequest);

        var replaced = store.SetAgent(name, body);
        logger.LogInformation("A2A agent {Name} {Action} by the user", name, replaced ? "updated" : "added");
        return Results.Ok(Masked(body));
    }

    private static IResult DeleteA2a(string name, ManagedServerStore store, IConfiguration configuration, ILogger logger)
    {
        if (!IsValidName(name))
            return BadName(name);
        var removed = store.RemoveAgent(name);
        if (DefinedIn(configuration, "Bridge:Agents").Contains(name))
        {
            // As for an MCP server: a shadowed entry the store still holds is removed, its
            // secrets should not linger; only a name the store does not hold is read-only.
            if (!removed)
                return ReadOnly(name, "A2A agent");
        }
        else if (!removed)
            return Results.Problem($"There is no A2A agent '{name}'.", statusCode: StatusCodes.Status404NotFound);
        logger.LogInformation("A2A agent {Name} removed by the user", name);
        return Results.NoContent();
    }

    private static bool IsValidName(string name) => NamePattern.IsMatch(name);

    /// <summary>A JSON body or file can say <c>null</c> where the settings declare a collection or
    /// an object, and the null would trip the bridge later: replace every null with the empty
    /// default the settings declare. Headers also get the case-insensitive comparer header names
    /// need — JSON gives the dictionary the default, case-sensitive one, and checks such as
    /// "OAuth with an Authorization header" rely on that. Null when fine, otherwise the header
    /// named twice. The store's <see cref="ManagedServerStore.Load"/> runs it too, on what it reads.</summary>
    internal static string? Normalize(McpServerSettings settings)
    {
        settings.Headers ??= [];
        settings.AllowedTools ??= [];
        settings.DeniedTools ??= [];
        settings.ToolEffects ??= [];
        settings.Files ??= new();
        settings.Files.Uploads ??= [];
        settings.Files.Downloads ??= [];
        settings.AutoWatch ??= [];
        settings.OAuth ??= new();
        settings.OAuth.Scopes ??= [];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in settings.Headers)
            if (!headers.TryAdd(key, value))
                return $"the header '{key}' is given more than once";
        settings.Headers = headers;
        return null;
    }

    /// <summary>The same for an agent: its Headers never null, with the case-insensitive comparer
    /// header names need. Null when fine, otherwise the header named twice.</summary>
    internal static string? Normalize(A2AAgentSettings settings)
    {
        settings.Headers ??= [];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in settings.Headers)
            if (!headers.TryAdd(key, value))
                return $"the header '{key}' is given more than once";
        settings.Headers = headers;
        return null;
    }

    private static IResult BadName(string name) =>
        Results.Problem($"'{name}' is not a valid name: 1 to 64 characters of letters, digits, '-' or '_'.",
            statusCode: StatusCodes.Status400BadRequest);

    private static IResult ReadOnly(string name, string what) =>
        Results.Problem($"{what} '{name}' is defined in the configuration; it is read-only here.",
            statusCode: StatusCodes.Status409Conflict);

    private static TValue? TryGet<TValue>(IReadOnlyDictionary<string, TValue> dictionary, string key)
        where TValue : class =>
        dictionary.TryGetValue(key, out var value) ? value : null;

    /// <summary>Replaces every value that is the mask with the one stored for that header, or
    /// the OAuth client secret; null when fine, otherwise why a masked value has nothing stored
    /// behind it — or belongs to another destination. A mask never travels to a new URL: the
    /// body's URL origin (scheme, host, port) must be the stored one's, and the client secret
    /// only the same OAuth client's; otherwise the user types the secret again. A header key the
    /// body does not carry is removed: the store keeps what the body says, and nothing else.</summary>
    private static string? RestoreSecrets(McpServerSettings body, McpServerSettings? stored)
    {
        var maskedSecret = body.OAuth.ClientSecret == SecretMask;
        if ((body.Headers.Values.Contains(SecretMask) || maskedSecret)
            && stored is { } s && !string.Equals(Origin(body.Url), Origin(s.Url), StringComparison.Ordinal))
            return "type the key again: the URL changed";
        if (RestoreHeaderSecrets(body.Headers, stored?.Headers) is { } secret)
            return secret;
        if (!maskedSecret)
            return null;
        if (stored is null)
            return "there is no stored OAuth client secret to keep";
        if (!string.Equals(body.OAuth.ClientId, stored.OAuth.ClientId, StringComparison.Ordinal)
            || !string.Equals(body.OAuth.ClientMetadataUrl, stored.OAuth.ClientMetadataUrl, StringComparison.Ordinal))
            return "type the secret again: the OAuth client changed";
        if (!string.IsNullOrEmpty(stored.OAuth.ClientSecret))
            body.OAuth.ClientSecret = stored.OAuth.ClientSecret;
        else
            return "there is no stored OAuth client secret to keep";
        return null;
    }

    private static string? RestoreSecrets(A2AAgentSettings body, A2AAgentSettings? stored)
    {
        if (body.Headers.Values.Contains(SecretMask) && stored is { } s
            && !string.Equals(Origin(body.Url), Origin(s.Url), StringComparison.Ordinal))
            return "type the key again: the URL changed";
        return RestoreHeaderSecrets(body.Headers, stored?.Headers);
    }

    /// <summary>Where a secret goes: the URL's origin — scheme, host and port. Empty when the
    /// URL is missing or not an http(s) URL, so it can never match a real origin.</summary>
    private static string Origin(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? $"{uri.Scheme}://{uri.Host}:{uri.Port}"
            : "";

    private static string? RestoreHeaderSecrets(Dictionary<string, string> headers, Dictionary<string, string>? stored)
    {
        foreach (var header in headers.ToList())
        {
            if (header.Value != SecretMask)
                continue;
            // Header keys are case-insensitive, whatever comparer the stored dictionary carries.
            var kept = stored?.FirstOrDefault(h => string.Equals(h.Key, header.Key, StringComparison.OrdinalIgnoreCase)).Value;
            if (kept is null)
                return $"there is no stored value for the header '{header.Key}'";
            headers[header.Key] = kept;
        }
        return null;
    }

    /// <summary>The settings as everyone else sees them: every header value, the OAuth client
    /// secret, and a URL's query — where an endpoint can hide a key — shown as
    /// <see cref="SecretMask"/>. Secrets never leave the bridge.</summary>
    private static JsonElement Masked<TSettings>(TSettings settings)
    {
        var node = JsonSerializer.SerializeToNode(settings, SettingsJson);
        if (node is JsonObject obj)
        {
            if (obj["Headers"] is JsonObject headers)
                foreach (var header in headers.ToList())
                    headers[header.Key] = SecretMask;
            if (obj["Url"] is JsonValue url && url.TryGetValue(out string? shown))
                obj["Url"] = ShownUrl(shown);
            if (obj["OAuth"] is JsonObject oauth && oauth["ClientSecret"] is JsonValue secret && secret.TryGetValue(out string? _))
                oauth["ClientSecret"] = SecretMask;
        }
        return JsonSerializer.SerializeToElement(node);
    }

    /// <summary>The URL as every read shows it: the userinfo, the query and the fragment — the
    /// parts where an endpoint can hide a key — each replaced by <see cref="SecretMask"/>, and the
    /// scheme, host and path kept. A write that sends it back unchanged gets the stored URL again
    /// (<see cref="PutMcp"/>), key and all.</summary>
    private static string? ShownUrl(string? url)
    {
        if (url is null)
            return null;
        var head = url;
        // The fragment is last and the query before it; mask each where it sits, keeping the mark.
        var fragment = "";
        var hash = head.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0)
        {
            fragment = "#" + SecretMask;
            head = head[..hash];
        }
        var query = "";
        var question = head.IndexOf('?', StringComparison.Ordinal);
        if (question >= 0)
        {
            query = "?" + SecretMask;
            head = head[..question];
        }
        // What is left is scheme://authority[/path]: mask the userinfo, if the authority has one.
        var scheme = head.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            var authorityStart = scheme + "://".Length;
            var pathAt = head.IndexOf('/', authorityStart);
            var authorityEnd = pathAt < 0 ? head.Length : pathAt;
            var at = head.IndexOf('@', authorityStart);
            if (at >= 0 && at < authorityEnd)
                head = head[..authorityStart] + SecretMask + head[at..];
        }
        return head + query + fragment;
    }
}