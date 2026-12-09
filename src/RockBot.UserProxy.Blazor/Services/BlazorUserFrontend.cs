using RockBot.Host;
using RockBot.UserProxy.ChatState;

namespace RockBot.UserProxy.Blazor.Services;

/// <summary>
/// Blazor implementation of IUserFrontend. Turns each callback into a <see cref="ChatEvent"/>
/// for the chat state; the UI renders from that state.
/// </summary>
public sealed class BlazorUserFrontend(ChatStateService chatState, McpSignInStateService? signIns = null) : IUserFrontend
{
    /// <summary>This front end's channel, as a <see cref="ReplyOrigin.Channel"/> names it.</summary>
    internal const string Channel = "blazor";

    /// <summary>The one session the Blazor UI shows and sends in.</summary>
    internal const string ViewingSessionId = WellKnownSessions.Primary;

    /// <summary>
    /// The conversation as loaded from history. A reply from another session that has no origin
    /// gets the fallback anchor naming its session (#841) in its content. A reply with an origin
    /// keeps its content as is: the page draws its anchor when it renders
    /// (<see cref="MessageDisplay.Content"/>), as it does for the live copy (#809).
    /// </summary>
    public static HistoryLoaded HistoryEvent(ConversationHistoryResponse history, string sessionId, DateTimeOffset now) =>
        new([.. history.Turns.Select(t => string.Equals(t.Role, "user", StringComparison.OrdinalIgnoreCase) || t.Origin is not null ? t : t with
            {
                Content = ReplyOriginFormatter.WithQuotedAnchor(
                    t.Content, null, t.Source, t.ImportedFromSessionId ?? t.SessionId ?? sessionId, Channel, sessionId, now),
            })],
            sessionId);

    /// <summary>
    /// Learned from the first IsFinal=true reply. Used to distinguish primary agent
    /// progress from external A2A agent progress (both arrive as unsolicited non-final
    /// messages with a non-empty AgentName).
    /// </summary>
    private string? _primaryAgentName;

    /// <summary>
    /// A tool call waiting for approval, or a change in one (#871). Shown when it is this UI's
    /// conversation's, or a scheduled, patrol or A2A run's (those belong to no conversation). Another
    /// conversation's approval is decided there: the agent refuses a decision from elsewhere.
    /// </summary>
    public Task OnPendingActionAsync(PendingActionNotice notice, CancellationToken cancellationToken = default)
    {
        if (!ShowsApproval(notice))
            return Task.CompletedTask;
        // A notice that answers one session's decision ("unavailable", or a refused edit) isn't
        // ours when another client made it.
        if (notice.AnswersSession is { } answers && !string.Equals(answers, ViewingSessionId, StringComparison.Ordinal))
            return Task.CompletedTask;
        chatState.Apply(new PendingActionNoticed(notice));
        return Task.CompletedTask;
    }

    /// <summary>Whether this UI shows <paramref name="notice"/>'s approval card (#871).</summary>
    public static bool ShowsApproval(PendingActionNotice notice) =>
        notice.SessionId is null || string.Equals(notice.SessionId, ViewingSessionId, StringComparison.Ordinal);

    public Task DisplayReplyAsync(AgentReply reply, CancellationToken cancellationToken = default)
    {
        // A handed-back MCP question, shown as a form. It comes from the bridge, not the
        // primary agent, so it must not teach us the agent's name; nor does it end the turn.
        if (string.Equals(reply.ContentType, McpQuestionForm.ContentType, StringComparison.OrdinalIgnoreCase))
        {
            chatState.Apply(new McpQuestionReceived(reply, McpQuestionFormModel.TryParseForm(reply.StructuredData)));
            return Task.CompletedTask;
        }

        // An MCP server's link for the user to finish a step in its browser (#872). Also from the
        // bridge, so it neither teaches the agent's name nor ends the turn.
        if (string.Equals(reply.ContentType, McpUrlPrompt.ContentType, StringComparison.OrdinalIgnoreCase))
        {
            chatState.Apply(new McpUrlPromptReceived(reply, TryParseUrlPrompt(reply.StructuredData)));
            return Task.CompletedTask;
        }

        // Learn the primary agent name from the first final reply we see.
        if (reply.IsFinal && _primaryAgentName is null && !string.IsNullOrEmpty(reply.AgentName))
            _primaryAgentName = reply.AgentName;

        var category = CategorizeReply(reply);

        // An unsolicited reply whose work started elsewhere shows an origin anchor, so the user can
        // re-ground a message that arrived after the originating session is gone. The page draws
        // it when it renders, from the message's Origin, in the viewer's zone: this service runs
        // on the server and is shared by every open page (MessageDisplay.Content). A reply from
        // another session that has no origin gets the fallback anchor naming its session (#841)
        // here; it has no time in it.
        var displayReply = reply.Origin is not null ? reply : reply with
        {
            Content = ReplyOriginFormatter.WithQuotedAnchor(
                reply.Content, null, reply.Source, reply.SessionId, Channel, ViewingSessionId, DateTimeOffset.UtcNow),
        };

        // Final result — a permanent chat bubble; clears the progress indicator
        chatState.Apply(new ReplyReceived(displayReply, category));
        return Task.CompletedTask;
    }

