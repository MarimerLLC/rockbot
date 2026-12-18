using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using RockBot.Bridge.Approvals;
using RockBot.Bridge.Push;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace RockBot.Bridge.Mcp;

/// <summary>Body of <c>POST /mcp/search</c>. An empty query with a server lists that server's tools.</summary>
public sealed record McpSearchRequest(string? Query, string? Server = null, int? Limit = null);

/// <summary>One configured server, connected or not.</summary>
/// <param name="Instructions">The server's own instructions, in full; only for servers in the result.</param>
/// <param name="Resources">The server publishes resources, which <c>POST /mcp/read</c> lists and reads.</param>
/// <param name="Prompts">The server offers prompts, which <c>POST /mcp/prompt</c> lists and gets.</param>
public sealed record McpServerView(
    string Name, bool Connected, string? Title, string? Version, int ToolCount, string? Error, string? Instructions, bool Resources = false,
    bool Prompts = false);

/// <summary>One tool, with what calling it does.</summary>
/// <param name="Effect"><c>read-only</c>, <c>writes</c> or <c>destructive</c>, from the tool's hints and the spec's defaults.</param>
public sealed record McpToolView(string Server, string Name, string? Title, string? Description, string Effect, JsonElement InputSchema);

public sealed record McpSearchResponse(IReadOnlyList<McpServerView> Servers, IReadOnlyList<McpToolView> Tools);

/// <summary>Body of <c>POST /mcp/call</c>. The session and run say who is calling, and where an approved call's outcome goes.</summary>
public sealed record McpCallRequest(string? Server, string? Tool, JsonElement? Arguments = null, string? Session = null, string? Run = null);

/// <summary>Body of <c>POST /mcp/read</c>: a resource to read, or, without <see cref="Uri"/>, the list. Never gated.</summary>
public sealed record McpReadRequest(string? Server, string? Uri = null);

/// <summary>Body of <c>POST /mcp/prompt</c>: a prompt to get with its arguments, or, without <see cref="Name"/>, the list.</summary>
public sealed record McpPromptRequest(string? Server, string? Name = null, JsonElement? Arguments = null);

