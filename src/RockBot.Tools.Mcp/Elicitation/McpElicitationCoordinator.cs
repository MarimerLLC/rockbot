using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace RockBot.Tools.Mcp.Elicitation;

/// <summary>
/// Answers one MCP server's <c>elicitation/create</c> requests under that server's configured
/// policy. One instance per connected server; the bridge hands its <see cref="HandleAsync"/> to
/// the MCP client as the elicitation handler, which is also what makes the SDK advertise the
/// elicitation capability during <c>initialize</c>.
/// </summary>
/// <remarks>
/// <para>
/// The rule this enforces is that every elicitation terminates, quickly, with one of the three
/// answers the specification defines. A server that asks a question it cannot get answered gets
/// <c>decline</c> and the reason, the agent is told what was asked in the tool result, and the
/// tool call finishes on the server's own terms instead of hanging until the bridge's timeout.
/// </para>
/// <para>
/// Answers are never taken on faith. Configured defaults and responder output alike go through
/// <see cref="McpElicitationSchemaValidator"/>, and any field that looks like a credential
/// declines the whole request before a responder is consulted at all.
/// </para>
/// </remarks>
public sealed class McpElicitationCoordinator
{
    private readonly string _serverName;
    private readonly McpElicitationConfig _config;
    private readonly IMcpElicitationResponder? _responder;
    private readonly IMcpUrlElicitationSink? _urlSink;
    private readonly ILogger _logger;
    private readonly Dictionary<string, JsonElement> _defaults;
    private readonly List<string> _deniedFields;
    private readonly ConcurrentDictionary<McpElicitationCallScope, byte> _active = new();

    /// <summary>
    /// Serializes the per-call cap check with the attempt increment. The SDK dispatches
    /// server-initiated requests concurrently, so a check-then-act would let two simultaneous
    /// questions both slip in under the last remaining round.
    /// </summary>
    private readonly object _capGate = new();

