using System.Collections.Immutable;

namespace RockBot.UserProxy.ChatState;

public enum MessageCategory
{
    UserInput,
    PrimaryFinal,
    PrimaryProgress,
    SubagentActivity,
    A2AActivity,
    ScheduledSystem,
    ScheduledUser,
    Error,
    SavedReference,

    /// <summary>A handed-back MCP question, rendered as a form the user answers.</summary>
    McpQuestion,

    /// <summary>A tool call waiting for the user's approval (#871), rendered as an Approve/Reject card.</summary>
    PendingAction,

    /// <summary>An MCP server's link for the user to finish a step in their browser (#872), rendered as an Open card.</summary>
    McpUrlPrompt,

    /// <summary>A wisp's run (#933): its steps as tool-call cards, opened and closed by its lifecycle events.</summary>
    WispActivity,
}

public enum FeedbackState { None, ThumbsUp, ThumbsDown }

public sealed record ActivityLogEntry(string Content, DateTime Timestamp)
{
    /// <summary>
    /// The structured tool call this entry shows, when it is one. Its started, finished and
    /// failed reports share the entry, which always holds the latest of them.
    /// </summary>
    public ToolCallInfo? ToolCall { get; init; }
}

public sealed record ActiveStatusIndicator(MessageCategory Category, string? AgentName, string LatestContent)
{
    /// <summary>The open activity log this indicator stands for.</summary>
    public string? MessageId { get; init; }
}

/// <summary>
/// A run's plan as the agent last reported it.
/// </summary>
/// <param name="Key">The key it is stored under in <see cref="ChatViewState.Plans"/>.</param>
/// <param name="Source">Whose list it is: the primary turn, or a subagent (with its run id).</param>
/// <param name="RunId">The primary turn it belongs to, when it belongs to one.</param>
public sealed record PlanView(
    string Key,
    ReplySource Source,
    string? RunId,
    ImmutableList<PlanItem> Items,
    DateTime UpdatedAt)
{
    public int CompletedCount => Items.Count(i => i.Status == PlanItemStatus.Completed);

    /// <summary>The item being worked on, else the first one not done yet.</summary>
    public PlanItem? CurrentItem =>
        Items.FirstOrDefault(i => i.Status == PlanItemStatus.InProgress)
        ?? Items.FirstOrDefault(i => i.Status != PlanItemStatus.Completed);
}

/// <summary>Statuses a <see cref="PlanItem"/> reports.</summary>
public static class PlanItemStatus
{
    public const string Pending = "pending";
    public const string InProgress = "in_progress";
    public const string Completed = "completed";

    /// <summary>
    /// The <see cref="ChatViewState.Plans"/> key for a source: <c>primary</c>, or the subagent's,
    /// worker's or wisp's (#933) run id.
    /// </summary>
    public static string KeyFor(ReplySource source) =>
        source.Kind is ReplySourceKind.Subagent or ReplySourceKind.Worker or ReplySourceKind.Wisp && !string.IsNullOrEmpty(source.RunId)
            ? source.RunId!
            : ReplySourceKind.Primary;
}

/// <summary>A turn the agent is working on.</summary>
/// <param name="TurnId">
/// The id the front end gave the turn, or <see cref="ChatViewState.ReconciledTurnId"/> for one it
/// learned about from the agent's active status.
/// </param>
public sealed record TurnState(string TurnId, DateTime StartedAt);

/// <summary>
/// A chat as a front end shows it. Immutable: <see cref="ChatReducer"/> produces a new state for
/// each event, so a reader can render from one snapshot without locking.
/// </summary>
public sealed record ChatViewState
{
    public static ChatViewState Empty { get; } = new();

    /// <summary>
    /// How long a form answer counts as busy without its reply: long enough for the resumed call
    /// and a model turn, short enough that a lost reply can't disable the input for good.
    /// </summary>
    public static readonly TimeSpan FormWaitLimit = TimeSpan.FromMinutes(15);

    /// <summary>The <see cref="TurnState.TurnId"/> of a turn adopted from the agent's active status.</summary>
    public const string ReconciledTurnId = "agent-reported";

    public string? AgentName { get; init; }
    public string? AgentVersion { get; init; }

    /// <summary>The transcript, in order, each message keyed by <see cref="ChatMessage.MessageId"/>.</summary>
    public ImmutableList<ChatMessage> Messages { get; init; } = [];

    /// <summary>
    /// Activity logs still receiving entries: source key (category + agent name) to message id.
    /// Several sources can be open at once (the primary agent and a subagent, say).
    /// </summary>
    public ImmutableDictionary<string, string> OpenActivityLogs { get; init; } =
        ImmutableDictionary<string, string>.Empty;

    /// <summary>The turn the agent is working on, if any.</summary>
    public TurnState? CurrentTurn { get; init; }

    public string? ThinkingMessage { get; init; }

