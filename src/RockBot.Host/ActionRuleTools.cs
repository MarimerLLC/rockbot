using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace RockBot.Host;

/// <summary>
/// Tools for the user's autonomy rules (#871): how much the agent may change outside itself without
/// asking. Listing is open to any run; changing a rule needs a message the user sent themselves
/// (<see cref="ActionGateScope.IsDirectUserTurn"/>), the same rule as a watch's standing
/// instructions (#853) — the agent, dream passes, scheduled runs and inbound content can't change
/// them. Loosening a rule additionally needs that message to read as a request, so instructions
/// embedded in an email or page the user asked about can't loosen it.
/// <para>
/// The dream's suggestion pass (#880) proposes rules from repeated approval decisions but never
/// sets one. <c>list_action_rules</c> shows its open suggestions with the exact
/// <c>set_action_rule</c> arguments, so when the user says "yes, do that" in any conversation the
/// agent can find what they mean and set it under the same guards. <c>dismiss_rule_suggestion</c>
/// records a "no", also only in the user's own turn, and never touches the rules.
/// </para>
/// </summary>
public sealed class ActionRuleTools
{
    private readonly ActionRuleStore _store;
    private readonly ActionRuleSuggestionStore? _suggestions;
    private readonly ILogger _logger;

    public ActionRuleTools(ActionRuleStore store, ILogger<ActionRuleTools>? logger = null,
        ActionRuleSuggestionStore? suggestions = null)
    {
        _store = store;
        _suggestions = suggestions;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        Tools =
        [
            AIFunctionFactory.Create(ListActionRules, new AIFunctionFactoryOptions { Name = "list_action_rules" }),
            AIFunctionFactory.Create(SetActionRule, new AIFunctionFactoryOptions { Name = "set_action_rule" }),
            AIFunctionFactory.Create(RemoveActionRule, new AIFunctionFactoryOptions { Name = "remove_action_rule" }),
        ];
        if (suggestions is not null)
            Tools.Add(AIFunctionFactory.Create(DismissRuleSuggestion, new AIFunctionFactoryOptions { Name = "dismiss_rule_suggestion" }));
    }

    /// <summary>The tools, for <see cref="ChatOptions.Tools"/>.</summary>
    public IList<AITool> Tools { get; }

