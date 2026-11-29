using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using RockBot.Agent.McpBridge.Handback;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.Tools.Mcp.Elicitation;

namespace RockBot.Agent.McpBridge;

/// <summary>
/// URL-mode elicitation (#872): a server whose own policy sets <c>"elicitation": { "url": true }</c>
/// (Foragent, for a sign-in, captcha or 2FA step in its remote browser) sends the user a link. The
/// bridge advertises URL support to that server alone, shows the link in the user's chat as an
/// <see cref="UserProxy.McpUrlPrompt"/>, and closes the card when the server's
/// <c>notifications/elicitation/complete</c> arrives. The link never reaches the model.
/// </summary>
public sealed partial class McpBridgeService : IMcpUrlElicitationSink
{
    /// <summary>
    /// How long a delivered link is offered and its id remembered for its completion notice. The
    /// card says the link expired after this, so a lost notice (a restart, a hold that timed out)
    /// doesn't leave a dead Open button behind.
    /// </summary>
    private static readonly TimeSpan UrlPromptTtl = TimeSpan.FromHours(2);

    /// <summary>At most this many delivered links are remembered; the oldest go first.</summary>
    private const int UrlPromptCapacity = 256;

    /// <summary>Delivered links by server and elicitation id: the session their completion goes to.</summary>
    private readonly ConcurrentDictionary<(string Server, string ElicitationId), UrlPromptShown> _urlPrompts = new();

    /// <summary>
    /// A link being, or already, shown. Its completion must reach the chat after the link itself,
    /// or the chat drops it as unknown and the card stays open: one that arrives while the link is
    /// still being published is held and sent by the publisher (as <see cref="FormShown"/> does).
    /// </summary>
    private sealed class UrlPromptShown(string sessionId, DateTimeOffset at)
    {
        private readonly Lock _gate = new();
        private bool _published;
        private bool _completedEarly;

        public string SessionId => sessionId;
        public DateTimeOffset At => at;

        /// <summary>False when the link is still being published: the completion is held for the publisher.</summary>
        public bool TryHoldCompletion()
        {
            lock (_gate)
            {
                if (_published) return true;
                _completedEarly = true;
                return false;
            }
        }

        /// <summary>Marks the link published; true when a completion arrived meanwhile.</summary>
        public bool MarkPublished()
        {
            lock (_gate)
            {
                _published = true;
                return _completedEarly;
            }
        }
    }

    /// <summary>Whether <paramref name="config"/>'s own policy lets the server send the user links.</summary>
    private static bool AllowsUrlElicitation(McpBridgeServerConfig config) =>
        config.Elicitation is { Url: true } policy && policy.ResolveMode() != McpElicitationConfig.ModeOff;

    /// <summary>
    /// The client capabilities to advertise to a server: form and URL elicitation for a server
    /// whose policy allows links, otherwise null, leaving the SDK's default (form only, advertised
    /// when there is a handler).
    /// </summary>
    private static ClientCapabilities? CapabilitiesFor(McpBridgeServerConfig config, McpElicitationCoordinator? elicitation) =>
        elicitation is { AcceptsUrlMode: true } && AllowsUrlElicitation(config)
            ? new ClientCapabilities { Elicitation = new ElicitationCapability { Form = new(), Url = new() } }
            : null;

    /// <summary>The <c>notifications/elicitation/complete</c> handler, for a server allowed to send links.</summary>
    private IEnumerable<KeyValuePair<string, Func<JsonRpcNotification, CancellationToken, ValueTask>>> UrlElicitationHandlers(
        string name, McpBridgeServerConfig config)
    {
        if (!AllowsUrlElicitation(config))
            return [];

        return
        [
            new(NotificationMethods.ElicitationCompleteNotification, (notification, notificationCt) =>
            {
                string? id = null;
                try
                {
                    id = notification.Params?.Deserialize<ElicitationCompleteNotificationParams>(McpJsonUtilities.DefaultOptions)
                        ?.ElicitationId;
                }
                catch (JsonException ex)
                {
                    _logger.LogDebug(ex, "MCP server {Server} sent an unreadable elicitation-complete notice", name);
                }

                if (!string.IsNullOrWhiteSpace(id))
                    _ = OnUrlElicitationCompleteAsync(name, id);
                return ValueTask.CompletedTask;
            }),
        ];
    }

