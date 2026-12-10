using AGUI.Abstractions;

namespace RockBot.UserProxy.AgUi;

/// <summary>
/// The proxy's <see cref="IUserFrontend"/>. A run's own traffic is correlated, so it reaches the
/// run's stream without passing through here. What does arrive here is everything nobody is
/// waiting for: subagent results, schedule output, status changes, the late reply of a run
/// that timed out. AG-UI has no place for it in a run, so it goes to the notify stream
/// (<c>GET /agui/notify</c>): each callback is mapped to AG-UI events and published to the threads
/// it concerns.
/// </summary>
/// <remarks>
/// Called on the bus's message-handling thread, and not awaited, so every method finishes
/// synchronously, does no I/O and never throws. <see cref="NotifyHub"/> only queues.
/// </remarks>
internal sealed class AgUiUserFrontend(NotifyHub hub, McpQuestionRegistry questions, ILogger<AgUiUserFrontend> logger) : IUserFrontend
{
    // ── Replies: routed by session ───────────────────────────────────────────

    public Task DisplayReplyAsync(AgentReply reply, CancellationToken cancellationToken = default) =>
        Publish(nameof(DisplayReplyAsync), () =>
        {
            // An MCP question's form. The bridge broadcasts it, so it arrives here even while a
            // run is open on its thread; the registry puts it in that run or on the notify stream.
            if (McpQuestionInterrupts.IsForm(reply))
            {
                questions.OnForm(reply);
                return;
            }

            // An MCP server's link for the user (#872): in the thread's open run, if there is one.
            if (string.Equals(reply.ContentType, McpUrlPrompt.ContentType, StringComparison.OrdinalIgnoreCase))
            {
                questions.OnUrlPrompt(reply);
                return;
            }

            // The reply to a form answer goes to the run that resumed the question, if one is
            // waiting for it, and only otherwise to the notify stream: never both.
            if (questions.TryRouteFollowUp(reply))
                return;

            hub.PublishToSession(reply.SessionId, m => NotifyEvents.Reply(m, reply));
        });

    public Task DisplayStatusAsync(AgentReply reply, CancellationToken cancellationToken = default) =>
        Publish(nameof(DisplayStatusAsync), () => hub.PublishToSession(reply.SessionId, m => NotifyEvents.Status(m, reply)));

    /// <summary>
    /// The rule <see cref="NotifyHub.PublishToSession"/> routes by: a thread sees its own replies
    /// and those of the broadcast sessions.
    /// </summary>
    public bool ShowsReplyIn(string sessionId, AgentReply reply) =>
        SessionRouting.IsBroadcastSession(reply.SessionId) || SessionRouting.IsSessionsReply(sessionId, reply.SessionId);

    public Task OnMcpQuestionStatusAsync(McpQuestionStatus status, CancellationToken cancellationToken = default) =>
        Publish(nameof(OnMcpQuestionStatusAsync), () =>
        {
            // Every client that shows the form has to close or reopen it, so the status is always
            // on the notify stream; a run that resumed the question hears of it as well.
            questions.OnStatus(status);
            hub.PublishToSession(status.SessionId, m => [NotifyEvents.McpQuestionStatus(m, status)]);
        });

    /// <summary>A link's step is done (#872): every client that shows the card closes it.</summary>
    public Task OnMcpUrlPromptStatusAsync(McpUrlPromptStatus status, CancellationToken cancellationToken = default) =>
        Publish(nameof(OnMcpUrlPromptStatusAsync),
            () => hub.PublishToSession(status.SessionId, m => [NotifyEvents.McpUrlStatus(m, status)]));

    // ── Structured events: they carry the raw thread id ──────────────────────

    public Task OnSubagentStartedAsync(SubagentStarted started, CancellationToken cancellationToken = default) =>
        ToThread(nameof(OnSubagentStartedAsync), started.ThreadId, m => [m.SubagentStarted(started)]);

    public Task OnSubagentFinishedAsync(SubagentFinished finished, CancellationToken cancellationToken = default) =>
        ToThread(nameof(OnSubagentFinishedAsync), finished.ThreadId, m => NotifyEvents.SubagentFinished(m, finished));

    /// <summary>
    /// A wisp started (#947): <c>CUSTOM rockbot.wisp.started</c>, so a client can show which batch
    /// it is in and who started it. Its steps arrive as tool calls and its plan as state.
    /// </summary>
    public Task OnWispStartedAsync(WispStarted started, CancellationToken cancellationToken = default) =>
        ToThread(nameof(OnWispStartedAsync), started.ThreadId, m => [m.WispStarted(started)]);

