using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace RockBot.Host;

/// <summary>
/// LLM-callable tools for managing hard behavioral rules and persistent agent settings.
/// Rules are persisted to disk and injected into every system prompt,
/// giving them the same authority as the agent's directives file.
/// </summary>
public sealed class RulesTools
{
    private readonly IRulesStore _rulesStore;
    private readonly AgentClock _clock;
    private readonly ILogger<RulesTools> _logger;
    private readonly UserLocationState? _userLocation;
    private readonly IList<AITool> _tools;

    public RulesTools(
        IRulesStore rulesStore,
        AgentClock clock,
        ILogger<RulesTools> logger,
        UserLocationState? userLocation = null,
        ActionRuleTools? actionRuleTools = null)
    {
        _rulesStore = rulesStore;
        _clock = clock;
        _logger = logger;
        _userLocation = userLocation;

        // Tool names are pinned to snake_case rather than inherited from the method
        // names: every prompt and directive in the repo refers to them that way, and
        // pointing the model at a name it cannot call is what produced issue #493.
        _tools =
        [
            AIFunctionFactory.Create(AddRule,
                new AIFunctionFactoryOptions { Name = "add_rule" }),
            AIFunctionFactory.Create(EditRule,
                new AIFunctionFactoryOptions { Name = "edit_rule" }),
            AIFunctionFactory.Create(RemoveRule,
                new AIFunctionFactoryOptions { Name = "remove_rule" }),
            AIFunctionFactory.Create(ListRules,
                new AIFunctionFactoryOptions { Name = "list_rules" }),
            AIFunctionFactory.Create(SetTimezone,
                new AIFunctionFactoryOptions { Name = "set_timezone" })
        ];

        // #871: the user's autonomy rules for external changes travel with the behavioural rules.
        if (actionRuleTools is not null)
            foreach (var tool in actionRuleTools.Tools)
                _tools.Add(tool);
    }

    /// <summary>
    /// Returns the <see cref="AIFunction"/> instances for use in <see cref="ChatOptions.Tools"/>.
    /// </summary>
    public IList<AITool> Tools => _tools;

    [Description("Add a hard behavioral rule that will always be enforced, regardless of context or " +
                 "conversation history. Use this when the user wants to permanently shape how you respond — " +
                 "for example, 'only respond in French' or 'never use bullet points'. " +
                 "Rules persist across sessions and cannot be overridden by other instructions. " +
                 "Not for how to handle one kind of work (email, calendar, files): put that in the domain's " +
                 "skill with edit_skill, which loads whenever that work is done.")]
    public async Task<string> AddRule(
        [Description("The rule to enforce, stated as a clear behavioral constraint")] string rule)
    {
        _logger.LogInformation("Tool call: AddRule({Rule})", rule);
        await _rulesStore.AddAsync(rule);
        return $"Rule added: \"{rule}\"";
    }

    [Description("Change part of an existing behavioral rule, leaving the rest of it as it is. " +
                 "Use this to narrow, widen, or correct a rule the user already has — removing and " +
                 "re-adding means restating the whole rule and moves it to the end of the list. " +
                 "Call list_rules first and copy old_string verbatim; if it appears in more than one rule " +
                 "the edit is refused, so include more of the rule text or set replace_all.")]
    public async Task<string> EditRule(
        [Description("Exact text to find within an active rule — copy it verbatim from list_rules")] string old_string,
        [Description("Replacement text. Pass an empty string to delete the matched text.")] string new_string,
        [Description("Replace every occurrence across all rules instead of refusing an ambiguous match. Default false.")] bool replace_all = false)
    {
        _logger.LogInformation("Tool call: EditRule(replaceAll={ReplaceAll})", replace_all);

        var result = await _rulesStore.EditAsync(
            old_string ?? string.Empty, new_string ?? string.Empty, replace_all);

        if (!result.IsSuccess)
            return $"Rule edit failed: {result.Error}";

        var plural = result.ReplacementCount == 1 ? "occurrence" : "occurrences";
        var rules = await _rulesStore.ListAsync();
        var sb = new StringBuilder();
        sb.AppendLine($"Rule edited — replaced {result.ReplacementCount} {plural}.");
        sb.AppendLine($"Active rules ({rules.Count}):");
        foreach (var r in rules)
            sb.AppendLine($"- {r}");
        return sb.ToString().TrimEnd();
    }

    [Description("Remove an active behavioral rule entirely. Call list_rules first to see the exact text of " +
                 "current rules — the rule argument must match exactly. " +
                 "To change part of a rule rather than drop it, use edit_rule.")]
    public async Task<string> RemoveRule(
        [Description("The exact text of the rule to remove (use list_rules to find it)")] string rule)
    {
        _logger.LogInformation("Tool call: RemoveRule({Rule})", rule);

        // Counted from the store's read-through listing on both sides: the in-memory snapshot
        // can predate a rules.md edited outside the agent, which would misreport the outcome.
        var countBefore = (await _rulesStore.ListAsync()).Count;
        await _rulesStore.RemoveAsync(rule);
        var countAfter = (await _rulesStore.ListAsync()).Count;

        return countBefore == countAfter
            ? $"No rule found matching \"{rule}\". Use list_rules to see current rules."
            : $"Rule removed: \"{rule}\"";
    }

    [Description("List all active behavioral rules. Rules are always enforced and persist across sessions.")]
    public async Task<string> ListRules()
    {
        _logger.LogInformation("Tool call: ListRules()");

        var rules = await _rulesStore.ListAsync();

        if (rules.Count == 0)
            return "No active rules. Use add_rule to add one.";

        var sb = new StringBuilder();
        sb.AppendLine($"Active rules ({rules.Count}):");
        foreach (var rule in rules)
            sb.AppendLine($"- {rule}");

        return sb.ToString();
    }

    [Description("Update the timezone used for all date and time calculations. Call this when the user " +
                 "asks you to change timezone or tells you which timezone they want times in — e.g. " +
                 "'switch to London time', 'I'm on Pacific time this week'. A place mentioned in passing " +
                 "('I'm at a conference in Boston') is not a request: many people keep their home timezone " +
                 "while away. Takes effect immediately and persists across sessions. Use IANA timezone " +
                 "IDs. When the user names a city or region, convert it to the correct IANA ID — e.g. " +
                 "'Chicago' → 'America/Chicago', 'London' → 'Europe/London', 'Tokyo' → 'Asia/Tokyo'.")]
    public async Task<string> SetTimezone(
        [Description("IANA timezone ID, e.g. 'America/New_York', 'Europe/Paris', 'Asia/Singapore'")] string timezoneId)
    {
        _logger.LogInformation("Tool call: SetTimezone({TimezoneId})", timezoneId);

        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(timezoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            return $"Unknown timezone '{timezoneId}'. Use an IANA timezone ID such as 'America/Chicago' or 'Europe/London'.";
        }

        await _clock.SetZoneAsync(zone);
        var reply = $"Timezone updated to {zone.DisplayName} ({zone.Id}). All times will now be shown in this timezone.";

        // set_timezone sets the home zone; while the user is away their location keeps the current
        // zone, so say so rather than leave the reply above looking wrong.
        if (_userLocation is not null && _clock.IsAwayFromHome)
            reply += $" (You're currently in {_clock.Zone.Id} per your location, so local times stay on " +
                     $"{_clock.Zone.Id} until you're back; {zone.Id} is now your home timezone.)";
        return reply;
    }
}