    public Task DisplayStatusAsync(AgentReply reply, CancellationToken cancellationToken = default)
    {
        var category = CategorizeReply(reply);
        var agentName = LogAgentName(reply);

        // A structured tool call: one entry per call, updated in place as it finishes.
        if (reply.ToolCall is { } toolCall && !reply.IsCompletion)
        {
            chatState.Apply(new ToolCallReported(category, agentName, toolCall, reply.Content));
            return Task.CompletedTask;
        }

        // Non-final progress — append to the source's activity log bubble
        // instead of creating a separate bubble per message.
        // IsCompletion signals the source has finished (e.g. subagent result Phase 1) —
        // close the activity log so the spinner and header indicator disappear.
        chatState.Apply(new ActivityReported(category, agentName, reply.Content, reply.IsCompletion));
        return Task.CompletedTask;
    }

    // ── Structured agent events (#795) ──────────────────────────────────────

    public Task OnSubagentStartedAsync(SubagentStarted started, CancellationToken cancellationToken = default)
    {
        chatState.Apply(new SubagentRunStarted(started));
        return Task.CompletedTask;
    }

    public Task OnSubagentFinishedAsync(SubagentFinished finished, CancellationToken cancellationToken = default)
    {
        chatState.Apply(new SubagentRunFinished(finished));
        return Task.CompletedTask;
    }

    public Task OnWispStartedAsync(WispStarted started, CancellationToken cancellationToken = default)
    {
        if (IsThisViewsWisp(started.ThreadId))
            chatState.Apply(new WispRunStarted(started));
        return Task.CompletedTask;
    }

    public Task OnWispFinishedAsync(WispFinished finished, CancellationToken cancellationToken = default)
    {
        if (IsThisViewsWisp(finished.ThreadId))
            chatState.Apply(new WispRunFinished(finished));
        return Task.CompletedTask;
    }

    // #933: a wisp belongs to this view when it ran for this conversation, or for a schedule or
    // background job (scheduled, scheduled-system), whose work every client shows.
    internal static bool IsThisViewsWisp(string threadId) =>
        string.Equals(threadId, ViewingSessionId, StringComparison.Ordinal) || WellKnownSessions.IsBroadcast(threadId);

    public Task OnActiveWorkSnapshotAsync(ActiveStatusResponse snapshot, CancellationToken cancellationToken = default)
    {
        chatState.Apply(new ActiveStatusReconciled(snapshot));
        return Task.CompletedTask;
    }

    public Task OnPlanSnapshotAsync(PlanSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        if (IsThisViewsList(snapshot.Source, snapshot.ThreadId))
            chatState.Apply(new PlanSnapshotReceived(snapshot));
        return Task.CompletedTask;
    }

    public Task OnPlanDeltaAsync(PlanDelta delta, CancellationToken cancellationToken = default)
    {
        if (IsThisViewsList(delta.Source, delta.ThreadId))
            chatState.Apply(new PlanDeltaReceived(delta));
        return Task.CompletedTask;
    }

    // A plan shown as the user's (#893: a delegating turn's plan, checked off as its results come
    // back) must belong to the conversation on show; another conversation's would replace it.
    // Subagents' lists are keyed by their own run id and stay as before.
    internal static bool IsThisViewsList(ReplySource source, string threadId) =>
        PlanItemStatus.KeyFor(source) != ReplySourceKind.Primary
        || string.Equals(threadId, ViewingSessionId, StringComparison.Ordinal);