    [Description("List the user's autonomy rules: which external changes (MCP writes such as calendar, mail and todo " +
                 "changes, and scheduled-task changes) RockBot may make on its own, must ask approval for, or must never make. " +
                 "Also lists open rule suggestions from the user's past approval decisions, which are not set.")]
    public async Task<string> ListActionRules()
    {
        var ruleSet = await _store.GetCurrentAsync();
        var rules = ruleSet.Rules;
        var sb = new StringBuilder();
        sb.AppendLine("Defaults when no rule matches: if-asked for your chat turns (run when your message asked for it, " +
                      "otherwise queue for your approval); auto for scheduled tasks, patrol, A2A and background runs.");
        if (rules.Count == 0)
        {
            sb.AppendLine("No autonomy rules are set.");
        }
        else
        {
            sb.AppendLine($"Autonomy rules ({rules.Count}):");
            foreach (var r in rules)
                sb.AppendLine($"- {Describe(r)}");
        }

        IReadOnlyList<ActionRuleSuggestion> open = _suggestions is null ? [] : await _suggestions.ListOpenAsync(ruleSet);
        if (open.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Suggested, not set ({open.Count}). These came from the user's own approval decisions; nothing changes " +
                          "unless the user asks for one in their own message. To adopt one, call set_action_rule with its arguments; " +
                          "if the user says no, call dismiss_rule_suggestion with its id.");
            foreach (var s in open)
                sb.AppendLine($"- [{s.Id}] {s.Summary} → set_action_rule {s.SetActionRuleArguments}");
        }
        return sb.ToString().TrimEnd();
    }

    [Description("Record that the user declined one of the rule suggestions list_action_rules shows, so it isn't offered again " +
                 "unless the pattern behind it changes. Only when the user says no in their own message. Changes no rule.")]
    public async Task<string> DismissRuleSuggestion(
        [Description("The suggestion id from list_action_rules, e.g. 'sugg-1a2b3c4d5e'")] string id,
        [Description("Why the user declined, in their words.")] string? reason = null)
    {
        if (RefuseChange() is { } refusal) return refusal;
        if (_suggestions is null || string.IsNullOrWhiteSpace(id))
            return $"No rule suggestion with id '{id}'. Use list_action_rules to see the open suggestions.";

        ActionRuleSuggestion? declined;
        try
        {
            declined = await _suggestions.DeclineAsync(id, reason);
        }
        catch (InvalidOperationException ex)
        {
            return $"Not changed: {ex.Message}";
        }
        if (declined is null)
            return $"No rule suggestion with id '{id}'. Use list_action_rules to see the open suggestions.";
        _logger.LogInformation("Action rule suggestion {Id} declined", declined.Id);
        return $"Suggestion {declined.Id} dismissed; no rule was changed. It won't be suggested again unless the pattern behind it changes.";
    }

    [Description("Set an autonomy rule for external changes. Only when the user asks you to in their own message. " +
                 "Levels: auto (run without asking), if-asked (run when the user's message asked for it, otherwise ask), " +
                 "ask (always queue for the user's approval, even from scheduled, patrol or A2A runs), never (refuse). " +
                 "Match by tool and/or server (globs with * and ?) and optionally by run origins. " +
                 "Example: calendar writes from patrol → server='calendar', origins='scheduled', level='ask'.")]
    public async Task<string> SetActionRule(
        [Description("auto, if-asked, ask or never")] string level,
        [Description("Effective tool name glob, e.g. 'send_*' or 'create_event'. Omit to match any tool.")] string? tool = null,
        [Description("MCP server name glob, e.g. 'calendar' or 'mail*'. Omit to match any server.")] string? server = null,
        [Description("Comma-separated run origins: user-turn, subagent-of-user-turn, scheduled, a2a, background. Omit for all.")] string? origins = null,
        [Description("Why the user wants it, in their words.")] string? note = null,
        [Description("Id of an existing rule to replace. Omit to add a new rule.")] string? id = null)
    {
        if (RefuseChange() is { } refusal) return refusal;

        if (ActionAutonomyLevels.Parse(level) is not { } parsed)
            return $"Unknown level '{level}'. Use auto, if-asked, ask or never.";
        if (string.IsNullOrWhiteSpace(tool) && string.IsNullOrWhiteSpace(server) && string.IsNullOrWhiteSpace(origins))
            return "A rule needs a tool, a server or origins to match; a rule for everything isn't allowed.";

        List<string>? originList = null;
        if (!string.IsNullOrWhiteSpace(origins))
        {
            originList = origins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(o => o.ToLowerInvariant()).ToList();
            var unknown = originList.Where(o => ActionGateScope.ParseOrigin(o) is null).ToList();
            if (unknown.Count > 0)
                return $"Unknown origin(s): {string.Join(", ", unknown)}. Use user-turn, subagent-of-user-turn, scheduled, a2a or background.";
        }

        var existing = string.IsNullOrWhiteSpace(id) ? null
            : (await _store.GetCurrentAsync()).Rules.FirstOrDefault(r => string.Equals(r.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(id) && existing is null)
            return $"No rule with id '{id}'. Use list_action_rules to see the rules, or omit id to add one.";

        // Loosening: a new rule that lets calls through without asking; a rule moved to a looser
        // level; or a rule whose criteria change at all — re-pointing an ask rule at another server
        // drops the protection it gave, and widening an auto rule lets more through.
        // A new rule also loosens when it could override a stricter existing rule: the most specific
        // match wins, so a narrow "ask" beats a broader "never" for the calls both match.
        var newSpecificity = new ActionRule { Id = "", Tool = Blank(tool), Server = Blank(server), Origins = originList, Level = parsed }.Specificity;
        var loosens = existing is null
            ? parsed <= ActionAutonomyLevel.IfAsked
              || (await _store.GetCurrentAsync()).Rules.Any(r => r.Level > parsed && r.Specificity <= newSpecificity)
            : parsed < existing.Level || !SameCriteria(existing, Blank(tool), Blank(server), originList);
        if (loosens && RefuseLoosening() is { } loosenRefusal) return loosenRefusal;

        ActionRule rule;
        try
        {
            rule = await _store.SetAsync(new ActionRule
            {
                Id = existing?.Id ?? NewId(),
                Tool = Blank(tool),
                Server = Blank(server),
                Origins = originList,
                Level = parsed,
                Note = Blank(note),
            });
        }
        catch (InvalidOperationException ex)
        {
            return $"Not changed: {ex.Message}";
        }
        _logger.LogInformation("Action rule set: {Rule}", Describe(rule));
        return $"Rule {(existing is null ? "added" : "updated")}: {Describe(rule)}";
    }

    [Description("Remove one of the user's autonomy rules by id. Only when the user asks you to in their own message.")]
    public async Task<string> RemoveActionRule(
        [Description("The rule id from list_action_rules")] string id)
    {
        if (RefuseChange() is { } refusal) return refusal;

        var existing = (await _store.GetCurrentAsync()).Rules
            .FirstOrDefault(r => string.Equals(r.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (existing is null)
            return $"No rule with id '{id}'. Use list_action_rules to see the rules.";

        // Removing any rule stricter than auto can hand the calls it covered to a looser default
        // (if-asked for chat turns, auto for scheduled, patrol and A2A runs). Only removing an auto
        // rule can't loosen anything.
        if (existing.Level > ActionAutonomyLevel.Auto && RefuseLoosening() is { } loosenRefusal)
            return loosenRefusal;

        try
        {
            await _store.RemoveAsync(existing.Id);
        }
        catch (InvalidOperationException ex)
        {
            return $"Not changed: {ex.Message}";
        }
        _logger.LogInformation("Action rule removed: {Rule}", Describe(existing));
        return $"Rule removed: {Describe(existing)}";
    }

    private static bool SameCriteria(ActionRule existing, string? tool, string? server, IReadOnlyList<string>? origins) =>
        string.Equals(existing.Tool, tool, StringComparison.OrdinalIgnoreCase)
        && string.Equals(existing.Server, server, StringComparison.OrdinalIgnoreCase)
        && (existing.Origins ?? []).OrderBy(o => o, StringComparer.OrdinalIgnoreCase)
            .SequenceEqual((origins ?? []).OrderBy(o => o, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

    private static string? RefuseChange() =>
        ActionGateContext.Scope?.IsDirectUserTurn == true
            ? null
            : "Not changed: autonomy rules and rule suggestions can only be changed in a chat turn where the user asks for it in their own message. " +
              "Tell the user what rule you'd suggest and let them ask for it.";

    private static string? RefuseLoosening() =>
        ActionGateContext.Scope?.UserAskedFor == UserRequestKind.InformationOnly
            ? "Not changed: this would let RockBot make changes with less asking, and the user's message didn't read as a request " +
              "to change the rules. Confirm with the user and let them ask for it directly."
            : null;

    internal static string Describe(ActionRule r)
    {
        var criteria = new List<string>();
        if (r.Tool is not null) criteria.Add($"tool={r.Tool}");
        if (r.Server is not null) criteria.Add($"server={r.Server}");
        if (r.Origins is { Count: > 0 }) criteria.Add($"origins={string.Join(",", r.Origins)}");
        var text = $"[{r.Id}] {string.Join(" ", criteria)} → {ActionAutonomyLevels.Name(r.Level)}";
        return r.Note is null ? text : $"{text} ({r.Note})";
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string NewId() => "rule-" + Guid.NewGuid().ToString("N")[..8];
}
