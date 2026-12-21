using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace RockBot.Kernel.Mcp;

// The bridge's MCP contract (src/RockBot.Bridge/Mcp/McpGateway.cs), as the kernel reads it.

public sealed record McpServerInfo(
    string Name, bool Connected, string? Title, string? Version, int ToolCount, string? Error, string? Instructions, bool Resources = false,
    bool Prompts = false);

public sealed record McpToolInfo(string Server, string Name, string? Title, string? Description, string Effect, JsonElement InputSchema);

public sealed record McpSearchResult(IReadOnlyList<McpServerInfo> Servers, IReadOnlyList<McpToolInfo> Tools);

public sealed record McpContent(string Type, string? Text = null, string? MimeType = null, string? Data = null, string? Uri = null);

/// <param name="Operation">Set when the call runs in the background; its ending comes later as an event.</param>
public sealed record McpCallResult(bool IsError, string? Error, IReadOnlyList<McpContent> Content, string? Operation = null);

/// <summary>The bridge's MCP endpoints. An interface so the tools can be tested without a bridge.</summary>
public interface IMcpBridge
{
    Task<McpSearchResult> SearchAsync(string? query, string? server, CancellationToken ct);

    /// <summary>A call that changes something may come back waiting for approval; its outcome then reaches <paramref name="session"/> as an event.</summary>
    Task<McpCallResult> CallAsync(string server, string tool, JsonElement? arguments, string session, string? run, CancellationToken ct);

    /// <summary>Reads a resource the server publishes, or, with no <paramref name="uri"/>, lists them.</summary>
    Task<McpCallResult> ReadAsync(string server, string? uri, CancellationToken ct);

    /// <summary>Gets a prompt the server offers, or, with no <paramref name="name"/>, lists them.</summary>
    Task<McpCallResult> PromptAsync(string server, string? name, JsonElement? arguments, CancellationToken ct);
}

/// <summary>
/// Who owns the bridge's operations: when a background run ends, the operations it started (and
/// endings not yet delivered) pass to the session that started it.
/// </summary>
public interface IOperationOwners
{
    Task HandOverAsync(string from, string to, CancellationToken ct);
}

/// <summary>An MCP bridge that could not be reached; the message is meant for the model.</summary>
public sealed class McpBridgeException(string message) : Exception(message);

/// <summary>
/// <see cref="IMcpBridge"/>, <see cref="IPushChannel"/> and <see cref="IOperationOwners"/> over HTTP,
/// presenting the Host's bridge token.
/// </summary>
public sealed class McpBridgeClient(HttpClient http, Uri baseAddress, string token)
    : IMcpBridge, IPushChannel, IOperationOwners, IUserQuestions, IWatches, IA2AAgents, IA2AReplies, ILocationSource
{
    /// <summary>404: the bridge has no location source (or predates it); 204: no fix yet.</summary>
    public async Task<LocationFix?> GetLatestAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseAddress, "location"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await http.SendAsync(request, limit.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new LocationUnavailableException("the bridge has no location source");
        response.EnsureSuccessStatusCode();
        return response.StatusCode == System.Net.HttpStatusCode.NoContent ? null : await response.Content.ReadFromJsonAsync<LocationFix>(limit.Token);
    }

    private sealed record ReplyResult(bool Delivered);

    public async Task<bool> ReplyAsync(string session, string state, string text, CancellationToken ct)
    {
        try
        {
            return (await PostAsync<ReplyResult>("a2a/replies", new { session, state, text }, ct)).Delivered;
        }
        catch (McpBridgeException)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<A2AAgentInfo>> AgentsAsync(CancellationToken ct) =>
        await SendAsync<List<A2AAgentInfo>>(HttpMethod.Get, "a2a/agents", null, ct);

    private sealed record WatchAnswer(string Message);

    public async Task<string> WatchAsync(
        string action, string? server, string? uri, string? purpose, string? instructions, string? id, bool byUser, string session, string? run,
        string? condition, double? minConfidence, int? maxSkips, CancellationToken ct)
    {
        try
        {
            return (await PostAsync<WatchAnswer>("operations/watch",
                new { session, run, action, server, uri, purpose, instructions, id, by = byUser ? "user" : "agent", condition, minConfidence, maxSkips }, ct)).Message;
        }
        catch (McpBridgeException ex)
        {
            return $"Not done: {ex.Message}";
        }
    }

    private sealed record Asked(string Id);

    public async Task<string> AskAsync(string question, string session, string? run, CancellationToken ct)
    {
        try
        {
            var asked = await PostAsync<Asked>("operations/ask", new { session, run, question }, ct);
            return $"Asked the user as {asked.Id}. Their answer comes to this session as an event; there is nothing more to do for it now.";
        }
        catch (McpBridgeException ex)
        {
            return $"Not asked: {ex.Message}";
        }
    }

    private sealed record HandOverResult(int Moved);

    public async Task HandOverAsync(string from, string to, CancellationToken ct) =>
        await PostAsync<HandOverResult>("operations/handover", new { from, to }, ct);

    private sealed record NotifyResult(bool Sent, string Message);

    public async Task<string> NotifyAsync(string message, string? title, string? priority, string session, CancellationToken ct)
    {
        try
        {
            return (await PostAsync<NotifyResult>("push/notify", new { message, title, priority, session }, ct)).Message;
        }
        catch (McpBridgeException ex)
        {
            return $"Not sent: {ex.Message}";
        }
    }

    public Task<McpSearchResult> SearchAsync(string? query, string? server, CancellationToken ct) =>
        PostAsync<McpSearchResult>("mcp/search", new { query, server }, ct);

    public Task<McpCallResult> CallAsync(string server, string tool, JsonElement? arguments, string session, string? run, CancellationToken ct) =>
        PostAsync<McpCallResult>("mcp/call", new { server, tool, arguments, session, run }, ct);

    public Task<McpCallResult> ReadAsync(string server, string? uri, CancellationToken ct) =>
        PostAsync<McpCallResult>("mcp/read", new { server, uri }, ct);

    public Task<McpCallResult> PromptAsync(string server, string? name, JsonElement? arguments, CancellationToken ct) =>
        PostAsync<McpCallResult>("mcp/prompt", new { server, name, arguments }, ct);

    private static async Task<string> DetailAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return problem.RootElement.ValueKind == JsonValueKind.Object && problem.RootElement.TryGetProperty("detail", out var detail)
                && detail.ValueKind == JsonValueKind.String ? $": {detail.GetString()}" : ".";
        }
        catch (JsonException)
        {
            return ".";
        }
    }

    private Task<T> PostAsync<T>(string relative, object body, CancellationToken ct) => SendAsync<T>(HttpMethod.Post, relative, body, ct);

    private async Task<T> SendAsync<T>(HttpMethod method, string relative, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(baseAddress, relative))
        {
            Content = body is null ? null : JsonContent.Create(body),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new McpBridgeException($"The MCP bridge could not be reached: {ex.Message}");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                // The bridge's refusals say why (a problem's detail); the model can act on that.
                throw new McpBridgeException($"The MCP bridge answered HTTP {(int)response.StatusCode}{await DetailAsync(response, ct)}");
            }
            return await response.Content.ReadFromJsonAsync<T>(ct)
                ?? throw new McpBridgeException("The MCP bridge sent an empty answer.");
        }
    }
}