/// <summary>Search and call across the connected servers: what the Host's tools reach.</summary>
internal sealed class McpGateway(
    McpServerConnections connections, McpConnector connector, McpOAuth oauth, A2A.A2AAgents agents, ApprovalStore approvals, PushService push, Operations.TaskOperations operations,
    McpFiles files, McpUrlSteps urlSteps, IOptionsMonitor<BridgeOptions> options, TimeProvider time, ILogger<McpGateway> logger)
{
    /// <summary>Why a server is not connected.</summary>
    private string NotConnectedReason(string name) =>
        oauth.IsRequired(name) ? McpOAuth.SignInRequiredMessage(name) : connector.LastError(name) ?? "not connected yet";

    public McpSearchResponse Search(McpSearchRequest request)
    {
        var query = request.Query?.Trim() ?? "";
        var only = string.IsNullOrWhiteSpace(request.Server) ? null : request.Server.Trim();
        var names = options.CurrentValue.Servers.Keys.Order(StringComparer.OrdinalIgnoreCase).ToList();
        var snapshots = names
            .Select(n => connections.TryGet(n, out var s) ? s : null)
            .OfType<ConnectedServer>()
            .ToList();
        var candidates = snapshots
            .Where(s => only is null || string.Equals(s.Name, only, StringComparison.OrdinalIgnoreCase))
            .SelectMany(s => s.Tools.Select(t => (Server: s, Tool: t.ProtocolTool)))
            .ToList();

        var tools = query.Length == 0
            ? only is null ? [] : candidates.Take(Math.Clamp(request.Limit ?? 50, 1, 100)).ToList()
            : McpToolSearch.Rank(query, candidates,
                    c => new McpToolSearch.Searchable(c.Server.Name, c.Tool.Name, c.Tool.Description, $"{c.Server.Name} {c.Server.Title}"),
                    Math.Clamp(request.Limit ?? 10, 1, 50))
                .Select(m => m.Item)
                .ToList();

        var withInstructions = tools.Select(t => t.Server.Name).Append(only ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var servers = names.Select(name =>
        {
            var snapshot = snapshots.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            return new McpServerView(
                name,
                snapshot is not null,
                snapshot?.Title,
                snapshot?.Version,
                snapshot?.Tools.Count ?? 0,
                snapshot is null ? NotConnectedReason(name) : null,
                snapshot is not null && withInstructions.Contains(name) && !string.IsNullOrWhiteSpace(snapshot.Instructions)
                    ? snapshot.Instructions
                    : null,
                snapshot?.Client.ServerCapabilities?.Resources is not null,
                snapshot?.Client.ServerCapabilities?.Prompts is not null);
        }).ToList();

        return new McpSearchResponse(servers, [.. tools.Select(t => new McpToolView(
            t.Server.Name, t.Tool.Name, t.Tool.Title ?? t.Tool.Annotations?.Title, t.Tool.Description + files.Note(SettingsOf(t.Server).Files, t.Tool.Name),
            ApprovalGate.Effect(t.Tool, SettingsOf(t.Server)), t.Tool.InputSchema))]);
    }

    /// <summary>Most resources, templates or prompts one list shows.</summary>
    internal const int MaxListed = 200;

    /// <summary>Reads a resource (text as text, binary as data to save, as a tool result), or lists them.</summary>
    public Task<McpCallResponse> ReadAsync(McpReadRequest request, CancellationToken ct)
    {
        var uri = request.Uri?.Trim();
        return ReadOnlyAsync(request.Server, "read", uri, c => c.Resources is null ? "publishes no resources" : null, async (client, name, token) =>
        {
            if (!string.IsNullOrEmpty(uri))
                return McpResults.Map(new CallToolResult
                {
                    Content = [.. (await client.ReadResourceAsync(uri, cancellationToken: token)).Contents.Select(c => (ContentBlock)new EmbeddedResourceBlock { Resource = c })],
                });
            var resources = (await client.ListResourcesAsync(cancellationToken: token)).Select(r => r.ProtocolResource)
                .Select(r => Describe(r.Uri, r.Title ?? r.Name, r.MimeType, r.Description));
            IEnumerable<string> templates = [];
            try
            {
                templates = (await client.ListResourceTemplatesAsync(cancellationToken: token)).Select(t => t.ProtocolResourceTemplate)
                    .Select(t => Describe(t.UriTemplate, t.Title ?? t.Name, t.MimeType, t.Description)).ToList();
            }
            catch (McpProtocolException ex) when (ex.ErrorCode == McpErrorCode.MethodNotFound) { } // no templates handler
            return Listed($"Resources on {name}:", resources) + Listed($"Resource templates on {name} (fill in the {{placeholders}} to read one):", templates) is { Length: > 0 } text
                ? Text(text.TrimEnd()) : Text($"MCP server '{name}' lists no resources now.");
        }, ct);
    }

    /// <summary>Gets a prompt filled in with its arguments (each message a role line, then its content), or lists them.</summary>
    public Task<McpCallResponse> PromptAsync(McpPromptRequest request, CancellationToken ct)
    {
        var prompt = request.Name?.Trim();
        if (request.Arguments is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined) }
            || request.Arguments is { ValueKind: JsonValueKind.Object } bad && bad.EnumerateObject().Any(p => p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array))
            return Task.FromResult(McpCallResponse.Fail("invalid-arguments", "arguments must be a JSON object of strings."));
        var arguments = request.Arguments is { ValueKind: JsonValueKind.Object } given
            ? given.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null)
                .ToDictionary(p => p.Name, p => (object?)(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText()))
            : null;
        return ReadOnlyAsync(request.Server, "prompt", prompt, c => c.Prompts is null ? "offers no prompts" : null, async (client, name, token) =>
        {
            if (!string.IsNullOrEmpty(prompt))
            {
                var got = await client.GetPromptAsync(prompt, arguments, cancellationToken: token);
                return McpResults.Map(new CallToolResult
                {
                    Content = [.. string.IsNullOrWhiteSpace(got.Description) ? [] : new ContentBlock[] { new TextContentBlock { Text = got.Description.Trim() } },
                               .. got.Messages.SelectMany(m => new[] { new TextContentBlock { Text = $"[{m.Role.ToString().ToLowerInvariant()}]" }, m.Content })],
                });
            }
            var prompts = (await client.ListPromptsAsync(cancellationToken: token)).Select(p => p.ProtocolPrompt).Select(p =>
                Describe(p.Name, p.Title, null, p.Description) + string.Concat((p.Arguments ?? []).Select(a =>
                    $"\n  {a.Name}{(a.Required == true ? " (required)" : "")}{(string.IsNullOrWhiteSpace(a.Description) ? "" : $": {a.Description.Trim()}")}")));
            return Listed($"Prompts on {name}:", prompts) is { Length: > 0 } text ? Text(text.TrimEnd()) : Text($"MCP server '{name}' offers no prompts now.");
        }, ct);
    }

    /// <summary>
    /// What reading resources and getting prompts share: a connected server that offers the feature,
    /// its timeout, failures in words. Never gated (nothing changes), never retried (the connector reconnects).
    /// </summary>
    private async Task<McpCallResponse> ReadOnlyAsync(string? serverName, string what, string? target, Func<ServerCapabilities, string?> lacks,
        Func<McpClient, string, CancellationToken, Task<McpCallResponse>> run, CancellationToken ct)
    {
        var name = serverName?.Trim() ?? "";
        if (!options.CurrentValue.Servers.ContainsKey(name))
            return McpCallResponse.Fail("unknown-server", $"There is no MCP server '{name}'. Servers: {string.Join(", ", options.CurrentValue.Servers.Keys.Order())}.");
        using var lease = connections.Lease(name);
        if (lease is null)
            return Unavailable(name);
        var client = lease.Server.Client;
        if (lacks(client.ServerCapabilities ?? new ServerCapabilities()) is { } missing)
            return McpCallResponse.Fail("unsupported", $"MCP server '{name}' {missing}; use its tools (mcp_search).");
        var seconds = Math.Max(1, lease.Server.Settings.TimeoutSeconds);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        logger.LogInformation("MCP {What} {Server} {Target}", what, name, string.IsNullOrEmpty(target) ? "(list)" : target);
        try
        {
            return await run(client, name, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return McpCallResponse.Fail("timeout", $"MCP server '{name}' did not answer within {seconds} seconds.");
        }
        catch (McpProtocolException ex)
        {
            return McpCallResponse.Fail("rejected", $"MCP server '{name}' refused the {what}: {ex.Message}");
        }
        catch (Exception ex) when (McpOAuth.IsSignInRequired(ex))
        {
            await connector.DropAsync(name, client, "the server refused the stored sign-in");
            return McpCallResponse.Fail("sign-in-required", McpOAuth.SignInRequiredMessage(name));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("MCP {What} {Server} failed: {Error}", what, name, ex.Message);
            return McpCallResponse.Fail("failed", $"The {what} from MCP server '{name}' failed: {McpConnector.Describe(ex)}.");
        }
    }

    private static McpCallResponse Text(string text) => new(false, null, [new McpContentItem("text", text)]);

    private static string Listed(string heading, IEnumerable<string> lines)
    {
        var all = lines.ToList();
        return all.Count == 0 ? "" : $"{heading}\n{string.Join("\n", all.Take(MaxListed))}{(all.Count > MaxListed ? $"\n(and {all.Count - MaxListed} more)" : "")}\n";
    }

    private static string Describe(string id, string? title, string? mimeType, string? description) =>
        $"- {id}{(string.IsNullOrWhiteSpace(title) ? "" : $" ({title}{(mimeType is null ? "" : $", {mimeType}")})")}" +
        $"{(string.IsNullOrWhiteSpace(description) ? "" : $": {description.Trim()}")}";

    /// <summary>The server's settings now: the gate follows edits at once, without a reconnect.</summary>
    private McpServerSettings SettingsOf(ConnectedServer server) =>
        options.CurrentValue.Servers.TryGetValue(server.Name, out var current) ? current : server.Settings;

    /// <summary>
    /// Calls a tool. A call that changes something runs only when an autonomy rule allows it;
    /// otherwise it waits for the user, and this returns <c>waiting-for-approval</c> with the
    /// approval's id at once. <paramref name="approved"/>: the user approved this call, so it runs.
    /// </summary>
    public async Task<McpCallResponse> CallAsync(McpCallRequest request, string caller, CancellationToken ct, bool approved = false)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var response = await CallUnmeasuredAsync(request, caller, ct, approved);
        BridgeDiagnostics.Called(request.Server?.Trim(), request.Tool?.Trim(), agents.Settings(request.Server?.Trim() ?? "") is not null, caller, response, started);
        return response;
    }

    private async Task<McpCallResponse> CallUnmeasuredAsync(McpCallRequest request, string caller, CancellationToken ct, bool approved)
    {
        var name = request.Server?.Trim() ?? "";
        var toolName = request.Tool?.Trim() ?? "";
        var agent = agents.Settings(name);
        if (agent is null && !options.CurrentValue.Servers.ContainsKey(name))
            return McpCallResponse.Fail("unknown-server",
                $"There is no MCP server '{name}'. Servers: {string.Join(", ", options.CurrentValue.Servers.Keys.Order())}.");

        Dictionary<string, object?> arguments;
        if (request.Arguments is { ValueKind: JsonValueKind.Object } given)
            arguments = given.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone(), StringComparer.Ordinal);
        else if (request.Arguments is null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
            arguments = [];
        else
            return McpCallResponse.Fail("invalid-arguments", "arguments must be a JSON object, matching the tool's input schema.");
        if (agent is not null)
            return await SendToAgentAsync(name, agent, toolName, arguments, request, caller, ct, approved);

        logger.LogInformation("MCP call {Server}/{Tool} from {Caller} for session {Session} run {Run}", name, toolName, caller, request.Session, request.Run);

        using var lease = connections.Lease(name);
        if (lease is null)
            return Unavailable(name);
        var server = lease.Server;
        if (server.Tools.FirstOrDefault(t => t.Name == toolName) is not { } tool)
            return UnknownTool(server, toolName);

        var effect = ApprovalGate.Effect(tool.ProtocolTool, SettingsOf(server));
        if (!approved && await GateAsync(name, toolName, effect, arguments, request, caller, $"{name}/{toolName} changes something ({effect})", ct) is { } waiting)
            return waiting;

        // Workspace files go to the server now, after any approval, so they are read as they are when it runs.
        var settings = SettingsOf(server);
        if (settings.Files.Moves(toolName) && await files.PrepareAsync(name, settings, toolName, arguments, ct) is { } refused)
            return refused;

        // A change this session makes itself isn't news to its watches.
        if (effect != ApprovalGate.ReadOnly)
            operations.NoteCall(request.Session, name, toolName);
        var first = await AttemptAsync(server, toolName, arguments, request, caller, ct);
        if (first.Response is { } answered)
        {
            operations.AutoWatch(name, toolName, arguments, answered, request.Session, request.Run);
            return await files.CompleteAsync(name, settings, toolName, answered, ct);
        }

        // The connection failed under the call (lesson 3: any non-protocol exception). Reconnect,
        // unless someone already has or the server was removed meanwhile, with its current settings;
        // retry once only when the call cannot have done anything.
        if (options.CurrentValue.Servers.TryGetValue(name, out var current) && current.Problem() is null)
            await connector.ConnectAsync(name, current, ct, replacing: server.Client);
        if (effect != ApprovalGate.ReadOnly && !NeverReachedTool(first.Failure!))
        {
            return McpCallResponse.Fail("failed",
                $"The connection to MCP server '{name}' failed during the call ({McpConnector.Describe(first.Failure!)}). " +
                $"The connection is being restored, but the call may or may not have run: check before calling {toolName} again.");
        }

        using var retryLease = connections.Lease(name);
        if (retryLease is null || ReferenceEquals(retryLease.Server.Client, server.Client))
            return Unavailable(name);
        var second = await AttemptAsync(retryLease.Server, toolName, arguments, request, caller, ct);
        if (second.Response is { } retried)
            operations.AutoWatch(name, toolName, arguments, retried, request.Session, request.Run);
        return second.Response is not null
            ? await files.CompleteAsync(name, settings, toolName, second.Response, ct)
            : McpCallResponse.Fail("failed", $"MCP server '{name}' failed the call twice: {McpConnector.Describe(second.Failure!)}.");
    }

    /// <summary>A tool's input schema, to check arguments the user changed (#975); null when its server isn't connected.</summary>
    internal JsonElement? InputSchemaOf(string server, string tool)
    {
        if (!options.CurrentValue.Servers.ContainsKey(server) && options.CurrentValue.Agents.ContainsKey(server))
            return AgentSchema;
        return connections.TryGet(server, out var connected) && connected.Tools.FirstOrDefault(t => t.Name == tool) is { } found
            ? found.ProtocolTool.InputSchema : null;
    }

    private static readonly JsonElement AgentSchema = JsonDocument.Parse(
        """{"type":"object","properties":{"message":{"type":"string"},"operation":{"type":"string"}},"required":["message"],"additionalProperties":false}""").RootElement;

    /// <summary>
    /// A message to an A2A agent: tool <c>send</c> with <c>{"message": "..."}</c>, through the same
    /// gate as a tool call, with the agent's <c>Effect</c>.
    /// </summary>
    private async Task<McpCallResponse> SendToAgentAsync(
        string name, A2AAgentSettings agent, string toolName, Dictionary<string, object?> arguments, McpCallRequest request, string caller,
        CancellationToken ct, bool approved)
    {
        if (agent.Problem() is { } problem)
            return McpCallResponse.Fail("unavailable", $"A2A agent '{name}' can't be used: {problem}. The user must fix its configuration.");
        if (toolName != "send")
            return McpCallResponse.Fail("unknown-tool",
                $"A2A agent '{name}' takes messages only: tool \"send\" with {{\"message\": \"...\"}}, and \"operation\" to answer its input request.");
        logger.LogInformation("A2A message to {Agent} from {Caller} for session {Session} run {Run}", name, caller, request.Session, request.Run);
        // An answer to the agent's input request continues its task.
        var operation = arguments.TryGetValue("operation", out var id) && id is not null && ApprovalGate.ArgumentText(id) is { Length: > 0 } given
            ? given.Trim() : null;
        var message = arguments.TryGetValue("message", out var text) && text is not null ? ApprovalGate.ArgumentText(text) : "";
        if (operation is not null && await operations.A2AAnswerProblemAsync(name, operation, message, request.Session, ct) is { } refused)
            return refused;
        if (!approved && await GateAsync(name, toolName, agent.Effect, arguments, request, caller,
                $"A message to A2A agent {name} may lead it to act ({agent.Effect})", ct) is { } waiting)
            return waiting;
        return operation is not null
            ? await operations.ContinueA2AAsync(name, agent, operation, message, request.Session, ct)
            : await operations.SendA2AAsync(name, agent, message, request.Session, request.Run, caller, ct);
    }

    /// <summary>
    /// The gate for a call that changes something: null when an autonomy rule lets it through;
    /// otherwise the approval it now waits for.
    /// </summary>
    private async Task<McpCallResponse?> GateAsync(
        string name, string toolName, string effect, Dictionary<string, object?> arguments, McpCallRequest request, string caller, string what,
        CancellationToken ct)
    {
        if (effect == ApprovalGate.ReadOnly)
            return null;
        // The config's rules, then those the user accepted from proposals.
        if (ApprovalGate.Match([.. options.CurrentValue.Autonomy, .. await approvals.AcceptedRulesAsync(ct)], name, toolName, arguments) is { } rule)
        {
            logger.LogInformation("{Server}/{Tool} ({Effect}) allowed by autonomy rule {Rule}",
                name, toolName, effect, rule.Name ?? $"{rule.Server}/{rule.Tool}");
            return null;
        }
        // Only the kernel's calls: it names the session itself, while a script may name any.
        if (caller == TokenAuth.Host && !string.IsNullOrWhiteSpace(request.Session)
            && (await approvals.GrantsAsync(time.GetUtcNow(), ct)).FirstOrDefault(g =>
                g.Server == name && g.Tool == toolName && g.Session == request.Session) is { } grant)
        {
            logger.LogInformation("{Server}/{Tool} ({Effect}) allowed for session {Session} by the user's grant {Grant}",
                name, toolName, effect, request.Session, grant.Id);
            return null;
        }
        var id = await approvals.RequestAsync(name, toolName, effect, arguments, request.Session, request.Run, caller, time.GetUtcNow(), ct);
        logger.LogInformation("{Server}/{Tool} ({Effect}) waits for the user's approval as {Id}", name, toolName, effect, id);
        // Not awaited: the model hears at once, whether or not the push server answers.
        _ = push.ApprovalAsync(id, name, toolName, effect, request.Session, ApprovalGate.Redact(arguments), CancellationToken.None);
        return McpCallResponse.Fail("waiting-for-approval",
            $"{what}, so it waits for the user's approval as {id}. " +
            $"Tell the user: they approve or reject it in the web client (in this chat or the Approvals tab), " +
            $"or with `rockbot approve {id}` or `rockbot reject {id}`. " +
            "Don't call it again. " +
            (string.IsNullOrWhiteSpace(request.Session)
                ? "Its outcome stays with the approval (`rockbot approvals`)."
                : "When the user decides, the outcome comes to this session as an event."));
    }

    /// <summary>
    /// One call. Returns a response for anything the server answered (a result, an error, a
    /// timeout), or the exception when the connection itself failed. Never reconnects on a
    /// timeout, a protocol error or an auth error (lesson 4).
    /// </summary>
    private async Task<(McpCallResponse? Response, Exception? Failure)> AttemptAsync(
        ConnectedServer server, string toolName, Dictionary<string, object?> arguments, McpCallRequest request, string caller, CancellationToken ct)
    {
        // The snapshot's filtered list, so a hidden tool is never callable by name (lesson 7).
        var tool = server.Tools.FirstOrDefault(t => t.Name == toolName);
        if (tool is null)
            return (UnknownTool(server, toolName), null);

        var seconds = Math.Max(1, server.Settings.TimeoutSeconds);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            // A slow tool on a server that runs tasks goes on in the background, when there is a session to tell.
            if (SettingsOf(server).Tasks && !string.IsNullOrWhiteSpace(request.Session))
                return (await operations.StartAsync(server, toolName, arguments, request.Session, request.Run, caller, timeout.Token), null);
            // A server that may ask the user: a question parks the call, which then finishes in the background.
            if (SettingsOf(server).AsksUser && !string.IsNullOrWhiteSpace(request.Session))
                return (await operations.CallAsync(server, toolName, arguments, request.Session, request.Run, caller, ct), null);
            var result = await server.Client.CallToolAsync(toolName, arguments, cancellationToken: timeout.Token);
            return (McpResults.Map(result), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("MCP call {Server}/{Tool} timed out after {Seconds}s", server.Name, toolName, seconds);
            return (McpCallResponse.Fail("timeout",
                $"MCP server '{server.Name}' did not answer {toolName} within {seconds} seconds. " +
                "The call may still have run: check before calling it again if it changes anything."), null);
        }
        catch (McpProtocolException ex) when (ex.ErrorCode is McpErrorCode.InvalidParams or McpErrorCode.MethodNotFound)
        {
            return (McpCallResponse.Fail("rejected",
                $"MCP server '{server.Name}' rejected the call to {toolName}: {ex.Message}\n" +
                $"Its input schema: {tool.ProtocolTool.InputSchema.GetRawText()}"), null);
        }
        catch (UrlElicitationRequiredException ex)
        {
            // Only the Host names the session reliably; a script may name any.
            return (await urlSteps.RequiredAsync(server.Name, toolName, caller == TokenAuth.Host ? request.Session : null, ex, ct), null);
        }
        catch (McpProtocolException ex)
        {
            return (McpCallResponse.Fail("rejected", $"MCP server '{server.Name}' answered {toolName} with an error: {ex.Message}"), null);
        }
        catch (Exception ex) when (McpOAuth.IsSignInRequired(ex))
        {
            // The grant was revoked: the connection can't serve until the user signs in again,
            // and later calls must not retry the refused refresh token.
            await connector.DropAsync(server.Name, server.Client, "the server refused the stored sign-in");
            return (McpCallResponse.Fail("sign-in-required", McpOAuth.SignInRequiredMessage(server.Name)), null);
        }
        catch (Exception ex) when (HttpStatus(ex) is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return (McpCallResponse.Fail("auth",
                $"MCP server '{server.Name}' refused the bridge's credentials (HTTP {(int)HttpStatus(ex)!}). " +
                "The user must fix the server's configuration; calling again will not help."), null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("MCP call {Server}/{Tool} failed: {Error}", server.Name, toolName, ex.Message);
            return (null, ex);
        }
    }

    /// <summary>
    /// A 404 on the session: the server had forgotten it (restarted), so the request never reached
    /// the tool and a retry cannot run it twice.
    /// </summary>
    private static bool NeverReachedTool(Exception ex) => HttpStatus(ex) == HttpStatusCode.NotFound;

    private static HttpStatusCode? HttpStatus(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e is HttpRequestException { StatusCode: { } status })
                return status;
        return null;
    }

    private McpCallResponse Unavailable(string name) => oauth.IsRequired(name)
        ? McpCallResponse.Fail("sign-in-required", McpOAuth.SignInRequiredMessage(name))
        : McpCallResponse.Fail("unavailable",
            $"MCP server '{name}' is not connected ({NotConnectedReason(name)}). " +
            $"The bridge tries again every {Math.Max(1, options.CurrentValue.ReconnectSweepSeconds)} seconds.");

    private static McpCallResponse UnknownTool(ConnectedServer server, string toolName) => McpCallResponse.Fail("unknown-tool",
        $"MCP server '{server.Name}' has no tool '{toolName}'. Its tools: {string.Join(", ", server.Tools.Select(t => t.Name).Order(StringComparer.Ordinal))}.");
}

/// <summary>The bridge's MCP endpoints, for the Host and the sandbox's <c>rb</c>.</summary>
public static class McpEndpoints
{
    public static IEndpointRouteBuilder MapMcpEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/mcp/search", (McpSearchRequest request, McpGateway gateway) => Results.Ok(gateway.Search(request)))
            .RequireCallerToken();
        app.MapPost("/mcp/read", async (McpReadRequest request, McpGateway gateway, CancellationToken ct) =>
                Results.Ok(await gateway.ReadAsync(request, ct)))
            .RequireCallerToken();
        app.MapPost("/mcp/prompt", async (McpPromptRequest request, McpGateway gateway, CancellationToken ct) =>
                Results.Ok(await gateway.PromptAsync(request, ct)))
            .RequireCallerToken();
        app.MapPost("/mcp/call", async (McpCallRequest request, McpGateway gateway, HttpContext http, CancellationToken ct) =>
                Results.Ok(await gateway.CallAsync(request, TokenAuth.Caller(http), ct)))
            .RequireCallerToken();
        return app;
    }
}
