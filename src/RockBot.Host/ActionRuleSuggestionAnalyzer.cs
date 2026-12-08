using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace RockBot.Host;

/// <summary>Why the dream suggests a rule (#880).</summary>
public enum ActionRuleSuggestionKind
{
    /// <summary>The user keeps approving the same change: let it run with less asking.</summary>
    Loosen,
    /// <summary>The user keeps rejecting the same change: refuse it outright.</summary>
    Tighten,
    /// <summary>Unattended runs keep queuing a change nobody decides, and it expires: refuse it from that origin.</summary>
    ExpiryNoise,
}

/// <summary>
/// Turns the pending-action audit into rule suggestions (#880). Deterministic and pure: it counts
/// final outcomes per (tool, target, origin) and proposes the one rule it would set. It never
/// writes a rule; the user adopts a suggestion by asking for it, through <see cref="ActionRuleTools"/>.
/// </summary>
internal static class ActionRuleSuggestionAnalyzer
{
    /// <summary>How many decisions of one kind make a pattern.</summary>
    internal sealed record Thresholds(int MinApprovals = 5, int MinRejections = 3, int MinExpirations = 3)
    {
        /// <summary>The count a suggestion of <paramref name="kind"/> needs.</summary>
        public int For(ActionRuleSuggestionKind kind) => Math.Max(1, kind switch
        {
            ActionRuleSuggestionKind.Loosen => MinApprovals,
            ActionRuleSuggestionKind.Tighten => MinRejections,
            _ => MinExpirations,
        });
    }

    /// <summary>One action's final outcome.</summary>
    internal enum Outcome { Approved, Rejected, Expired }

    /// <summary>One decided action, for the evidence.</summary>
    /// <param name="Edited">The user corrected (or tried to correct) the arguments before deciding (#879).</param>
    internal sealed record Decision(DateTimeOffset At, Outcome Outcome, string? Summary, string? SessionId, bool Edited = false);

    /// <summary>A rule the dream would suggest, with the evidence behind it.</summary>
    internal sealed record Candidate
    {
        public required string Id { get; init; }
        public required ActionRuleSuggestionKind Kind { get; init; }
        public required string Tool { get; init; }
        public required string Target { get; init; }

        /// <summary>The rule's server: the target when it is an MCP server, else null (a tool-only rule).</summary>
        public string? Server { get; init; }

        public required string Origin { get; init; }
        public required ActionAutonomyLevel CurrentLevel { get; init; }
        public required ActionAutonomyLevel Level { get; init; }
        public int Approvals { get; init; }
        public int Rejections { get; init; }
        public int Expirations { get; init; }

        /// <summary>The decisions that count for <see cref="Kind"/>, oldest first.</summary>
        public required IReadOnlyList<Decision> Evidence { get; init; }

        /// <summary>For <see cref="ActionRuleSuggestionKind.ExpiryNoise"/>: the schedule most of them came from.</summary>
        public string? TaskName { get; init; }

        /// <summary>One-line description of the evidence and the offer.</summary>
        public required string Summary { get; init; }

        public int EvidenceCount => Evidence.Count;

        /// <summary>How many of the counted decisions came after <paramref name="since"/>.</summary>
        public int CountSince(DateTimeOffset since) => Evidence.Count(d => d.At > since);
    }

    /// <summary>
    /// The candidates in <paramref name="records"/>: decisions dated at or after <paramref name="since"/>,
    /// judged against the rules in force. Ordered by tool, target and origin.
    /// </summary>
    public static IReadOnlyList<Candidate> Analyze(
        IEnumerable<ActionGateAuditRecord> records, ActionRuleSet rules, Thresholds thresholds,
        DateTimeOffset since, TimeSpan window)
    {
        var decided = new List<(string Tool, string Target, string Origin, Decision Decision)>();
        foreach (var lines in records.GroupBy(r => r.ActionId, StringComparer.Ordinal))
        {
            if (Collapse(lines) is { } d && d.Decision.At >= since)
                decided.Add(d);
        }

        var candidates = new List<Candidate>();
        foreach (var group in decided
                     .GroupBy(d => (Tool: CurrentToolName(d.Tool).ToLowerInvariant(), Target: d.Target.ToLowerInvariant(), d.Origin))
                     .OrderBy(g => g.Key.Tool, StringComparer.Ordinal)
                     .ThenBy(g => g.Key.Target, StringComparer.Ordinal)
                     .ThenBy(g => g.Key.Origin, StringComparer.Ordinal))
        {
            var first = group.First();
            if (ActionGateScope.ParseOrigin(first.Origin) is not { } origin) continue;
            var decisions = group.Select(g => g.Decision).OrderBy(d => d.At).ToList();
            if (Judge(CurrentToolName(first.Tool), first.Target, first.Origin, origin, decisions, rules, thresholds, window) is { } candidate)
                candidates.Add(candidate);
        }

        return candidates;
    }