    /// <inheritdoc />
    async ValueTask<bool> IMcpUrlElicitationSink.DeliverAsync(McpUrlElicitation elicitation, CancellationToken ct)
    {
        var session = UrlPromptSession(elicitation.SessionId);
        var now = _time.GetUtcNow();
        var prompt = new UserProxy.McpUrlPrompt
        {
            ElicitationId = elicitation.ElicitationId,
            Server = elicitation.ServerName,
            Url = elicitation.Url,
            Message = McpElicitationSchemaDescriber.Flatten(elicitation.Message),
            Host = elicitation.Host,
            ExpiresAt = now + UrlPromptTtl,
        };

        // Remembered before publishing, so a completion that races the publish still finds it;
        // it is held until the link is out (UrlPromptShown).
        var key = (elicitation.ServerName, elicitation.ElicitationId);
        var shown = RememberUrlPrompt(key, session, now);
        try
        {
            await _publisher.PublishAsync($"{UserProxy.UserProxyTopics.UserResponse}.{_agentName}",
                new UserProxy.AgentReply
                {
                    Source = UserProxy.ReplySource.Bridge,
                    Content = UrlPromptText(prompt),
                    SessionId = session,
                    AgentName = RestartNoticeAgentName,
                    IsFinal = true,
                    ContentType = UserProxy.McpUrlPrompt.ContentType,
                    StructuredData = JsonSerializer.Serialize(prompt, JsonOptions),
                }.ToEnvelope<UserProxy.AgentReply>(source: _agentName), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _urlPrompts.TryRemove(new KeyValuePair<(string, string), UrlPromptShown>(key, shown));
            _logger.LogWarning(ex, "Could not send the user MCP server {Server}'s link ({Host})",
                elicitation.ServerName, elicitation.Host);
            return false;
        }

        _logger.LogInformation("MCP server {Server} asked the user to finish a step at {Host}; link {ElicitationId} sent to session {Session}",
            elicitation.ServerName, elicitation.Host, elicitation.ElicitationId, session);

        // The step finished while the link was on its way: say so now, after the link.
        if (shown.MarkPublished()
            && _urlPrompts.TryRemove(new KeyValuePair<(string, string), UrlPromptShown>(key, shown)))
            await PublishUrlPromptCompletedAsync(elicitation.ServerName, elicitation.ElicitationId, session);

        return true;
    }

    /// <summary>
    /// The session a link goes to: the conversation behind a user call; the primary's conversation
    /// for a subagent spawned from one; otherwise — patrol, scheduled and background runs, or a
    /// call that named no session — the background-tasks session every client shows (#851).
    /// </summary>
    internal string UrlPromptSession(string? callSessionId)
    {
        if (HandbackSessions.IsUserSession(callSessionId))
            return HandbackSessions.ConversationId(callSessionId!);

        if (HandbackSessions.IsSubagentSession(callSessionId)
            && SubagentSessions?.ResolvePrimarySession(callSessionId!) is { } primary
            && HandbackSessions.IsUserSession(primary))
            return HandbackSessions.ConversationId(primary);

        return WellKnownSessions.Scheduled;
    }

    /// <summary>The plain-text line every client shows, with or without the card.</summary>
    internal static string UrlPromptText(UserProxy.McpUrlPrompt prompt)
    {
        var server = McpElicitationSchemaDescriber.Flatten(prompt.Server);
        var message = string.IsNullOrWhiteSpace(prompt.Message) ? "" : $" {prompt.Message.TrimEnd()}";
        return $"{server} needs you to finish a step in its browser:{message} Open: {prompt.Url}";
    }

    private UrlPromptShown RememberUrlPrompt((string Server, string ElicitationId) key, string session, DateTimeOffset now)
    {
        foreach (var (stale, value) in _urlPrompts)
        {
            if (now - value.At > UrlPromptTtl)
                _urlPrompts.TryRemove(stale, out _);
        }

        var excess = _urlPrompts.Count - UrlPromptCapacity + 1;
        if (excess > 0)
        {
            foreach (var oldest in _urlPrompts.OrderBy(kvp => kvp.Value.At).Take(excess).Select(kvp => kvp.Key).ToList())
                _urlPrompts.TryRemove(oldest, out _);
        }

        var shown = new UrlPromptShown(session, now);
        _urlPrompts[key] = shown;
        return shown;
    }

    /// <summary>The server finished the step it sent a link for: the card in the user's chat closes.</summary>
    internal async Task OnUrlElicitationCompleteAsync(string server, string elicitationId)
    {
        var key = (server, elicitationId);
        if (!_urlPrompts.TryGetValue(key, out var shown) || _time.GetUtcNow() - shown.At > UrlPromptTtl)
        {
            _urlPrompts.TryRemove(key, out _);
            _logger.LogDebug("MCP server {Server} completed elicitation {ElicitationId}, which no link was sent for", server, elicitationId);
            return;
        }

        // Still being published: DeliverAsync sends the completion once the link is out.
        if (!shown.TryHoldCompletion())
            return;

        if (_urlPrompts.TryRemove(new KeyValuePair<(string, string), UrlPromptShown>(key, shown)))
            await PublishUrlPromptCompletedAsync(server, elicitationId, shown.SessionId);
    }

    private async Task PublishUrlPromptCompletedAsync(string server, string elicitationId, string sessionId)
    {
        try
        {
            await _publisher.PublishAsync($"{UserProxy.UserProxyTopics.UserResponse}.{_agentName}",
                new UserProxy.McpUrlPromptStatus
                {
                    SessionId = sessionId,
                    ElicitationId = elicitationId,
                    Server = server,
                    State = UserProxy.McpUrlPromptState.Completed,
                }.ToEnvelope<UserProxy.McpUrlPromptStatus>(source: _agentName), CancellationToken.None);
            _logger.LogInformation("MCP server {Server} reports link {ElicitationId} done", server, elicitationId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not tell session {Session} that link {ElicitationId} is done",
                sessionId, elicitationId);
        }
    }
}