    /// <summary>
    /// A wisp finished (#947): how it ended as <c>CUSTOM rockbot.wisp.finished</c>, then its plan
    /// (its step list) dropped from the thread's state, or the state would grow for as long as the
    /// proxy runs. A wisp that ran for under a second sends only this, with no start before it.
    /// </summary>
    public Task OnWispFinishedAsync(WispFinished finished, CancellationToken cancellationToken = default) =>
        ToThread(nameof(OnWispFinishedAsync), finished.ThreadId, m => NotifyEvents.WispFinished(m, finished));

    public Task OnPlanSnapshotAsync(PlanSnapshot snapshot, CancellationToken cancellationToken = default) =>
        ToThread(nameof(OnPlanSnapshotAsync), snapshot.ThreadId, m => [m.PlanSnapshot(snapshot)]);

    public Task OnPlanDeltaAsync(PlanDelta delta, CancellationToken cancellationToken = default) =>
        ToThread(nameof(OnPlanDeltaAsync), delta.ThreadId, m => [m.PlanDelta(delta)]);

    // Run events for a turn this proxy stopped waiting for (its run ended with rockbot.reply_pending).

    public Task OnRunStartedAsync(RunStarted run, CancellationToken cancellationToken = default) =>
        ToThread(nameof(OnRunStartedAsync), run.ThreadId, m => [NotifyEvents.RunStarted(m, run)]);

    public Task OnRunHeartbeatAsync(RunHeartbeat heartbeat, CancellationToken cancellationToken = default) =>
        ToThread(nameof(OnRunHeartbeatAsync), heartbeat.ThreadId, m => [NotifyEvents.RunHeartbeat(m, heartbeat)]);

    public Task OnRunFinishedAsync(RunFinished run, CancellationToken cancellationToken = default) =>
        ToThread(nameof(OnRunFinishedAsync), run.ThreadId, m => [NotifyEvents.RunFinished(m, run)]);

    // ── No session: every thread ─────────────────────────────────────────────

    public Task DisplayErrorAsync(string message, CancellationToken cancellationToken = default) =>
        ToAll(nameof(DisplayErrorAsync), m => [NotifyEvents.Error(m, message)]);

    public Task OnAgentNameChangedAsync(string agentName, CancellationToken cancellationToken = default) =>
        ToAll(nameof(OnAgentNameChangedAsync), m => [NotifyEvents.AgentName(m, agentName)]);

    public Task OnMcpSignInStatusAsync(McpSignInStatus status, CancellationToken cancellationToken = default) =>
        ToAll(nameof(OnMcpSignInStatusAsync), m => [NotifyEvents.McpSignInStatus(m, status)]);

    /// <summary>
    /// A pending approval (#871) goes to its conversation's threads; one from a scheduled, patrol
    /// or A2A run has no conversation, so every thread hears of it.
    /// </summary>
    public Task OnPendingActionAsync(PendingActionNotice notice, CancellationToken cancellationToken = default) =>
        // A notice that answers one thread's decision ("unavailable", or a refused edit) goes to that thread only.
        notice is { AnswersSession: { Length: > 0 } answers }
            ? Publish(nameof(OnPendingActionAsync), () => hub.PublishToSession(answers, m => [NotifyEvents.PendingAction(m, notice)]))
        : notice.SessionId is { Length: > 0 } sessionId
            ? Publish(nameof(OnPendingActionAsync), () => hub.PublishToSession(sessionId, m => [NotifyEvents.PendingAction(m, notice)]))
            : ToAll(nameof(OnPendingActionAsync), m => [NotifyEvents.PendingAction(m, notice)]);

    public Task OnActiveWorkSnapshotAsync(ActiveStatusResponse snapshot, CancellationToken cancellationToken = default) =>
        ToAll(nameof(OnActiveWorkSnapshotAsync), m => [NotifyEvents.ActiveWork(m, snapshot)]);

    private Task ToThread(string what, string? threadId, Func<TurnEventMapper, IEnumerable<BaseEvent>> map) =>
        Publish(what, () => hub.PublishToThread(threadId, map));

    private Task ToAll(string what, Func<TurnEventMapper, IEnumerable<BaseEvent>> map) =>
        Publish(what, () => hub.PublishToAll(map));

    private Task Publish(string what, Action publish)
    {
        try
        {
            publish();
        }
        catch (Exception ex)
        {
            // The proxy service doesn't observe most of these calls; a throw would be lost or,
            // worse, fail the message that carried the event.
            logger.LogWarning(ex, "Failed to put {What} on the notify stream", what);
        }
        return Task.CompletedTask;
    }
}
