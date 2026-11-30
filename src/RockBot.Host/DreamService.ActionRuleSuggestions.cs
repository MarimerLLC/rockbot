using System.Text;
using Microsoft.Extensions.Logging;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.Host;

// ── Action-rule suggestions (#880) ─────────────────────────────────────────────
//
// The approval gate (#871) audits every decision the user makes on a queued call. When the same
// change keeps getting approved, rejected, or left to expire, this pass tells the user the exact
// autonomy rule it would set and the evidence. It is deterministic (no LLM call), reads the rules
// only to skip what they already cover, and never writes one: the user adopts a suggestion by
// asking for it, so set_action_rule's direct-turn guard still decides.
internal sealed partial class DreamService
{
    /// <summary>The reply channel the suggestions go out on.</summary>
    internal const string ActionRuleSuggestionChannel = "action-rule-suggestions";

    /// <summary>
    /// The broadcast session the suggestions go to: the one the user's own scheduled tasks report
    /// in, which every chat detail level shows.
    /// </summary>
    internal const string ActionRuleSuggestionSession = WellKnownSessions.Scheduled;

    private readonly IActionRuleSource? _actionRuleSource;
    private readonly ActionRuleSuggestionStore? _actionRuleSuggestionStore;
    private readonly IMessagePublisher? _publisher;
    private readonly AgentIdentity? _agentIdentity;
    private readonly IConversationMemory? _conversationMemory;

    private bool ActionRuleSuggestionsAvailable =>
        _options.ActionRuleSuggestionsEnabled && _actionRuleSource is not null && _actionRuleSuggestionStore is not null
        && _publisher is not null && _agentIdentity is not null;

    /// <summary>
    /// The window the pass counts over: <see cref="DreamOptions.ActionRuleSuggestionWindow"/>, capped
    /// at what log retention keeps of the audit.
    /// </summary>
    internal TimeSpan ActionRuleSuggestionWindow =>
        _options.LogRetentionEnabled && _options.LogRetentionMaxFileAge > TimeSpan.Zero
                                     && _options.LogRetentionMaxFileAge < _options.ActionRuleSuggestionWindow
            ? _options.LogRetentionMaxFileAge
            : _options.ActionRuleSuggestionWindow;

    private void WarnIfRuleSuggestionWindowOutlivesTheAudit()
    {
        if (ActionRuleSuggestionsAvailable && ActionRuleSuggestionWindow < _options.ActionRuleSuggestionWindow)
            _logger.LogWarning(
                "DreamService: Dream:ActionRuleSuggestionWindow ({Window}) is longer than Dream:LogRetentionMaxFileAge ({Retention}), " +
                "which bounds the approval audit; counting decisions over {Retention} instead",
                _options.ActionRuleSuggestionWindow, _options.LogRetentionMaxFileAge, _options.LogRetentionMaxFileAge);
    }

    /// <summary>
    /// Counts the approval audit over the window, and when a pattern is new (or has changed
    /// materially since it was offered or declined), posts one message listing each suggestion.
    /// A suggestion is recorded as offered only once the message is out.
    /// </summary>
    internal async Task RunActionRuleSuggestionPassAsync(CancellationToken ct)
    {
        if (!ActionRuleSuggestionsAvailable)
            return;

        await RunPassAsync("action-rule suggestions", async () =>
        {
            var store = _actionRuleSuggestionStore!;
            var now = _clock.Now;
            var window = ActionRuleSuggestionWindow;
            var since = now - window;
            var thresholds = new ActionRuleSuggestionAnalyzer.Thresholds(
                _options.ActionRuleSuggestionMinApprovals,
                _options.ActionRuleSuggestionMinRejections,
                _options.ActionRuleSuggestionMinExpirations);

            var auditPath = Path.Combine(_profileOptions.BasePath, ActionGateAudit.RelativePath);
            var records = await ActionGateAuditReader.ReadAllAsync(auditPath, ct, _logger);
            var rules = await _actionRuleSource!.GetCurrentAsync(ct);
            var candidates = ActionRuleSuggestionAnalyzer.Analyze(records, rules, thresholds, since, window);
            var due = await store.PrepareAsync(candidates, rules, thresholds,
                _options.ActionRuleSuggestionRepeatAfter, window, now, ct);

            if (due.Count == 0)
            {
                _logger.LogDebug(
                    "DreamService: action-rule suggestions — {Records} audit line(s), {Candidates} candidate(s), none due",
                    records.Count, candidates.Count);
                return;
            }

            var content = BuildActionRuleSuggestionMessage(due, window);
            try
            {
                // The scheduled session, not scheduled-system: a suggestion is a question for the
                // person, and the default (Simple) chat view hides scheduled-system as background
                // detail. Recorded as offered once sent, so it has to be somewhere they'll see it.
                var reply = new AgentReply
                {
                    Source = ReplySource.Scheduled,
                    Content = content,
                    SessionId = ActionRuleSuggestionSession,
                    AgentName = _agentIdentity!.Name,
                    IsFinal = true,
                    Origin = new ReplyOrigin(
                        Channel: ActionRuleSuggestionChannel,
                        PromptSummary: $"autonomy rule suggestions ({due.Count})",
                        StartedAt: now,
                        SessionId: ActionRuleSuggestionSession),
                };

                // #809: stored in its broadcast session so a client's reloaded history still has it.
                reply = await _conversationMemory.RecordBroadcastReplyAsync(reply, _logger, ct);
                await _publisher!.PublishAsync(
                    $"{UserProxyTopics.UserResponse}.{_agentIdentity.Name}",
                    reply.ToEnvelope<AgentReply>(source: _agentIdentity.Name),
                    ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Nothing is recorded as offered, so the next cycle tries again.
                _logger.LogWarning(ex, "DreamService: could not publish {Count} action-rule suggestion(s)", due.Count);
                return;
            }

            await store.MarkOfferedAsync(due, now, ct);
            _logger.LogInformation(
                "DreamService: action-rule suggestions — offered {Due} of {Candidates} candidate(s) from {Records} audit line(s): {Ids}",
                due.Count, candidates.Count, records.Count, string.Join(", ", due.Select(c => c.Id)));
        });
    }

    /// <summary>The message the user sees. Says plainly that nothing was changed.</summary>
    internal static string BuildActionRuleSuggestionMessage(
        IReadOnlyList<ActionRuleSuggestionAnalyzer.Candidate> due, TimeSpan window)
    {
        var sb = new StringBuilder();
        sb.AppendLine(due.Count == 1
            ? "**An autonomy rule you might want** — nothing has been changed."
            : $"**{due.Count} autonomy rules you might want** — nothing has been changed.");
        sb.AppendLine();
        foreach (var c in due)
        {
            sb.AppendLine($"- {c.Summary}");
            sb.AppendLine($"  Say so and I'll set: {SetActionRuleDisplay(c)}");
            var recent = ActionRuleSuggestionAnalyzer.RecentEvidence(c);
            if (recent.Count > 0)
                sb.AppendLine($"  Latest: {string.Join("; ", recent)}");
            sb.AppendLine($"  (suggestion `{c.Id}`)");
        }
        sb.AppendLine();
        sb.Append("Or tell me no and I won't ask again unless this changes.");
        return sb.ToString();
    }

    private static string SetActionRuleDisplay(ActionRuleSuggestionAnalyzer.Candidate c)
    {
        var criteria = new List<string> { $"tool={c.Tool}" };
        if (c.Server is not null) criteria.Add($"server={c.Server}");
        criteria.Add($"origins={c.Origin}");
        return $"{string.Join(" ", criteria)} → {ActionAutonomyLevels.Name(c.Level)}";
    }
}