    /// <summary>
    /// The plans the agent reported, keyed by source: <c>primary</c> for the user's
    /// turn, or a subagent's run id (<see cref="PlanItemStatus.KeyFor"/>).
    /// </summary>
    public ImmutableDictionary<string, PlanView> Plans { get; init; } =
        ImmutableDictionary.Create<string, PlanView>(StringComparer.Ordinal);

    /// <summary>
    /// Agent names (<c>subagent-{id}</c>, <c>worker-{id}</c>) of the most recent subagent and worker
    /// runs that finished, so a report trailing a run's end doesn't reopen its log.
    /// </summary>
    public ImmutableHashSet<string> FinishedRuns { get; init; } = ImmutableHashSet.Create<string>(StringComparer.Ordinal);

    /// <summary>
    /// What is known of each wisp this view has seen run (#933), by wisp id: its batch, what started
    /// it and, once it ended, how. Its steps are in its activity log; its step list in <see cref="Plans"/>.
    /// </summary>
    public ImmutableDictionary<string, WispRunView> Wisps { get; init; } =
        ImmutableDictionary.Create<string, WispRunView>(StringComparer.Ordinal);

    /// <summary>
    /// Form answers sent and still waiting for the agent's follow-up reply, by question id, with
    /// when they were sent. Kept apart from <see cref="CurrentTurn"/>: a form can be answered
    /// while the turn that showed it is still running, and that turn's final reply must not end
    /// the wait for the follow-up.
    /// </summary>
    public ImmutableDictionary<string, DateTime> FormWaits { get; init; } =
        ImmutableDictionary.Create<string, DateTime>(StringComparer.Ordinal);

    /// <summary>True while a turn is running, or a form answer is waiting for the agent's follow-up.</summary>
    public bool IsBusy(DateTime utcNow) =>
        CurrentTurn is not null || FormWaits.Values.Any(sent => utcNow - sent < FormWaitLimit);

    /// <summary>True if <paramref name="messageId"/> is an activity log still receiving entries.</summary>
    public bool IsActivityLogOpen(string messageId) => OpenActivityLogs.ContainsValue(messageId);

    /// <summary>True if any activity log in the transcript is still receiving entries.</summary>
    public bool HasOpenActivityLog =>
        Messages.Any(m => m.IsActivityLog && IsActivityLogOpen(m.MessageId));

    /// <summary>
    /// Running subagent, inbound A2A and background-task indicators for the header, in transcript
    /// order: one per open activity log. Agent-busy state is separate: see <see cref="IsBusy"/>.
    /// </summary>
    public IReadOnlyList<ActiveStatusIndicator> ActiveStatusIndicators =>
        Messages
            .Where(m => m.IsActivityLog
                        && m.Category is MessageCategory.SubagentActivity or MessageCategory.A2AActivity
                            or MessageCategory.ScheduledSystem or MessageCategory.ScheduledUser or MessageCategory.WispActivity
                        && IsActivityLogOpen(m.MessageId))
            .Select(m => new ActiveStatusIndicator(m.Category, m.AgentName, m.Content) { MessageId = m.MessageId })
            .ToList();

    /// <summary>The most recent saved reference, which the next user message carries as context.</summary>
    public ChatMessage? ActiveSavedReference =>
        Messages.LastOrDefault(m => m.Category == MessageCategory.SavedReference);

    public ChatMessage? FindMessage(string messageId) =>
        Messages.FirstOrDefault(m => m.MessageId == messageId);

    public ChatMessage? FindQuestion(string questionId) =>
        Messages.FirstOrDefault(m => m.Question?.QuestionId == questionId);

    /// <summary>
    /// The newest link card for <paramref name="elicitationId"/> (#872) from <paramref name="server"/>
    /// (any server when null), if one is shown. Ids are the server's, so two servers can share one,
    /// and a server can reuse one once its earlier step is done.
    /// </summary>
    public ChatMessage? FindUrlPrompt(string elicitationId, string? server = null) =>
        Messages.LastOrDefault(m => m.UrlPrompt is { } prompt
                                    && prompt.ElicitationId == elicitationId
                                    && (server is null || string.Equals(prompt.Server, server, StringComparison.Ordinal)));

    /// <summary>The approval card for <paramref name="actionId"/> (#871), if one is shown.</summary>
    public ChatMessage? FindApproval(string actionId) =>
        Messages.FirstOrDefault(m => m.PendingAction?.ActionId == actionId);

    /// <summary>Approval cards still waiting for the user's decision, oldest first.</summary>
    public IReadOnlyList<ChatMessage> OpenApprovals(DateTimeOffset now) =>
        Messages.Where(m => m.IsApprovalOpen(now)).ToList();
}

public sealed record ChatMessage
{
    public string MessageId { get; init; } = ChatIds.New();
    public required string Content { get; init; }
    public required bool IsFromUser { get; init; }
    public required DateTime Timestamp { get; init; }
    public string? AgentName { get; init; }

