using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RockBot.Agent.McpBridge;
using RockBot.Host;
using RockBot.UserProxy;

namespace RockBot.Agent.ActionGate;

/// <summary>
/// A tool call the consequential-action gate held for the user's approval (#871), with the exact
/// arguments an approval replays. Kept in <see cref="PendingActionStore"/>.
/// </summary>
internal sealed class PendingAction : ILedgerEntry<PendingAction>
{
    public string Id { get; set; } = "";
    public string ToolName { get; set; } = "";
    public string EffectiveToolName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Target { get; set; } = "";

    /// <summary>
    /// The exact JSON arguments an approval runs. Changed only by an approval with edits (#879),
    /// in the same step that claims the action; the queued arguments are then kept in
    /// <see cref="OriginalArgumentsJson"/>.
    /// </summary>
    public string ArgumentsJson { get; set; } = "{}";

    /// <summary>The arguments as queued, when the user edited them before approving (#879); else null.</summary>
    public string? OriginalArgumentsJson { get; set; }

    /// <summary>Who edited the arguments before approving (#879).</summary>
    public string? EditedBy { get; set; }

    /// <summary>What the edit changed, on one line (<see cref="PendingActionEditing.Diff"/>).</summary>
    public string? EditSummary { get; set; }

    /// <summary>Deterministic one-line summary of the call (<see cref="PendingActionSummary.Build"/>).</summary>
    public string Summary { get; set; } = "";

    /// <summary><see cref="ActionGateScope.LogName"/> of the run's origin.</summary>
    public string Origin { get; set; } = "unknown";

    /// <summary><see cref="CompletionEvalTriggers.LogName(UserRequestKind)"/> of the originating message, for user-turn origins.</summary>
    public string? UserAskedFor { get; set; }

    /// <summary>The user conversation the call came from; null for scheduled, patrol, A2A and background runs.</summary>
    public string? SessionId { get; set; }

    /// <summary>The session id of the run that made the call.</summary>
    public string? RunSessionId { get; set; }

    /// <summary><c>not-asked</c> or <c>rule</c>.</summary>
    public string Reason { get; set; } = "not-asked";

    public string? RuleId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>One of <see cref="PendingActionState"/>.</summary>
    public string State { get; set; } = PendingActionState.Pending;

    public string? DecidedBy { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }

    /// <summary>The session the decision came from.</summary>
    public string? DecidedInSession { get; set; }

    /// <summary>The user's reason for a rejection, or why an approved call failed.</summary>
    public string? Message { get; set; }

    public string? ResultPreview { get; set; }
    public DateTimeOffset? SettledAt { get; set; }

    string ILedgerEntry<PendingAction>.Key => Id;
    bool ILedgerEntry<PendingAction>.IsSettled => PendingActionState.IsSettled(State);
    DateTimeOffset? ILedgerEntry<PendingAction>.ResolvedAt => SettledAt;

    public PendingAction Clone() => (PendingAction)MemberwiseClone();

    /// <summary>Where the approved call's result is relayed: its own conversation, else the one it was decided in.</summary>
    public string? RelaySessionId => SessionId ?? DecidedInSession;

    /// <summary>The notice frontends show for this action.</summary>
    public PendingActionNotice ToNotice(string? stateOverride = null, string? message = null) => new()
    {
        ActionId = Id,
        State = stateOverride ?? State,
        ToolName = DisplayName,
        Target = Target,
        Summary = Summary,
        Arguments = PendingActionSummary.Truncate(ArgumentsJson, PendingActionSummary.NoticeArgumentsMaxChars),
        Reason = Reason,
        RuleId = RuleId,
        Origin = Origin,
        SessionId = SessionId,
        CreatedAt = CreatedAt,
        ExpiresAt = ExpiresAt,
        DecidedBy = DecidedBy,
        Message = message ?? Message,
        ResultPreview = ResultPreview,
        EditSummary = EditSummary,
    };
}