    // Run events for a turn this view stopped waiting on (it timed out): the agent is still at it.
    public Task OnRunStartedAsync(RunStarted run, CancellationToken cancellationToken = default)
    {
        chatState.Apply(new TurnHeartbeat(run.RunId, null));
        return Task.CompletedTask;
    }

    public Task OnRunHeartbeatAsync(RunHeartbeat heartbeat, CancellationToken cancellationToken = default)
    {
        chatState.Apply(new TurnHeartbeat(heartbeat.RunId, heartbeat.Status));
        return Task.CompletedTask;
    }

    public Task OnRunFinishedAsync(RunFinished run, CancellationToken cancellationToken = default)
    {
        chatState.Apply(new LateRunFinished(run.RunId, run.Outcome));
        return Task.CompletedTask;
    }

    /// <summary>
    /// The agent name an activity log is kept under. A subagent's or worker's comes from its
    /// source, so its progress lands in the same log its lifecycle events open.
    /// </summary>
    private static string? LogAgentName(AgentReply reply) =>
        ChatReducer.LogAgentName(reply.Source, reply.AgentName);

    public Task DisplayErrorAsync(string message, CancellationToken cancellationToken = default)
    {
        chatState.Apply(new ErrorReported(message));
        return Task.CompletedTask;
    }

    public Task OnAgentNameChangedAsync(string agentName, CancellationToken cancellationToken = default)
    {
        _primaryAgentName = agentName;
        chatState.Apply(new AgentInfoReceived(agentName, chatState.State.AgentVersion ?? ""));
        return Task.CompletedTask;
    }

    public Task OnMcpQuestionStatusAsync(McpQuestionStatus status, CancellationToken cancellationToken = default)
    {
        chatState.Apply(new McpQuestionStatusChanged(status));
        return Task.CompletedTask;
    }

    public Task OnMcpUrlPromptStatusAsync(McpUrlPromptStatus status, CancellationToken cancellationToken = default)
    {
        chatState.Apply(new McpUrlPromptStatusChanged(status));
        return Task.CompletedTask;
    }

    private static readonly System.Text.Json.JsonSerializerOptions PromptJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>The link card's data, or null when the reply's structured data can't be read.</summary>
    internal static McpUrlPrompt? TryParseUrlPrompt(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<McpUrlPrompt>(json, PromptJson);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public Task OnMcpSignInStatusAsync(McpSignInStatus status, CancellationToken cancellationToken = default)
    {
        signIns?.Apply(status);
        return Task.CompletedTask;
    }

    internal MessageCategory CategorizeReply(AgentReply reply)
    {
        // Newer agents say where a reply came from (rules shared with reloaded history); older
        // ones leave it to the heuristics below.
        if (ReplyCategories.FromSource(reply.Source, reply.SessionId, reply.IsFinal) is { } category)
            return category;

        // Both "subagent-" and "worker-" prefixed AgentNames represent spawned activity
        // the primary agent is supervising — workers are a lean rung of the same family.
        // Worker tool-call progress (via ToolProgressNotifier with AgentName=worker-{runId})
        // would otherwise fall through to the A2A branch since "worker-foo" != primary name.
        if (reply.AgentName?.StartsWith("subagent-", StringComparison.OrdinalIgnoreCase) == true
            || reply.AgentName?.StartsWith("worker-", StringComparison.OrdinalIgnoreCase) == true)
            return MessageCategory.SubagentActivity;

        // Inbound A2A notifications use a dedicated session ID regardless of IsFinal
        if (ReplyCategories.IsA2AInbound(reply.SessionId))
            return MessageCategory.A2AActivity;

        if (reply.IsFinal)
            return MessageCategory.PrimaryFinal;

        // Non-final with an agent name: A2A only if we know the primary agent name AND
        // the reply is from a different agent. Before the first final reply arrives we
        // haven't learned the primary name yet — default to PrimaryProgress in that case
        // rather than mislabelling the primary agent's own tool progress as A2A.
        if (_primaryAgentName is not null &&
            !string.IsNullOrEmpty(reply.AgentName) &&
            !string.Equals(reply.AgentName, _primaryAgentName, StringComparison.OrdinalIgnoreCase))
            return MessageCategory.A2AActivity;

        return MessageCategory.PrimaryProgress;
    }
}