    /// <summary>
    /// Option values that make a single-select field a decision rather than data: "Delete 12
    /// rows?" offered as <c>["yes","no"]</c> is the same checkpoint as a boolean.
    /// </summary>
    private static readonly HashSet<string> DecisionWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "yes", "no", "y", "n", "true", "false", "ok", "okay",
        "confirm", "confirmed", "cancel", "cancelled", "canceled",
        "approve", "approved", "deny", "denied", "reject", "rejected",
        "accept", "accepted", "decline", "declined", "allow", "disallow",
        "proceed", "continue", "abort", "stop", "skip",
    };

    private McpElicitationCoordinator(
        string serverName,
        McpElicitationConfig config,
        IMcpElicitationResponder? responder,
        ILogger logger,
        IMcpUrlElicitationSink? urlSink)
    {
        _serverName = serverName;
        _config = config;
        _responder = responder;
        _urlSink = urlSink;
        _logger = logger;

        // mcp.json can say "defaults": null or "deniedFields": null. Treat that as empty rather
        // than failing construction, which would surface as a misleading connection failure.
        _defaults = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in config.Defaults ?? [])
            _defaults[pair.Key] = pair.Value;
        _deniedFields = config.DeniedFields ?? [];
    }

    /// <summary>Whether this coordinator passes URL-mode links to the user (#872): the policy allows it and a sink is wired.</summary>
    public bool AcceptsUrlMode => _config.Url && _urlSink is not null;

    /// <summary>
    /// Builds a coordinator for a server, or returns null when the server's policy is
    /// <see cref="McpElicitationConfig.ModeOff"/>.
    /// </summary>
    /// <remarks>
    /// Returning null matters: with no handler the SDK does not advertise the elicitation
    /// capability, so a well-behaved server never asks in the first place. That is a cleaner
    /// answer than advertising support and refusing every question.
    /// </remarks>
    /// <param name="urlSink">
    /// Where a URL-mode elicitation's link goes (#872). Used only when <paramref name="config"/>
    /// sets <see cref="McpElicitationConfig.Url"/>; without it, URL mode is declined.
    /// </param>
    public static McpElicitationCoordinator? TryCreate(
        string serverName,
        McpElicitationConfig? config,
        IMcpElicitationResponder? responder,
        ILogger logger,
        IMcpUrlElicitationSink? urlSink = null)
    {
        var effective = config ?? new McpElicitationConfig();

        if (!effective.IsRecognizedMode)
        {
            logger.LogWarning(
                "MCP server {Server} has an unrecognized elicitation mode '{Mode}'; treating it as '{Fallback}'",
                serverName, effective.Mode, McpElicitationConfig.ModeDecline);
        }

        var mode = effective.ResolveMode();
        if (mode == McpElicitationConfig.ModeOff)
        {
            logger.LogDebug(
                "MCP server {Server} has elicitation disabled; the capability will not be advertised",
                serverName);
            return null;
        }

        if (mode is McpElicitationConfig.ModeAuto or McpElicitationConfig.ModeHandback && responder is null)
        {
            logger.LogInformation(
                "MCP server {Server} is configured for automatic elicitation but no responder is " +
                "registered; only configured defaults can be answered",
                serverName);
        }

        return new McpElicitationCoordinator(serverName, effective, responder, logger, urlSink);
    }

    /// <summary>
    /// Registers a tool call as in flight. Dispose the returned scope when the call finishes;
    /// read <see cref="McpElicitationCallScope.Records"/> first to report what was asked.
    /// </summary>
    /// <remarks>
    /// The scope also becomes the current call for this async flow. Under the 2026-07-28 protocol
    /// the client resolves a server's input request (MRTR) inside <c>CallToolAsync</c>'s own flow,
    /// so the question is attributed to exactly the call that provoked it. A legacy
    /// <c>elicitation/create</c> from an older server arrives on the session's message loop
    /// instead, where there is no current call, and attribution falls back to every call open
    /// against the server.
    /// </remarks>
    public McpElicitationCallScope BeginCall(string toolName, string? arguments, string? sessionId = null)
        => BeginCall(toolName, arguments, sessionId, handback: null);

    /// <summary>
    /// <see cref="BeginCall(string, string?, string?)"/> for a call that can take a hand-back:
    /// in <see cref="McpElicitationConfig.ModeHandback"/>, its questions go to
    /// <paramref name="handback"/> rather than the responder.
    /// </summary>
    public McpElicitationCallScope BeginCall(
        string toolName, string? arguments, string? sessionId, IMcpHandbackChannel? handback)
    {
        var previous = CurrentCall.Value;
        var scope = new McpElicitationCallScope(toolName, arguments, sessionId, s =>
        {
            _active.TryRemove(s, out _);
            if (ReferenceEquals(CurrentCall.Value, s))
                CurrentCall.Value = previous;
        }, handback);
        _active[scope] = 0;
        CurrentCall.Value = scope;
        return scope;
    }

    /// <summary>
    /// A scope for a call that isn't in flight as far as the server's other questions go: a
    /// background task, whose input requests arrive on the bridge's poll rather than inside a
    /// tool call. It isn't registered with the coordinator, so a question from another call
    /// can't be attributed to it; its own questions go through
    /// <see cref="HandleForCallAsync"/>, which names it explicitly. Its attempts and records
    /// accumulate across rounds as an open call's do, so <c>maxPerCall</c> and the result's
    /// note work the same, and it outlives a reconnect: any later connection's coordinator can
    /// answer for it. Disposing it does nothing.
    /// </summary>
    public static McpElicitationCallScope BeginDetachedCall(
        string toolName, string? arguments, string? sessionId, IMcpHandbackChannel? handback = null)
        => new(toolName, arguments, sessionId, _ => { }, handback);

    /// <summary>
    /// Answers one question asked by the call behind <paramref name="scope"/>, exactly as
    /// <see cref="HandleAsync"/> would for a question attributed to that call alone. Never throws.
    /// </summary>
    public async ValueTask<ElicitResult> HandleForCallAsync(
        ElicitRequestParams? request, McpElicitationCallScope scope, CancellationToken ct)
    {
        IReadOnlyList<McpElicitationCallScope> scopes = [scope];
        try
        {
            return await HandleCoreAsync(request, [scope], exact: true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug("Elicitation for MCP server {Server} was cancelled before it was answered", _serverName);
            return Answer(request, McpElicitationActions.Cancel,
                "the request was cancelled before an answer was ready", scopes);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Elicitation handling failed for MCP server {Server}", _serverName);
            return Answer(request, McpElicitationActions.Decline, "the client could not process the request", scopes);
        }
    }

    /// <summary>The call open in the current async flow, if any (see <see cref="BeginCall"/>).</summary>
    private static readonly AsyncLocal<McpElicitationCallScope?> CurrentCall = new();

    /// <summary>
    /// The calls a question can be attributed to: exactly the current flow's call when it is one
    /// of this server's open calls (MRTR), otherwise every call open against this server.
    /// </summary>
    private List<McpElicitationCallScope> AttributableCalls()
        => CurrentCall.Value is { } current && _active.ContainsKey(current)
            ? [current]
            : [.. _active.Keys];

    /// <summary>
    /// Handles one <c>elicitation/create</c> request. Never throws: an elicitation that fails to
    /// produce an answer is answered <c>decline</c>, because a thrown handler leaves the server
    /// holding an error where the protocol gives it a defined outcome.
    /// </summary>
    public async ValueTask<ElicitResult> HandleAsync(ElicitRequestParams? request, CancellationToken ct)
    {
        try
        {
            var scopes = AttributableCalls();
            var exact = scopes is [var only] && ReferenceEquals(CurrentCall.Value, only);
            return await HandleCoreAsync(request, scopes, exact, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The SDK withdrew the request (the tool call was cancelled or the session closed).
            // Expected, not a fault — and the agent should still hear that a question was asked.
            _logger.LogDebug("Elicitation for MCP server {Server} was cancelled before it was answered", _serverName);
            return Answer(request, McpElicitationActions.Cancel,
                "the request was cancelled before an answer was ready", AttributableCalls());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Elicitation handling failed for MCP server {Server}", _serverName);
            return Answer(request, McpElicitationActions.Decline, "the client could not process the request", AttributableCalls());
        }
    }

    /// <param name="exact">
    /// The question is known to come from <paramref name="scopes"/>' single call (MRTR in that
    /// call's own flow, or a background task's poll), so it may be handed back.
    /// </param>
    private async ValueTask<ElicitResult> HandleCoreAsync(
        ElicitRequestParams? request, List<McpElicitationCallScope> scopes, bool exact, CancellationToken ct)
    {
        if (request is null)
            return Answer(null, McpElicitationActions.Decline, "the request carried no parameters", null);

        // An elicitation with nothing in flight has no caller waiting on it and no tool-call
        // context to answer from — during discovery, say. Decline rather than guess.
        if (scopes.Count == 0)
        {
            return Answer(request, McpElicitationActions.Decline,
                "no tool call was in flight, so there is nothing to answer from", scopes);
        }

        if (_config.ResolveMode() == McpElicitationConfig.ModeDecline)
        {
            return Answer(request, McpElicitationActions.Decline,
                "this client is configured not to answer questions from this server", scopes);
        }

        if (string.Equals(request.Mode, UrlMode, StringComparison.OrdinalIgnoreCase))
            return await HandleUrlAsync(request, scopes, ct).ConfigureAwait(false);

        if (!string.Equals(request.Mode, "form", StringComparison.OrdinalIgnoreCase))
        {
            return Answer(request, McpElicitationActions.Decline,
                $"'{request.Mode}' mode elicitation is not a mode this client knows", scopes);
        }

        if (!TryCountAttempt(scopes, out var attempts))
        {
            return Answer(request, McpElicitationActions.Decline,
                $"already handled {attempts} question(s) during this tool call (limit {_config.MaxPerCall})",
                scopes);
        }

        // A field the SDK could not model (a type outside MCP's primitive subset, e.g. "object")
        // arrives as a null definition with its title and description discarded. The client
        // cannot tell what it is for — including whether it is a credential — so it answers none
        // of the form rather than guess.
        var unreadable = UnreadableFields(request.RequestedSchema);
        if (unreadable.Count > 0)
        {
            return Answer(request, McpElicitationActions.Decline,
                $"the request asks for {string.Join(", ", unreadable)} in a form this client cannot read, " +
                "so it cannot tell what the value is for",
                scopes);
        }

        var sensitive = McpSensitiveFieldDetector.FindSensitiveFields(request.RequestedSchema, _deniedFields);
        if (sensitive.Count > 0)
        {
            return Answer(request, McpElicitationActions.Decline,
                $"the request asks for {string.Join(", ", sensitive)}, which this client never supplies on a user's behalf",
                scopes);
        }

        var defaults = ResolveDefaults(request.RequestedSchema);
        var fieldNames = McpElicitationSchemaDescriber.FieldNames(request.RequestedSchema);

        // Operator-configured defaults that cover the whole form settle it without a model call.
        if (fieldNames.Count > 0 && defaults.Count == fieldNames.Count)
        {
            var configured = McpElicitationSchemaValidator.Validate(request.RequestedSchema, defaults);
            if (configured.IsValid)
                return Answer(request, McpElicitationActions.Accept, "answered from configured defaults", scopes, configured.Content);
        }

        // Hand-back: the question goes to the agent that made the call. Only for exactly one call
        // in this flow (MRTR attribution) that the bridge marked as able to take one; anything
        // else falls through to the responder, as in auto mode.
        if (_config.ResolveMode() == McpElicitationConfig.ModeHandback
            && scopes is [{ Handback: { } channel } only]
            && exact)
        {
            return await HandBackAsync(request, only, channel, defaults, fieldNames, ct).ConfigureAwait(false);
        }

        // A yes/no field — a boolean, or a choice between "yes"/"no"-style options — is a
        // checkpoint the server put there for a person. Answering it from a model would defeat
        // the point of asking, so only an operator default may settle one. A required decision
        // left open declines the form; an optional one is withheld, so the server applies its
        // own default for it.
        var decisions = DecisionFields(request.RequestedSchema, defaults);
        if (decisions.Count > 0
            && (decisions.Count == fieldNames.Count - defaults.Count
                || decisions.Any(f => request.RequestedSchema!.Required?.Contains(f) == true)))
        {
            return Answer(request, McpElicitationActions.Decline,
                "this is a yes/no decision, which this client does not make on a user's behalf; " +
                "confirm it in the tool arguments or configure an elicitation default",
                scopes);
        }

        if (_responder is null)
        {
            return Answer(request, McpElicitationActions.Decline,
                "this client has no way to answer the question; supply the value in the tool call instead",
                scopes);
        }

        var context = new McpElicitationContext(
            _serverName,
            request,
            [.. scopes.Select(s => new McpElicitationCallContext(s.ToolName, s.Arguments, s.SessionId))],
            defaults);

        McpElicitationAnswer answer;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (_config.ResponderTimeoutMs > 0)
                budget.CancelAfter(_config.ResponderTimeoutMs);

            answer = await _responder.AnswerAsync(context, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Answer(request, McpElicitationActions.Decline,
                $"the client took longer than {_config.ResponderTimeoutMs}ms to work out an answer",
                scopes);
        }
        catch (OperationCanceledException)
        {
            // The SDK withdrew the request; HandleAsync answers it as a cancellation.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Elicitation responder failed for MCP server {Server}", _serverName);
            return Answer(request, McpElicitationActions.Decline, "the client failed to work out an answer", scopes);
        }

        if (!answer.Accepted)
        {
            return Answer(request, McpElicitationActions.Decline,
                answer.Reason ?? "the client had no answer for this question", scopes);
        }

        // Match the responder's keys to the server's field names case-insensitively, as defaults
        // already are — "Mailbox" for "mailbox" is the same answer, not an invented field.
        // Decision fields the responder was not allowed to settle are withheld.
        var canonical = fieldNames.ToDictionary(n => n, n => n, StringComparer.OrdinalIgnoreCase);
        var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (answer.Content is { Count: > 0 })
        {
            foreach (var pair in answer.Content)
            {
                var key = canonical.GetValueOrDefault(pair.Key, pair.Key);
                if (!decisions.Contains(key, StringComparer.Ordinal))
                    merged[key] = pair.Value;
            }
        }

        // Configured defaults overwrite the responder: they are the operator's answer, not a guess.
        foreach (var pair in defaults)
            merged[pair.Key] = pair.Value;

        var validated = McpElicitationSchemaValidator.Validate(request.RequestedSchema, merged);
        if (validated.IgnoredFields.Count > 0)
        {
            _logger.LogDebug(
                "Dropping {Count} field(s) the elicitation answer invented for MCP server {Server}: {Fields}",
                validated.IgnoredFields.Count, _serverName, string.Join(", ", validated.IgnoredFields));
        }

        if (!validated.IsValid)
        {
            return Answer(request, McpElicitationActions.Decline,
                $"the answer did not fit the requested form ({string.Join("; ", validated.Errors)})",
                scopes);
        }

        // "accept" with nothing in it tells the server the user agreed and chose to give no
        // values — a claim nobody made. A form that asked for something and got none of it
        // is a decline.
        if (fieldNames.Count > 0 && validated.Content.Count == 0)
        {
            return Answer(request, McpElicitationActions.Decline,
                "the client's answer supplied none of the requested fields", scopes);
        }

        return Answer(request, McpElicitationActions.Accept, null, scopes, validated.Content);
    }

    private const string UrlMode = "url";

    /// <summary>
    /// Counts one question against every call in <paramref name="scopes"/>, unless one of them has
    /// already reached <see cref="McpElicitationConfig.MaxPerCall"/>. False (nothing counted) when
    /// over the cap; <paramref name="attempts"/> is then the count that hit it.
    /// </summary>
    private bool TryCountAttempt(List<McpElicitationCallScope> scopes, out int attempts)
    {
        lock (_capGate)
        {
            attempts = scopes.Max(s => s.Attempts);
            if (attempts >= _config.MaxPerCall)
                return false;

            foreach (var scope in scopes)
                scope.CountAttempt();
            return true;
        }
    }

    /// <summary>
    /// A URL-mode elicitation (#872): the server wants a person to finish a step (sign-in, captcha,
    /// 2FA) in their own browser. With the server's policy allowing it and a sink to show the link,
    /// the link goes to the user and the answer is <c>accept</c> — they have been shown it; the
    /// server waits for them on its own terms. Otherwise <c>decline</c>. It counts toward
    /// <see cref="McpElicitationConfig.MaxPerCall"/> like any question, so a looping server can't
    /// flood the user with links. The URL is never recorded or logged: only its host.
    /// </summary>
    private async ValueTask<ElicitResult> HandleUrlAsync(
        ElicitRequestParams request, List<McpElicitationCallScope> scopes, CancellationToken ct)
    {
        var url = request.Url;
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri)
                   && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.Host
            : null;
        var message = ScrubUrl(request.Message, url);

        ElicitResult Decline(string reason) =>
            Answer(request, McpElicitationActions.Decline, reason, scopes,
                elicitationId: request.ElicitationId, urlHost: host, message: message);

        if (!_config.Url || _urlSink is null)
        {
            return Decline("'url' mode elicitation needs a person to open a link, and this client is not " +
                           "configured to pass links from this server to the user");
        }

        if (host is null)
            return Decline("the request's link is not an absolute http(s) URL");

        if (string.IsNullOrWhiteSpace(request.ElicitationId))
            return Decline("the request carried no elicitationId");

        // The link goes to one conversation. A legacy request attributed to calls from several
        // sessions can't say whose user should get it.
        var sessions = scopes.Select(s => s.SessionId).Distinct(StringComparer.Ordinal).ToList();
        if (sessions.Count > 1)
            return Decline("calls from more than one conversation were open, so the client can't tell whose user should get the link");

        if (!TryCountAttempt(scopes, out var attempts))
        {
            return Decline($"already handled {attempts} question(s) during this tool call (limit {_config.MaxPerCall})");
        }

        bool delivered;
        try
        {
            delivered = await _urlSink.DeliverAsync(
                new McpUrlElicitation(_serverName, request.ElicitationId!, url!, host, message, sessions[0]), ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not show the user MCP server {Server}'s link ({Host})", _serverName, host);
            delivered = false;
        }

        return delivered
            ? Answer(request, McpElicitationActions.Accept,
                $"the user was sent a link to {host} to finish this step in their own browser; RockBot did not open it",
                scopes, elicitationId: request.ElicitationId, urlHost: host, message: message)
            : Decline("the link could not be delivered to the user");
    }

    /// <summary>The server's message with any copy of the link taken out, so it can be recorded and shown to the model.</summary>
    private static string ScrubUrl(string? message, string? url)
    {
        var text = message ?? "(no message)";
        return string.IsNullOrEmpty(url) ? text : text.Replace(url, "[link sent to the user]", StringComparison.Ordinal);
    }

    /// <summary>
    /// Hands the question to the calling agent and turns its answer into the server's. The
    /// answer was validated where the agent gave it (<c>mcp_answer</c>); it is validated again
    /// here, after configured defaults are merged over it, because nothing reaches a server
    /// unvalidated.
    /// </summary>
    private async ValueTask<ElicitResult> HandBackAsync(
        ElicitRequestParams request,
        McpElicitationCallScope scope,
        IMcpHandbackChannel channel,
        Dictionary<string, JsonElement> defaults,
        IReadOnlyList<string> fieldNames,
        CancellationToken ct)
    {
        IReadOnlyList<McpElicitationCallScope> scopes = [scope];
        var outcome = await channel.AskAsync(new McpHandbackQuestion(_serverName, request, scope.Attempts), ct)
            .ConfigureAwait(false);

        if (!string.Equals(outcome.Action, McpElicitationActions.Accept, StringComparison.OrdinalIgnoreCase))
        {
            var action = string.Equals(outcome.Action, McpElicitationActions.Cancel, StringComparison.OrdinalIgnoreCase)
                ? McpElicitationActions.Cancel
                : McpElicitationActions.Decline;
            return Answer(request, action, outcome.Reason ?? "the calling agent declined the question", scopes);
        }

        var canonical = fieldNames.ToDictionary(n => n, n => n, StringComparer.OrdinalIgnoreCase);
        var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var pair in outcome.Content ?? new Dictionary<string, JsonElement>())
            merged[canonical.GetValueOrDefault(pair.Key, pair.Key)] = pair.Value;
        foreach (var pair in defaults)
            merged[pair.Key] = pair.Value;

        var validated = McpElicitationSchemaValidator.Validate(request.RequestedSchema, merged);
        if (!validated.IsValid)
        {
            return Answer(request, McpElicitationActions.Decline,
                $"the answer did not fit the requested form ({string.Join("; ", validated.Errors)})", scopes);
        }

        if (fieldNames.Count > 0 && validated.Content.Count == 0)
            return Answer(request, McpElicitationActions.Decline, "the answer supplied none of the requested fields", scopes);

        return Answer(request, McpElicitationActions.Accept, outcome.Reason ?? "answered by the calling agent", scopes,
            validated.Content);
    }

    /// <summary>
    /// Whether a field asks for a decision rather than data: a boolean, or a single choice
    /// between options that are all yes/no/confirm/cancel-style words.
    /// </summary>
    internal static bool IsDecisionField(ElicitRequestParams.PrimitiveSchemaDefinition? definition)
    {
        return definition switch
        {
            ElicitRequestParams.BooleanSchema => true,
            ElicitRequestParams.UntitledSingleSelectEnumSchema e => AreDecisionWords(e.Enum),
            ElicitRequestParams.TitledSingleSelectEnumSchema e => AreDecisionWords([.. e.OneOf.Select(o => o.Const)]),
#pragma warning disable MCP9001 // deprecated by the spec, still emitted by older servers
            ElicitRequestParams.LegacyTitledEnumSchema e => AreDecisionWords(e.Enum),
#pragma warning restore MCP9001
            _ => false,
        };

        static bool AreDecisionWords(IList<string>? values)
            => values is { Count: > 0 } && values.All(v => DecisionWords.Contains(v?.Trim() ?? string.Empty));
    }

    /// <summary>Decision fields that configured defaults did not settle.</summary>
    private static List<string> DecisionFields(
        ElicitRequestParams.RequestSchema? schema,
        IReadOnlyDictionary<string, JsonElement> defaults)
    {
        if (schema?.Properties is not { Count: > 0 } properties)
            return [];

        return [.. properties
            .Where(p => IsDecisionField(p.Value) && !defaults.ContainsKey(p.Key))
            .Select(p => p.Key)];
    }

    /// <summary>
    /// Fields whose definition the SDK could not deserialize — it yields null for a type outside
    /// the primitive subset MCP allows.
    /// </summary>
    private static List<string> UnreadableFields(ElicitRequestParams.RequestSchema? schema)
    {
        if (schema?.Properties is not { Count: > 0 } properties)
            return [];

        return [.. properties.Where(p => p.Value is null).Select(p => p.Key)];
    }

    /// <summary>
    /// Picks the configured defaults that this request actually asks for, dropping any that no
    /// longer fit the server's schema so a stale default is never forwarded.
    /// </summary>
    private Dictionary<string, JsonElement> ResolveDefaults(ElicitRequestParams.RequestSchema? schema)
    {
        var resolved = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (_defaults.Count == 0 || schema?.Properties is not { Count: > 0 } properties)
            return resolved;

        foreach (var pair in properties)
        {
            if (!_defaults.TryGetValue(pair.Key, out var configured))
                continue;

            var check = CheckDefault(pair.Key, pair.Value, configured);

            // Defaults bound from appsettings, Helm or environment variables arrive as strings
            // ("true", "5"). For a boolean or number field, read the operator's string as the
            // JSON literal it spells. This applies to operator configuration only — responder
            // output is never coerced.
            if (!check.IsValid
                && configured.ValueKind == JsonValueKind.String
                && pair.Value is ElicitRequestParams.BooleanSchema or ElicitRequestParams.NumberSchema
                && TryParseLiteral(configured.GetString(), out var literal))
            {
                var literalCheck = CheckDefault(pair.Key, pair.Value, literal);
                if (literalCheck.IsValid)
                {
                    configured = literal;
                    check = literalCheck;
                }
            }

            if (check.IsValid)
            {
                resolved[pair.Key] = configured.Clone();
            }
            else
            {
                _logger.LogWarning(
                    "Configured elicitation default for {Server}.{Field} does not fit the schema the server sent: {Errors}",
                    _serverName, pair.Key, string.Join("; ", check.Errors));
            }
        }

        return resolved;
    }

    private static McpElicitationValidationResult CheckDefault(
        string name, ElicitRequestParams.PrimitiveSchemaDefinition definition, JsonElement value)
        => McpElicitationSchemaValidator.Validate(
            new ElicitRequestParams.RequestSchema
            {
                Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition> { [name] = definition },
            },
            new Dictionary<string, JsonElement>(StringComparer.Ordinal) { [name] = value });

    private static bool TryParseLiteral(string? text, out JsonElement literal)
    {
        literal = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        try
        {
            using var document = JsonDocument.Parse(text.Trim());
            literal = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private ElicitResult Answer(
        ElicitRequestParams? request,
        string action,
        string? reason,
        IReadOnlyList<McpElicitationCallScope>? scopes,
        IReadOnlyDictionary<string, JsonElement>? content = null,
        string? elicitationId = null,
        string? urlHost = null,
        string? message = null)
    {
        var answeredFields = content is { Count: > 0 }
            ? content.Keys.ToArray()
            : Array.Empty<string>();

        // A url-mode request's link never reaches the record or the log (#872): the caller passes
        // the message with it taken out, and the host alone.
        var isUrl = string.Equals(request?.Mode, UrlMode, StringComparison.OrdinalIgnoreCase);
        var record = new McpElicitationRecord
        {
            ServerName = _serverName,
            RequestMode = request?.Mode ?? "form",
            Message = message ?? (isUrl ? ScrubUrl(request?.Message, request?.Url) : request?.Message ?? "(no message)"),
            Action = action,
            Reason = reason,
            RequestedFields = McpElicitationSchemaDescriber.FieldNames(request?.RequestedSchema),
            AnsweredFields = answeredFields,
            ElicitationId = elicitationId ?? (isUrl ? request?.ElicitationId : null),
            UrlHost = urlHost,
        };

        if (scopes is { Count: > 0 })
        {
            foreach (var scope in scopes)
                scope.Record(record);
        }

        if (record.IsAccepted)
        {
            _logger.LogInformation(
                "MCP {Server} asked mid-call and was answered: fields=[{Fields}] ({Reason})",
                _serverName, string.Join(", ", record.AnsweredFields), reason ?? "answered");
        }
        else
        {
            _logger.LogInformation(
                "MCP {Server} asked mid-call and was declined: {Reason} | question: {Message}",
                _serverName, reason ?? "(no reason)", McpElicitationSchemaDescriber.Flatten(record.Message));
        }

        return new ElicitResult
        {
            Action = action,
            Content = content is { Count: > 0 }
                ? content.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
                : null,
        };
    }
}
