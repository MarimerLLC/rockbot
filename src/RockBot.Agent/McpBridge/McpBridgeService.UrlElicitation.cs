using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using RockBot.Agent.McpBridge.Handback;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.Tools;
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

    /// <summary>
    /// The third route a link takes to the user (#883): a plain tool call that fails with JSON-RPC
    /// error <c>-32042</c> (<c>UrlElicitationRequired</c>), its <c>error.data.elicitations</c>
    /// listing the links. The server answered, so nothing is reconnected or retried. Each link goes
    /// through the same policy, checks and cap as one asked mid-call, and on to the user's chat;
    /// the model hears that the tool has not run yet and should be called again once the user is
    /// done. With no link sent, the call stays a tool error that says why. Neither the URL nor the
    /// server's unscrubbed message reaches the model or the log.
    /// </summary>
    private async Task HandleUrlElicitationRequiredAsync(
        InvocationState state, McpProtocolException ex, HandbackReplyTarget target, CancellationToken ct)
    {
        var request = state.Request;
        var server = state.Server;
        var sw = state.Stopwatch;
        sw.Stop();

        var listed = (ex as UrlElicitationRequiredException)?.Elicitations ?? [];

        // A server that lists dozens of links gets the first few looked at; the rest are counted,
        // not each given a log line and a clause in what the model reads.
        var links = listed.Take(MaxLinksPerError).ToList();
        var ignored = listed.Count - links.Count;

        // Before the coordinator records or logs a link's message, take out every other link and
        // anything URL-shaped; the coordinator itself replaces only the link's own URL.
        foreach (var link in links)
            link.Message = ScrubOtherLinks(link.Message, link.Url, listed);

        var coordinator = server.Elicitation;
        var scope = state.ElicitationScope;

        // Questions the call asked before the error: any the bridge declined still belong in what
        // the model hears, as every other ending of a call says.
        var earlier = scope?.Records ?? [];

        // This error's links, matched by id: the scope is still open, so a legacy question from
        // another call on the server may be recorded on it meanwhile.
        var records = new List<McpElicitationRecord>();
        if (coordinator is not null && scope is not null)
        {
            foreach (var link in links)
            {
                var before = scope.Records.Count;
                await coordinator.HandleForCallAsync(link, scope, ct);
                records.AddRange(scope.Records.Skip(before)
                    .Where(r => string.Equals(r.RequestMode, "url", StringComparison.OrdinalIgnoreCase)
                                && string.Equals(r.ElicitationId, link.ElicitationId, StringComparison.Ordinal)));
            }
        }

        var trailingNotes = McpElicitationNote.DescribeDeclined(earlier, GetToolParameterNames(server, request.ToolName))
                              + (ignored > 0 ? $" The error listed {ignored} more link(s), which were ignored (at most {MaxLinksPerError} are looked at)." : "");
        var hosts = records.Select(r => r.UrlHost).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var sent = records.Count(IsSentLink);
        _logger.Log(sent > 0 ? LogLevel.Information : LogLevel.Warning,
            "← MCP {Server}/{Tool} needs the user at {Hosts} ({Sent} of {Links} link(s) sent) in {ElapsedMs}ms",
            server.Name, request.ToolName, hosts.Count > 0 ? string.Join(", ", hosts) : "(no usable link)",
            sent, listed.Count, sw.ElapsedMilliseconds);

        if (sent > 0)
        {
            await PublishToTargetAsync(new ToolInvokeResponse
            {
                ToolCallId = target.ToolCallId,
                ToolName = target.ToolName,
                Content = UrlRequiredText(server.Name, request.ToolName, records) + trailingNotes,
                IsError = false
            }, target, ct);
            return;
        }

        var reason = records.Count > 0
            ? DescribeUnsentLinks(records)
            : links.Count == 0
                ? "the error listed no usable link (each needs mode url, an elicitationId and an http(s) url)."
                : "this client is not configured to pass links from this server to the user.";

        // Settled for good when the server's policy doesn't let it send links, or no link it listed
        // is usable. A link that could not be delivered (a broker hiccup), or one over the cap after
        // earlier questions in this call, may well go through on a fresh call.
        var policy = server.Config.Elicitation;
        var final = coordinator is null || scope is null || links.Count == 0
                    || !AllowsUrlElicitation(server.Config)
                    || policy?.ResolveMode() == McpElicitationConfig.ModeDecline
                    || records.All(r => r.UrlHost is null);

        await PublishToTargetAsync(new ToolError
        {
            ToolCallId = target.ToolCallId,
            ToolName = target.ToolName,
            Code = ToolError.Codes.ExecutionFailed,
            Message = ScrubLinks(ex.Message, listed)
                      + $"\n\n[rockbot] {McpElicitationSchemaDescriber.Flatten(server.Name)}/{McpElicitationSchemaDescriber.Flatten(request.ToolName)} " +
                      "asked for the user to finish a step in their own browser, and no link was sent: " + reason +
                      (final
                          ? " Calling the tool again will fail the same way; tell the user what it needs instead."
                          : " Calling the tool again once may get the link to the user; if it fails the same way, tell the user what it needs.")
                      + trailingNotes,
            IsRetryable = !final
        }, target, ct);
    }

    /// <summary>A link that reached the user's chat.</summary>
    private static bool IsSentLink(McpElicitationRecord record) => record.IsAccepted && record.UrlHost is not null;

    /// <summary>
    /// What the model hears when a <c>-32042</c> error's links reached the user: the tool has not
    /// run, where the user was sent (host and the server's scrubbed message, never the URL), any
    /// link that was not sent and why, and to call the tool again once the user is done.
    /// </summary>
    internal static string UrlRequiredText(string server, string tool, IReadOnlyList<McpElicitationRecord> records)
    {
        var name = McpElicitationSchemaDescriber.Flatten(tool);
        var sent = records.Where(IsSentLink).ToList();
        var unsent = records.Where(r => !IsSentLink(r)).ToList();

        var builder = new System.Text.StringBuilder()
            .Append("[rockbot] ").Append(McpElicitationSchemaDescriber.Flatten(server)).Append('/').Append(name)
            .Append(" has not run yet: it needs the user to finish a step in their own browser first. ");

        builder.Append(sent.Count == 1 ? "The user was sent a link to " : $"The user was sent {sent.Count} links, to ")
            .Append(string.Join("; ", sent.Select(r =>
                $"{r.UrlHost} (\"{McpElicitationSchemaDescriber.Flatten(r.Message)}\")")))
            .Append(" in their chat; RockBot did not open ")
            .Append(sent.Count == 1 ? "it." : "them.");

        if (unsent.Count > 0)
        {
            builder.Append(' ').Append(unsent.Count == 1 ? "1 other link was" : $"{unsent.Count} other links were")
                .Append(" not sent: ").Append(DescribeUnsentLinks(unsent));
        }

        builder.Append(" Tell the user, and call ").Append(name)
            .Append(" again once they say they have finished.");
        return builder.ToString();
    }

    /// <summary>Each unsent link's host and the reason it was not sent, from its record.</summary>
    private static string DescribeUnsentLinks(IEnumerable<McpElicitationRecord> records) =>
        string.Join("; ", records.Select(r =>
            $"{McpElicitationSchemaDescriber.Flatten(r.UrlHost ?? "a link")} — " +
            McpElicitationSchemaDescriber.Flatten(r.Reason ?? $"answered '{r.Action}'"))) + ".";

    /// <summary>
    /// The server's error message with every link taken out: each listed URL, then anything else
    /// that looks like an http(s) URL, since a message the SDK couldn't read links from may still
    /// hold one.
    /// </summary>
    internal static string ScrubLinks(string message, IEnumerable<ElicitRequestParams> links)
    {
        var text = message;
        foreach (var url in links.Select(l => l.Url).OfType<string>().Where(u => u.Length > 0).OrderByDescending(u => u.Length))
            text = text.Replace(url, "[link withheld]", StringComparison.Ordinal);

        return HttpUrl().Replace(text, "[link withheld]");
    }

    /// <summary>The most links of one <c>-32042</c> error that are looked at; the rest are only counted.</summary>
    internal const int MaxLinksPerError = 5;

    /// <summary>
    /// A link's message with every other listed URL and anything else URL-shaped taken out, but
    /// its own URL left for the coordinator, which replaces it with a note that it was sent.
    /// </summary>
    internal static string ScrubOtherLinks(string? message, string? ownUrl, IEnumerable<ElicitRequestParams> links)
    {
        var text = message ?? "";
        foreach (var url in links.Select(l => l.Url).OfType<string>()
                     .Where(u => u.Length > 0 && !string.Equals(u, ownUrl, StringComparison.Ordinal))
                     .OrderByDescending(u => u.Length))
            text = text.Replace(url, "[link withheld]", StringComparison.Ordinal);

        return HttpUrl().Replace(text, m => string.Equals(m.Value, ownUrl, StringComparison.Ordinal) ? m.Value : "[link withheld]");
    }

    /// <summary>An http(s) URL, leaving off trailing punctuation so "(https://x/a)." keeps its ")."</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"https?://[^\s""'<>]*[^\s""'<>.,;:!?)\]}]", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex HttpUrl();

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