/// <summary>The deterministic human summary of a queued call (#871); the model never writes it.</summary>
internal static class PendingActionSummary
{
    internal const int SummaryMaxChars = 300;
    internal const int NoticeArgumentsMaxChars = 4000;
    private const int ValueMaxChars = 120;

    /// <summary>
    /// "<c>create_event on calendar: title=Lunch, start=2026-11-29T12:00</c>". For the generic proxy
    /// the downstream tool's own arguments are listed, not the proxy's envelope.
    /// </summary>
    public static string Build(string effectiveToolName, string target, string argumentsJson)
    {
        var builder = new StringBuilder(effectiveToolName).Append(" on ").Append(target);
        var pairs = FlattenArguments(argumentsJson);
        if (pairs.Count > 0)
            builder.Append(": ").Append(string.Join(", ", pairs.Select(p => $"{p.Key}={p.Value}")));
        return Truncate(builder.ToString(), SummaryMaxChars);
    }

    /// <summary>
    /// The call's shape with no values (#880): "<c>create_event on calendar (title, start)</c>". For
    /// the audit, which never records what the arguments were, only which ones the call set.
    /// </summary>
    public static string BuildShape(string effectiveToolName, string target, string argumentsJson)
    {
        var where = target == ConsequentialActions.AutomationTarget ? "scheduled tasks" : target;
        var builder = new StringBuilder(effectiveToolName).Append(" on ").Append(where);
        var names = FlattenArguments(argumentsJson).Select(p => p.Key).ToList();
        if (names.Count > 0)
            builder.Append(" (").Append(string.Join(", ", names)).Append(')');
        return Truncate(builder.ToString(), SummaryMaxChars);
    }

    private static List<KeyValuePair<string, string>> FlattenArguments(string argumentsJson)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return pairs;

            // mcp_invoke_tool: {"server_name":…,"tool_name":…,"arguments":{…}} — show the inner
            // arguments, since the envelope's server and tool are already in the summary. Only for
            // that envelope: any other tool's "arguments" is just one of its arguments, and the
            // card must not hide the rest (a mail's recipient, say).
            var isProxyEnvelope = TryGet(root, "tool_name", out _) || TryGet(root, "toolName", out _);
            if (isProxyEnvelope && TryGet(root, "arguments", out var inner))
            {
                if (inner.ValueKind == JsonValueKind.String && inner.GetString() is { } text)
                {
                    try
                    {
                        using var parsed = JsonDocument.Parse(text);
                        if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                            return Pairs(parsed.RootElement);
                    }
                    catch (JsonException) { /* not JSON: fall through */ }
                }
                else if (inner.ValueKind == JsonValueKind.Object)
                    return Pairs(inner);
            }

            return Pairs(root);
        }
        catch (JsonException)
        {
            return pairs;
        }
    }

    private static List<KeyValuePair<string, string>> Pairs(JsonElement obj) =>
        obj.EnumerateObject()
            .Select(p => new KeyValuePair<string, string>(p.Name, Truncate(OneLine(Value(p.Value)), ValueMaxChars)))
            .ToList();

    private static bool TryGet(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string Value(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        _ => value.GetRawText(),
    };

    private static string OneLine(string text) => text.Replace("\r", " ").Replace("\n", " ").Trim();

    public static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}

/// <summary>An approval's edit (#879): the full arguments to run, and what changed, on one line.</summary>
internal sealed record PendingActionEdit(string ArgumentsJson, string Summary);

/// <summary>How a decision on a pending action went.</summary>
internal enum PendingActionClaim
{
    /// <summary>The action was pending and is now approved or rejected.</summary>
    Claimed,
    /// <summary>No such action.</summary>
    Unknown,
    /// <summary>Someone already decided it.</summary>
    AlreadyDecided,
    /// <summary>It had already expired (the sweep, or an earlier decision, settled it).</summary>
    Expired,
    /// <summary>It was past its expiry and this decision is what marked it expired: audit and announce it.</summary>
    ExpiredByClaim,
}

