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
    /// <summary>How long a delivered link's id is remembered for its completion notice.</summary>
    private static readonly TimeSpan UrlPromptTtl = TimeSpan.FromHours(2);

    /// <summary>At most this many delivered links are remembered; the oldest go first.</summary>
    private const int UrlPromptCapacity = 256;

    /// <summary>Delivered links by server and elicitation id: the session their completion goes to.</summary>
    private readonly ConcurrentDictionary<(string Server, string ElicitationId), (string SessionId, DateTimeOffset At)> _urlPrompts = new();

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
        var prompt = new UserProxy.McpUrlPrompt
        {
            ElicitationId = elicitation.ElicitationId,
            Server = elicitation.ServerName,
            Url = elicitation.Url,
            Message = McpElicitationSchemaDescriber.Flatten(elicitation.Message),
            Host = elicitation.Host,
        };

        // Remembered before publishing, so a completion that races the publish still finds it.
        RememberUrlPrompt(elicitation.ServerName, elicitation.ElicitationId, session);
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
            _urlPrompts.TryRemove((elicitation.ServerName, elicitation.ElicitationId), out _);
            _logger.LogWarning(ex, "Could not send the user MCP server {Server}'s link ({Host})",
                elicitation.ServerName, elicitation.Host);
            return false;
        }

        _logger.LogInformation("MCP server {Server} asked the user to finish a step at {Host}; link {ElicitationId} sent to session {Session}",
            elicitation.ServerName, elicitation.Host, elicitation.ElicitationId, session);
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

    private void RememberUrlPrompt(string server, string elicitationId, string session)
    {
        var now = _time.GetUtcNow();
        foreach (var (key, value) in _urlPrompts)
        {
            if (now - value.At > UrlPromptTtl)
                _urlPrompts.TryRemove(key, out _);
        }

        var excess = _urlPrompts.Count - UrlPromptCapacity + 1;
        if (excess > 0)
        {
            foreach (var oldest in _urlPrompts.OrderBy(kvp => kvp.Value.At).Take(excess).Select(kvp => kvp.Key).ToList())
                _urlPrompts.TryRemove(oldest, out _);
        }

        _urlPrompts[(server, elicitationId)] = (session, now);
    }

    /// <summary>The server finished the step it sent a link for: the card in the user's chat closes.</summary>
    internal async Task OnUrlElicitationCompleteAsync(string server, string elicitationId)
    {
        if (!_urlPrompts.TryRemove((server, elicitationId), out var remembered)
            || _time.GetUtcNow() - remembered.At > UrlPromptTtl)
        {
            _logger.LogDebug("MCP server {Server} completed elicitation {ElicitationId}, which no link was sent for", server, elicitationId);
            return;
        }

        try
        {
            await _publisher.PublishAsync($"{UserProxy.UserProxyTopics.UserResponse}.{_agentName}",
                new UserProxy.McpUrlPromptStatus
                {
                    SessionId = remembered.SessionId,
                    ElicitationId = elicitationId,
                    State = UserProxy.McpUrlPromptState.Completed,
                }.ToEnvelope<UserProxy.McpUrlPromptStatus>(source: _agentName), CancellationToken.None);
            _logger.LogInformation("MCP server {Server} reports link {ElicitationId} done", server, elicitationId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not tell session {Session} that link {ElicitationId} is done",
                remembered.SessionId, elicitationId);
        }
    }
}