    /// <summary>
    /// One action's lines to its final outcome: approved when it was approved (an executed or failed
    /// run after that still counts as approved), else rejected, else expired; null while undecided.
    /// <c>reused</c> lines and repeats of one id count once.
    /// </summary>
    private static (string Tool, string Target, string Origin, Decision Decision)? Collapse(IEnumerable<ActionGateAuditRecord> lines)
    {
        var ordered = lines.OrderBy(l => l.At).ToList();
        var decisive =
            ordered.FirstOrDefault(l => l.Event is "approved" or "executed" or "failed") is { } approved ? (approved, Outcome.Approved)
            : ordered.FirstOrDefault(l => l.Event == "rejected") is { } rejected ? (rejected, Outcome.Rejected)
            : ordered.FirstOrDefault(l => l.Event == "expired") is { } expired ? (expired, Outcome.Expired)
            : ((ActionGateAuditRecord?)null, Outcome.Expired);
        if (decisive.Item1 is not { } line) return null;

        // Every line carries the call's identity; take it from whichever line has it.
        var tool = ordered.Select(l => l.Tool).LastOrDefault(t => !string.IsNullOrWhiteSpace(t));
        var target = ordered.Select(l => l.Target).LastOrDefault(t => !string.IsNullOrWhiteSpace(t));
        var origin = ordered.Select(l => l.Origin).LastOrDefault(o => !string.IsNullOrWhiteSpace(o));
        if (tool is null || target is null || origin is null) return null;

        var summary = ordered.Select(l => l.Summary).LastOrDefault(s => !string.IsNullOrWhiteSpace(s));
        var session = ordered.Select(l => l.SessionId).LastOrDefault(s => !string.IsNullOrWhiteSpace(s));
        // A refused edit counts too: the user wanted different arguments, whatever they approved in the end.
        var edited = ordered.Any(l => l.WasEdited);
        return (tool, target, origin.Trim().ToLowerInvariant(), new Decision(line.At, decisive.Item2, summary, session, edited));
    }

    /// <summary>
    /// The tool's current name: decisions recorded under a renamed tool's old name
    /// (<c>schedule_task</c>, #922) count with the tool's later ones and suggest a rule for its new name.
    /// </summary>
    private static string CurrentToolName(string tool) => ToolNameAliases.NewName(tool) ?? tool;

    private static Candidate? Judge(string tool, string target, string originName, RunOrigin origin,
        IReadOnlyList<Decision> decisions, ActionRuleSet rules, Thresholds thresholds, TimeSpan window)
    {
        var (current, rule) = rules.Resolve(tool, target, origin);

        // Only decisions made under the level in force now count. Once the user sets (or adopts) a
        // rule, the decisions that led to it argue for nothing further: after adopting ask → if-asked,
        // the same approvals must not go on to suggest auto.
        if (rule is { CreatedAt: var createdAt } && createdAt != default)
            decisions = decisions.Where(d => d.At > createdAt).ToList();

        var approvals = decisions.Where(d => d.Outcome == Outcome.Approved && !d.Edited).ToList();
        // An approval the user had to correct first says "not as you'd have done it": it can't argue
        // for asking less, and it isn't a no either.
        var editedApprovals = decisions.Count(d => d.Outcome == Outcome.Approved && d.Edited);
        var rejections = decisions.Where(d => d.Outcome == Outcome.Rejected).ToList();
        var expirations = decisions.Where(d => d.Outcome == Outcome.Expired).ToList();
        var anyApproval = approvals.Count + editedApprovals > 0;

        ActionRuleSuggestionKind kind;
        ActionAutonomyLevel level;
        List<Decision> evidence;
        if (!anyApproval && rejections.Count >= thresholds.For(ActionRuleSuggestionKind.Tighten)
            && current != ActionAutonomyLevel.Never)
        {
            (kind, level, evidence) = (ActionRuleSuggestionKind.Tighten, ActionAutonomyLevel.Never, rejections);
        }
        else if (!anyApproval && IsUnattended(origin)
                 && expirations.Count >= thresholds.For(ActionRuleSuggestionKind.ExpiryNoise)
                 && current != ActionAutonomyLevel.Never)
        {
            (kind, level, evidence) = (ActionRuleSuggestionKind.ExpiryNoise, ActionAutonomyLevel.Never, expirations);
        }
        else if (rejections.Count == 0 && editedApprovals == 0
                 && approvals.Count >= thresholds.For(ActionRuleSuggestionKind.Loosen)
                 && current is ActionAutonomyLevel.IfAsked or ActionAutonomyLevel.Ask)
        {
            // One step looser. On a run no user message started, if-asked still asks, so the step from ask is auto.
            level = current == ActionAutonomyLevel.Ask && origin is RunOrigin.UserTurn or RunOrigin.SubagentOfUserTurn
                ? ActionAutonomyLevel.IfAsked
                : ActionAutonomyLevel.Auto;
            (kind, evidence) = (ActionRuleSuggestionKind.Loosen, approvals);
        }
        else
        {
            return null;
        }

        var server = ConsequentialActions.IsServerTarget(target) ? target : null;
        var taskName = kind == ActionRuleSuggestionKind.ExpiryNoise
            ? evidence.Select(d => WellKnownSessions.ScheduleName(d.SessionId)).OfType<string>()
                .GroupBy(n => n, StringComparer.Ordinal).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault()
            : null;

        var candidate = new Candidate
        {
            Id = SuggestionId(tool, target, originName, level),
            Kind = kind,
            Tool = tool,
            Target = target,
            Server = server,
            Origin = originName,
            CurrentLevel = current,
            Level = level,
            Approvals = approvals.Count,
            Rejections = rejections.Count,
            Expirations = expirations.Count,
            Evidence = evidence,
            TaskName = taskName,
            Summary = "",
        };
        return candidate with { Summary = Describe(candidate, window) };
    }