    /// <summary>
    /// The agent name of the run that produced this reply, as its activity log is kept under:
    /// <c>subagent-{runId}</c> or <c>worker-{runId}</c> for a subagent's or worker's result, from the
    /// reply's source. Null when the source names no such run; <see cref="AgentName"/> then stands in.
    /// Pairs a result with its run's log (<see cref="ActivityDigest"/>).
    /// </summary>
    public string? RunAgentName { get; init; }

    /// <summary>
    /// For the reply that ended one of the user's turns: when that turn started. It answers the
    /// user's message, not anything (a subagent's result, say) that arrived while the turn ran.
    /// </summary>
    public DateTime? TurnStartedAt { get; init; }

    public string? UserId { get; init; }
    public string? SessionId { get; init; }
    public string? ContentType { get; init; }

    /// <summary>
    /// Where the work behind this reply started, when the agent said. A front end that draws the
    /// origin anchor when it renders (in the viewer's zone, with an up-to-date "ago") reads it from
    /// here; one that puts the anchor in <see cref="Content"/> can ignore it.
    /// </summary>
    public ReplyOrigin? Origin { get; init; }

    /// <summary>
    /// Out-of-band attachments (images, etc.) carried on a final agent reply. Rendered natively
    /// (outside the markdown sanitizer) as &lt;img&gt; for image MIME types or a download link
    /// otherwise. Null for text-only replies.
    /// </summary>
    public IReadOnlyList<AgentAttachment>? Attachments { get; init; }

    public bool IsError { get; init; }

    /// <summary>
    /// True for progress/interim messages (IsFinal=false) — subagent status updates,
    /// A2A working state, and raw completion previews before primary synthesis.
    /// Rendered with a muted style to distinguish from final primary-agent replies.
    /// </summary>
    public bool IsInterim { get; init; }

    /// <summary>Visibility category used by the UI to determine default collapse state and styling.</summary>
    public MessageCategory Category { get; init; } = MessageCategory.PrimaryFinal;

    /// <summary>True for the grouped WIP activity log bubble that accumulates progress entries.</summary>
    public bool IsActivityLog { get; init; }

    /// <summary>Accumulated progress entries for activity-log bubbles.</summary>
    public ImmutableList<ActivityLogEntry> ActivityLogEntries { get; init; } = [];

    /// <summary>Expanded/collapsed state for the UI toggle.</summary>
    public bool IsExpanded { get; init; } = true;

    public FeedbackState Feedback { get; init; } = FeedbackState.None;

    /// <summary>ID of the saved response this message represents, if Category == SavedReference.</summary>
    public string? SavedResponseId { get; init; }

    /// <summary>Label of the saved response, shown as a badge.</summary>
    public string? SavedResponseLabel { get; init; }

    /// <summary>
    /// The handed-back MCP question this bubble shows as a form, if Category == McpQuestion.
    /// Null when the form couldn't be read; the bubble then shows <see cref="Content"/>.
    /// </summary>
    public McpQuestionForm? Question { get; init; }

    /// <summary>The question's last reported <see cref="McpQuestionState"/>; null while it's open.</summary>
    public string? QuestionState { get; init; }

    /// <summary>Why the question is in <see cref="QuestionState"/>, when the bridge said.</summary>
    public string? QuestionReason { get; init; }

    /// <summary>Who settled the question (<c>user</c> or <c>agent</c>), when it was answered or declined.</summary>
    public string? QuestionAnsweredBy { get; init; }

    /// <summary>True between sending the form's answer and hearing back.</summary>
    public bool IsSubmitting { get; init; }

    /// <summary>True while the question can still be answered: not settled and not past its expiry.</summary>
    public bool IsQuestionOpen(DateTimeOffset now) =>
        Question is not null && !McpQuestionState.IsClosed(QuestionState) && now < Question.ExpiresAt;

    /// <summary>
    /// The pending action this bubble shows as an approval card, if Category == PendingAction (#871):
    /// the latest notice the agent sent for it.
    /// </summary>
    public PendingActionNotice? PendingAction { get; init; }

    /// <summary>
    /// The MCP server's link this bubble shows as an Open card, if Category == McpUrlPrompt (#872).
    /// Null when the prompt couldn't be read; the bubble then shows <see cref="Content"/>.
    /// </summary>
    public McpUrlPrompt? UrlPrompt { get; init; }

    /// <summary>True once the server reported the link's step done.</summary>
    public bool UrlPromptCompleted { get; init; }

    /// <summary>True while the link card still offers its link: not done and not past its expiry.</summary>
    public bool IsUrlPromptOpen(DateTimeOffset now) =>
        UrlPrompt is { } prompt && !UrlPromptCompleted && prompt.IsOpenAt(now);

    /// <summary>Why the last decision couldn't be sent, if it couldn't.</summary>
    public string? ApprovalError { get; init; }

    /// <summary>True while the approval can still be decided: pending and not past its expiry.</summary>
    public bool IsApprovalOpen(DateTimeOffset now) =>
        PendingAction is { State: PendingActionState.Pending } action && now < action.ExpiresAt;
}
