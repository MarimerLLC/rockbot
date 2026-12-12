using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MiniRockBot.Bridge.Mcp;

/// <summary>Body of <c>POST /mcp/search</c>. An empty query with a server lists that server's tools.</summary>
public sealed record McpSearchRequest(string? Query, string? Server = null, int? Limit = null);

/// <summary>One configured server, connected or not.</summary>
/// <param name="Instructions">The server's own instructions, in full; only for servers in the result.</param>
public sealed record McpServerView(
    string Name, bool Connected, string? Title, string? Version, int ToolCount, string? Error, string? Instructions);

/// <summary>One tool, with what calling it does.</summary>
/// <param name="Effect"><c>read-only</c>, <c>writes</c> or <c>destructive</c>, from the tool's hints and the spec's defaults.</param>
public sealed record McpToolView(string Server, string Name, string? Title, string? Description, string Effect, JsonElement InputSchema);

public sealed record McpSearchResponse(IReadOnlyList<McpServerView> Servers, IReadOnlyList<McpToolView> Tools);

/// <summary>Body of <c>POST /mcp/call</c>. The session and run say who is calling: the log, and from stage 2.5 the gate.</summary>
public sealed record McpCallRequest(string? Server, string? Tool, JsonElement? Arguments = null, string? Session = null, string? Run = null);

/// <summary>Search and call across the connected servers: what the Host's tools reach.</summary>
internal sealed class McpGateway(
    McpServerConnections connections, McpConnector connector, McpOAuth oauth,
    IOptionsMonitor<BridgeOptions> options, ILogger<McpGateway> logger)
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
                    : null);
        }).ToList();

        return new McpSearchResponse(servers, [.. tools.Select(t => new McpToolView(
            t.Server.Name, t.Tool.Name, t.Tool.Title ?? t.Tool.Annotations?.Title, t.Tool.Description, Effect(t.Tool), t.Tool.InputSchema))]);
    }

    public async Task<McpCallResponse> CallAsync(McpCallRequest request, string caller, CancellationToken ct)
    {
        var name = request.Server?.Trim() ?? "";
        var toolName = request.Tool?.Trim() ?? "";
        if (!options.CurrentValue.Servers.ContainsKey(name))
            return McpCallResponse.Fail("unknown-server",
                $"There is no MCP server '{name}'. Servers: {string.Join(", ", options.CurrentValue.Servers.Keys.Order())}.");

        Dictionary<string, object?> arguments;
        if (request.Arguments is { ValueKind: JsonValueKind.Object } given)
            arguments = given.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone(), StringComparer.Ordinal);
        else if (request.Arguments is null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
            arguments = [];
        else
            return McpCallResponse.Fail("invalid-arguments", "arguments must be a JSON object, matching the tool's input schema.");

        logger.LogInformation("MCP call {Server}/{Tool} from {Caller} for session {Session} run {Run}", name, toolName, caller, request.Session, request.Run);

        using var lease = connections.Lease(name);
        if (lease is null)
            return Unavailable(name);
        var server = lease.Server;
        var first = await AttemptAsync(server, toolName, arguments, ct);
        if (first.Response is { } answered)
            return answered;

        // The connection failed under the call (lesson 3: any non-protocol exception). Reconnect,
        // unless someone already has or the server was removed meanwhile, with its current settings;
        // retry once only when the call cannot have done anything.
        if (options.CurrentValue.Servers.TryGetValue(name, out var current) && current.Problem() is null)
            await connector.ConnectAsync(name, current, ct, replacing: server.Client);
        var readOnly = server.Tools.First(t => t.Name == toolName).ProtocolTool.Annotations?.ReadOnlyHint == true;
        if (!readOnly && !NeverReachedTool(first.Failure!))
        {
            return McpCallResponse.Fail("failed",
                $"The connection to MCP server '{name}' failed during the call ({McpConnector.Describe(first.Failure!)}). " +
                $"The connection is being restored, but the call may or may not have run: check before calling {toolName} again.");
        }

        using var retryLease = connections.Lease(name);
        if (retryLease is null || ReferenceEquals(retryLease.Server.Client, server.Client))
            return Unavailable(name);
        var second = await AttemptAsync(retryLease.Server, toolName, arguments, ct);
        return second.Response ?? McpCallResponse.Fail("failed",
            $"MCP server '{name}' failed the call twice: {McpConnector.Describe(second.Failure!)}.");
    }

    /// <summary>
    /// One call. Returns a response for anything the server answered (a result, an error, a
    /// timeout), or the exception when the connection itself failed. Never reconnects on a
    /// timeout, a protocol error or an auth error (lesson 4).
    /// </summary>
    private async Task<(McpCallResponse? Response, Exception? Failure)> AttemptAsync(
        ConnectedServer server, string toolName, Dictionary<string, object?> arguments, CancellationToken ct)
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
        catch (McpProtocolException ex) when (ex.ErrorCode == McpErrorCode.UrlElicitationRequired)
        {
            return (McpCallResponse.Fail("rejected",
                $"MCP server '{server.Name}' needs the user to open a link before {toolName} can run, which mini-rockbot does not support yet."), null);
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

    /// <summary>Spec defaults: not read-only, and destructive unless the tool says otherwise.</summary>
    internal static string Effect(Tool tool) => tool.Annotations switch
    {
        { ReadOnlyHint: true } => "read-only",
        { DestructiveHint: false } => "writes",
        _ => "destructive",
    };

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
        app.MapPost("/mcp/call", async (McpCallRequest request, McpGateway gateway, HttpContext http, CancellationToken ct) =>
                Results.Ok(await gateway.CallAsync(request, TokenAuth.Caller(http), ct)))
            .RequireCallerToken();
        return app;
    }
}
