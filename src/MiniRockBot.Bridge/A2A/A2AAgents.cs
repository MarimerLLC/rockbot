using System.Collections.Concurrent;
using A2A;
using Microsoft.Extensions.Options;

namespace MiniRockBot.Bridge.A2A;

public sealed record A2ASkillView(string Name, string? Description);

/// <summary>One configured A2A agent, as its card describes it; <see cref="Error"/> says why it can't be reached or used.</summary>
public sealed record A2AAgentView(string Name, string Effect, string? Description, IReadOnlyList<A2ASkillView> Skills, string? Error);

/// <summary>
/// The A2A agents the user configured (<c>Bridge:Agents</c>): clients that carry their keys, and
/// their cards. A message and its keys go only to the configured URL; the card only describes.
/// </summary>
internal sealed class A2AAgents(IHttpClientFactory http, IOptionsMonitor<BridgeOptions> options, TimeProvider time)
{
    public const string HttpClientName = "a2a";

    private static readonly TimeSpan CardLife = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FailedCardLife = TimeSpan.FromSeconds(30);

    private sealed record CachedCard(string Signature, AgentCard? Card, string? Error, DateTimeOffset Until);

    private readonly ConcurrentDictionary<string, CachedCard> _cards = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The agent's settings, when <paramref name="name"/> is an agent (a server of the same name wins).</summary>
    public A2AAgentSettings? Settings(string name) =>
        options.CurrentValue is var current && current.Agents.TryGetValue(name, out var settings) && !current.Servers.ContainsKey(name)
            ? settings
            : null;

    public A2AClient Client(A2AAgentSettings settings, TimeSpan timeout) => new(new Uri(settings.Url!), Http(settings, timeout));

    private HttpClient Http(A2AAgentSettings settings, TimeSpan timeout)
    {
        var client = http.CreateClient(HttpClientName);
        client.Timeout = timeout;
        foreach (var (name, value) in settings.Headers)
            client.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
        return client;
    }

    public async Task<IReadOnlyList<A2AAgentView>> ListAsync(CancellationToken ct)
    {
        // One snapshot: the file may be reloaded meanwhile.
        var current = options.CurrentValue;
        return await Task.WhenAll(current.Agents.OrderBy(a => a.Key, StringComparer.OrdinalIgnoreCase)
            .Select(a => ViewAsync(a.Key, a.Value, current.Servers.ContainsKey(a.Key), ct)));
    }

    private async Task<A2AAgentView> ViewAsync(string name, A2AAgentSettings settings, bool alsoServer, CancellationToken ct)
    {
        var problem = alsoServer ? "its name is also an MCP server's, so it is not used" : settings.Problem();
        if (problem is not null)
            return new A2AAgentView(name, settings.Effect, null, [], problem);

        var signature = McpServerSettings.Hash($"{settings.Url}\u001f{string.Join('\u001e', settings.Headers.Select(h => $"{h.Key}\u001f{h.Value}"))}");
        var now = time.GetUtcNow();
        if (!_cards.TryGetValue(name, out var cached) || cached.Signature != signature || cached.Until <= now)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                // The card from the endpoint's origin, where agents publish it.
                var card = await new A2ACardResolver(new Uri(new Uri(settings.Url!), "/"), Http(settings, TimeSpan.FromSeconds(10)))
                    .GetAgentCardAsync(timeout.Token);
                cached = new CachedCard(signature, card, null, now + CardLife);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                cached = new CachedCard(signature, null, ex.Message, now + FailedCardLife);
            }
            _cards[name] = cached;
        }
        return cached.Card is { } c
            ? new A2AAgentView(name, settings.Effect, c.Description, [.. (c.Skills ?? []).Select(s => new A2ASkillView(s.Name, s.Description))], null)
            : new A2AAgentView(name, settings.Effect, null, [], $"its card could not be read ({cached.Error})");
    }
}

/// <summary>
/// The agents, for the Host's <c>a2a_send</c> and the sandbox's <c>rb a2a list</c>; and the Host's
/// replies to inbound callers.
/// </summary>
public static class A2AEndpoints
{
    public sealed record ReplyBody(string? Session, string? State, string? Text);

    public static IEndpointRouteBuilder MapA2AEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/a2a/agents", async (A2AAgents agents, CancellationToken ct) => Results.Ok(await agents.ListAsync(ct)))
            .RequireCallerToken();
        app.MapPost("/a2a/replies", (ReplyBody body, InboundA2A inbound) =>
            string.IsNullOrWhiteSpace(body.Session) || string.IsNullOrWhiteSpace(body.Text)
                || body.State is not (InboundA2A.Completed or InboundA2A.InputRequired or InboundA2A.Failed)
                ? Results.Problem("A reply needs a session, a state (completed, input-required or failed) and text.", statusCode: StatusCodes.Status400BadRequest)
                : inbound.Reply(body.Session, body.State, body.Text)
                    ? Results.Ok(new { delivered = true })
                    : Results.Problem($"No A2A caller waits on session {body.Session}.", statusCode: StatusCodes.Status404NotFound))
            .RequireHostToken();
        return app;
    }
}
