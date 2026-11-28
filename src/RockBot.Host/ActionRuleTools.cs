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
/// </summary>
public sealed class ActionRuleTools
{
    private readonly ActionRuleStore _store;
    private readonly ILogger _logger;

    public ActionRuleTools(ActionRuleStore store, ILogger<ActionRuleTools>? logger = null)
    {
        _store = store;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        Tools =
        [
            AIFunctionFactory.Create(ListActionRules, new AIFunctionFactoryOptions { Name = "list_action_rules" }),
            AIFunctionFactory.Create(SetActionRule, new AIFunctionFactoryOptions { Name = "set_action_rule" }),
            AIFunctionFactory.Create(RemoveActionRule, new AIFunctionFactoryOptions { Name = "remove_action_rule" }),
        ];
    }

    /// <summary>The tools, for <see cref="ChatOptions.Tools"/>.</summary>
    public IList<AITool> Tools { get; }

    [Description("List the user's autonomy rules: which external changes (MCP writes such as calendar, mail and todo " +
                 "changes, and scheduled-task changes) RockBot may make on its own, must ask approval for, or must never make.")]
    public string ListActionRules()
    {
        var rules = _store.Current.Rules;
        var sb = new StringBuilder();
        sb.AppendLine("Defaults when no rule matches: if-asked for your chat turns (run when your message asked for it, " +
                      "otherwise queue for your approval); auto for scheduled tasks, patrol, A2A and background runs.");
        if (rules.Count == 0)
        {
            sb.Append("No autonomy rules are set.");
            return sb.ToString();
        }
        sb.AppendLine($"Autonomy rules ({rules.Count}):");
        foreach (var r in rules)
            sb.AppendLine($"- {Describe(r)}");
        return sb.ToString().TrimEnd();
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
            : _store.Current.Rules.FirstOrDefault(r => string.Equals(r.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(id) && existing is null)
            return $"No rule with id '{id}'. Use list_action_rules to see the rules, or omit id to add one.";

        // Loosening: a new rule that lets calls through without asking, or a rule moved to a looser level.
        var loosens = existing is null ? parsed <= ActionAutonomyLevel.IfAsked : parsed < existing.Level;
        if (loosens && RefuseLoosening() is { } loosenRefusal) return loosenRefusal;

        var rule = await _store.SetAsync(new ActionRule
        {
            Id = existing?.Id ?? NewId(),
            Tool = Blank(tool),
            Server = Blank(server),
            Origins = originList,
            Level = parsed,
            Note = Blank(note),
        });
        _logger.LogInformation("Action rule set: {Rule}", Describe(rule));
        return $"Rule {(existing is null ? "added" : "updated")}: {Describe(rule)}";
    }

    [Description("Remove one of the user's autonomy rules by id. Only when the user asks you to in their own message.")]
    public async Task<string> RemoveActionRule(
        [Description("The rule id from list_action_rules")] string id)
    {
        if (RefuseChange() is { } refusal) return refusal;

        var existing = _store.Current.Rules.FirstOrDefault(r => string.Equals(r.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (existing is null)
            return $"No rule with id '{id}'. Use list_action_rules to see the rules.";

        // Removing an ask or never rule hands the calls it covered back to the looser default.
        if (existing.Level >= ActionAutonomyLevel.Ask && RefuseLoosening() is { } loosenRefusal)
            return loosenRefusal;

        await _store.RemoveAsync(existing.Id);
        _logger.LogInformation("Action rule removed: {Rule}", Describe(existing));
        return $"Rule removed: {Describe(existing)}";
    }

    private static string? RefuseChange() =>
        ActionGateContext.Scope?.IsDirectUserTurn == true
            ? null
            : "Not changed: autonomy rules can only be changed in a chat turn where the user asks for it in their own message. " +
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