/// <summary>
/// The durable record of pending approvals (#871): <c>{BasePath}/action-gate/pending.json</c>. It
/// survives restarts, so a card stays approvable through a rollout until it expires. Settled
/// entries are purged a day after they settle.
/// </summary>
internal sealed class PendingActionStore
{
    /// <summary>File-format version.</summary>
    public const int CurrentVersion = 1;

    private readonly JsonLedger<PendingAction> _ledger;

    public PendingActionStore(string path, ILogger logger, TimeProvider? time = null)
    {
        _ledger = new JsonLedger<PendingAction>(path, "Pending-action ledger", CurrentVersion, logger, time);
    }

    public TimeProvider Time => _ledger.Time;

    /// <summary>
    /// Adds <paramref name="candidate"/>, unless the same call is still pending in the same session:
    /// then returns that one and false.
    /// </summary>
    public async Task<(PendingAction Action, bool Added)> AddOrReuseAsync(PendingAction candidate, CancellationToken ct)
    {
        var now = _ledger.Time.GetUtcNow();
        // Looked up and added in one ledger step: two identical calls racing through the gate (parallel
        // tool calls, a wisp's for_each) get one card, not two that could both be approved.
        var existing = await _ledger.AddUnlessAsync(candidate, a =>
            a.State == PendingActionState.Pending && a.ExpiresAt > now
            && string.Equals(a.SessionId ?? a.RunSessionId, candidate.SessionId ?? candidate.RunSessionId, StringComparison.Ordinal)
            && IsSameCall(a, candidate), ct);
        return existing is not null ? (existing, false) : (candidate.Clone(), true);
    }