    /// <summary>Scheduled, patrol, A2A and background runs: nobody is there to decide when the card appears.</summary>
    private static bool IsUnattended(RunOrigin origin) =>
        origin is RunOrigin.Scheduled or RunOrigin.A2A or RunOrigin.Background or RunOrigin.Unknown;

    /// <summary>Stable id of a suggestion: the same pattern and level always gets the same id.</summary>
    internal static string SuggestionId(string tool, string target, string origin, ActionAutonomyLevel level)
    {
        var key = string.Join('|', tool.Trim().ToLowerInvariant(), target.Trim().ToLowerInvariant(),
            origin.Trim().ToLowerInvariant(), ActionAutonomyLevels.Name(level));
        return "sugg-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..10];
    }

    /// <summary>The exact <c>set_action_rule</c> arguments for a suggestion.</summary>
    public static string SetActionRuleArguments(string tool, string? server, string origin, ActionAutonomyLevel level) =>
        server is null
            ? $"level={ActionAutonomyLevels.Name(level)} tool={tool} origins={origin}"
            : $"level={ActionAutonomyLevels.Name(level)} tool={tool} server={server} origins={origin}";

    /// <summary>Who the origin is, as the user would say it.</summary>
    internal static string DescribeOrigin(string origin) => ActionGateScope.ParseOrigin(origin) switch
    {
        RunOrigin.UserTurn => "your chat turns",
        RunOrigin.SubagentOfUserTurn => "subagents of your chat turns",
        RunOrigin.Scheduled => "schedules and patrols",
        RunOrigin.A2A => "requests from other agents (A2A)",
        RunOrigin.Background => "background runs",
        _ => "runs of unknown origin",
    };

    private static string DescribeLevel(ActionAutonomyLevel level) => level switch
    {
        ActionAutonomyLevel.Auto => "run without asking",
        ActionAutonomyLevel.IfAsked => "run without an approval card when your message asks for it",
        ActionAutonomyLevel.Ask => "always ask for your approval",
        _ => "never run (refused outright)",
    };

    private static string Describe(Candidate c, TimeSpan window)
    {
        var days = Math.Max(1, (int)Math.Round(window.TotalDays));
        var where = c.Server is null ? $"`{c.Tool}`" : $"{c.Server} `{c.Tool}`";
        var from = DescribeOrigin(c.Origin);
        var target = c.Server ?? (c.Target == ConsequentialActions.AutomationTarget ? "your schedules" : "an external system");
        var counted = c.Kind switch
        {
            ActionRuleSuggestionKind.Loosen =>
                $"You approved `{c.Tool}` on {target} {c.Approvals} time(s) in the last {days} days ({c.Rejections} rejected), from {from}.",
            ActionRuleSuggestionKind.Tighten =>
                $"You rejected `{c.Tool}` on {target} {c.Rejections} time(s) in the last {days} days ({c.Approvals} approved), from {from}.",
            _ =>
                $"`{c.Tool}` on {target} from {from} waited for your approval and expired {c.Expirations} time(s) in the last {days} days " +
                $"({c.Approvals} approved)" + (c.TaskName is null ? "." : $", mostly from the schedule '{c.TaskName}'."),
        };
        var offer = $"Want {where} from {from} to {DescribeLevel(c.Level)}?";
        if (c.Kind == ActionRuleSuggestionKind.ExpiryNoise && c.TaskName is not null)
            offer += $" (Or turn the task '{c.TaskName}' off.)";
        return $"{counted} {offer}";
    }

    /// <summary>The last few decisions behind a candidate, newest first, e.g. "2026-11-20 complete_task on todo (id)".</summary>
    internal static IReadOnlyList<string> RecentEvidence(Candidate c, int count = 3) =>
        c.Evidence
            .OrderByDescending(d => d.At)
            .Take(count)
            .Select(d => d.Summary is null
                ? d.At.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : $"{d.At.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} {d.Summary}")
            .ToList();
}