    /// <summary>
    /// Whether two calls do the same thing. The same tool with byte-identical arguments, or (#879)
    /// the same downstream tool on the same server with equal arguments, whichever way it was
    /// called: through <c>mcp_invoke_tool</c> or the typed <c>{server}__{tool}</c> wrapper, and
    /// whatever the JSON formatting. Seen live: a model queued <c>add_task</c> through the proxy,
    /// then retried it through the wrapper, and the user got two cards for one change.
    /// </summary>
    internal static bool IsSameCall(PendingAction a, PendingAction b)
    {
        if (string.Equals(a.ToolName, b.ToolName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.ArgumentsJson, b.ArgumentsJson, StringComparison.Ordinal))
            return true;
        if (!string.Equals(a.EffectiveToolName, b.EffectiveToolName, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(a.Target, b.Target, StringComparison.OrdinalIgnoreCase))
            return false;
        return PendingActionEditing.TryGetEditable(a.ToolName, a.ArgumentsJson) is { } x
               && PendingActionEditing.TryGetEditable(b.ToolName, b.ArgumentsJson) is { } y
               && PendingActionEditing.SameArguments(x, y);
    }

    public Task<PendingAction?> GetAsync(string id, CancellationToken ct) => _ledger.GetAsync(id, ct);

    public Task<IReadOnlyList<PendingAction>> ListAsync(CancellationToken ct) => _ledger.ReadAllAsync(ct);

    /// <summary>
    /// Moves a pending action to <paramref name="newState"/> (approved or rejected) if, and only if,
    /// it is still pending and unexpired. Atomic: two decisions can't both claim it. An approval
    /// with <paramref name="edit"/> (#879) replaces the arguments in the same step, keeping the
    /// queued ones, so the call that runs is exactly the one that was approved.
    /// </summary>
    public async Task<(PendingActionClaim Outcome, PendingAction? Action)> TryClaimAsync(
        string id, string newState, string decidedBy, string? decidedInSession, string? message, CancellationToken ct,
        PendingActionEdit? edit = null)
    {
        var now = _ledger.Time.GetUtcNow();
        var outcome = PendingActionClaim.Unknown;
        await _ledger.UpdateAsync(id, a =>
        {
            if (a.State != PendingActionState.Pending)
            {
                outcome = a.State == PendingActionState.Expired ? PendingActionClaim.Expired : PendingActionClaim.AlreadyDecided;
                return;
            }
            if (a.ExpiresAt <= now)
            {
                a.State = PendingActionState.Expired;
                a.SettledAt = now;
                outcome = PendingActionClaim.ExpiredByClaim;
                return;
            }
            a.State = newState;
            a.DecidedBy = decidedBy;
            a.DecidedAt = now;
            a.DecidedInSession = decidedInSession;
            a.Message = message;
            if (edit is not null && newState == PendingActionState.Approved)
            {
                a.OriginalArgumentsJson = a.ArgumentsJson;
                a.ArgumentsJson = edit.ArgumentsJson;
                a.Summary = PendingActionSummary.Build(a.EffectiveToolName, a.Target, edit.ArgumentsJson);
                a.EditedBy = decidedBy;
                a.EditSummary = edit.Summary;
            }
            if (PendingActionState.IsSettled(newState)) a.SettledAt = now;
            outcome = PendingActionClaim.Claimed;
        }, ct);
        return (outcome, await _ledger.GetAsync(id, ct));
    }

    /// <summary>Records how an approved call ended.</summary>
    public async Task<PendingAction?> CompleteAsync(string id, bool succeeded, string? resultPreview, string? message,
        CancellationToken ct)
    {
        var now = _ledger.Time.GetUtcNow();
        await _ledger.UpdateAsync(id, a =>
        {
            // Only the claim this handler holds; never rewrite an outcome something else recorded.
            if (a.State != PendingActionState.Approved) return;
            a.State = succeeded ? PendingActionState.Executed : PendingActionState.Failed;
            a.ResultPreview = resultPreview;
            if (message is not null) a.Message = message;
            a.SettledAt = now;
        }, ct);
        return await _ledger.GetAsync(id, ct);
    }

    /// <summary>Marks every pending action past its expiry as expired and returns them.</summary>
    public async Task<IReadOnlyList<PendingAction>> ExpireDueAsync(CancellationToken ct)
    {
        var now = _ledger.Time.GetUtcNow();
        var due = (await _ledger.ReadAllAsync(ct))
            .Where(a => a.State == PendingActionState.Pending && a.ExpiresAt <= now)
            .Select(a => a.Id)
            .ToList();
        var expired = new List<PendingAction>();
        foreach (var id in due)
        {
            var changed = false;
            await _ledger.UpdateAsync(id, a =>
            {
                if (a.State != PendingActionState.Pending) return;
                a.State = PendingActionState.Expired;
                a.SettledAt = now;
                changed = true;
            }, ct);
            if (changed && await _ledger.GetAsync(id, ct) is { } entry)
                expired.Add(entry);
        }
        return expired;
    }

    /// <summary>
    /// After a restart, an action left <c>approved</c> by an earlier process (decided before
    /// <paramref name="decidedBefore"/>) was claimed but its outcome was never recorded: it may or
    /// may not have run. Marked failed so the user can see it and check. One this process approved
    /// meanwhile is left to its handler.
    /// </summary>
    public async Task<IReadOnlyList<PendingAction>> FailInterruptedAsync(DateTimeOffset decidedBefore, CancellationToken ct)
    {
        var now = _ledger.Time.GetUtcNow();
        static bool Interrupted(PendingAction a, DateTimeOffset before) =>
            a.State == PendingActionState.Approved && (a.DecidedAt is null || a.DecidedAt < before);
        var ids = (await _ledger.ReadAllAsync(ct)).Where(a => Interrupted(a, decidedBefore)).Select(a => a.Id).ToList();
        var failed = new List<PendingAction>();
        foreach (var id in ids)
        {
            var changed = false;
            await _ledger.UpdateAsync(id, a =>
            {
                if (!Interrupted(a, decidedBefore)) return;
                changed = true;
                a.State = PendingActionState.Failed;
                a.Message = "The agent restarted while this approved call was running; it may or may not have completed. Check the target before approving it again.";
                a.SettledAt = now;
            }, ct);
            if (changed && await _ledger.GetAsync(id, ct) is { } entry) failed.Add(entry);
        }
        return failed;
    }
}
