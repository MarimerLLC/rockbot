using System.ComponentModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace RockBot.Host;

/// <summary>
/// Per-schedule tool surface that lets the executing agent rewrite the task's evolving
/// directive body. The directive is injected as a system message on every fire of the task
/// (see <c>ScheduleHandler</c>) — this is how a recurring task accumulates and refines
/// its own checklist over time without parking the content in the skill store.
///
/// Constructed per-fire so the task name is baked in and a tool call cannot accidentally
/// mutate a different task's directive.
/// </summary>
public sealed class ScheduleDirectiveTools
{
    private readonly IScheduleStore _store;
    private readonly string _taskName;
    private readonly ILogger _logger;

    /// <summary>
    /// What every directive tool says about where rules go (#910): a directive is read only by its
    /// own task, so a rule about a kind of work belongs in that work's skill.
    /// </summary>
    internal const string RoutingGuidance =
        "Keep only what is specific to this schedule here: when it runs, what it does in what order, and what " +
        "it reports. A rule about how to handle a kind of work (email, calendar, files, …) belongs in that " +
        "domain's skill (edit_skill, or save_skill for a new one) — this directive is read by this schedule " +
        "alone, while the domain skill reaches every schedule, patrol, subagent and conversation doing that work.";

    public ScheduleDirectiveTools(IScheduleStore store, string taskName, ILogger logger)
    {
        _store = store;
        _taskName = taskName;
        _logger = logger;

        // Tool names are pinned to snake_case rather than inherited from the method
        // names: every prompt and directive in the repo refers to them that way, and
        // pointing the model at a name it cannot call is what produced issue #493.
        Tools =
        [
            AIFunctionFactory.Create(UpdateScheduleDirective,
                new AIFunctionFactoryOptions { Name = "update_schedule_directive" }),
            AIFunctionFactory.Create(EditScheduleDirective,
                new AIFunctionFactoryOptions { Name = "edit_schedule_directive" })
        ];
    }

    public IList<AITool> Tools { get; }

    [Description(
        "Replace the entire body of the current schedule's evolving directive — the running " +
        "checklist or notes the agent maintains across runs of this schedule. The new content " +
        "becomes part of the system prompt on the next fire of this schedule. " +
        "Use this to write the first version of a directive, or to deliberately start over. " +
        "To change part of an existing directive, use edit_schedule_directive instead — this tool " +
        "discards everything you do not restate. " + RoutingGuidance + " " +
        "This tool is only available inside a schedule execution and only edits the " +
        "directive of the schedule that is currently running.")]
    public async Task<string> UpdateScheduleDirective(
        [Description("The new directive content. Replaces the existing directive entirely.")] string content)
    {
        _logger.LogInformation(
            "Tool call: UpdateScheduleDirective(task={Task}, length={Length})",
            _taskName, content?.Length ?? 0);

        await _store.UpdateDirectiveAsync(_taskName, content ?? string.Empty);
        return $"Directive for schedule '{_taskName}' updated ({(content ?? string.Empty).Length} chars). " +
               "It will be part of the system prompt on the next fire.";
    }

    [Description(
        "Change part of the current schedule's directive, leaving the rest of it exactly as it is. " +
        "This is how a recurring schedule adds a checklist item, corrects a note, or records what to watch " +
        "next time without restating the whole directive — which is what update_schedule_directive requires, " +
        "and what quietly loses the lines you forget. " +
        "The directive is shown to you in the system prompt on each fire; copy old_string from there " +
        "verbatim. If it appears more than once the edit is refused — include more surrounding text or " +
        "set replace_all. " + RoutingGuidance)]
    public async Task<string> EditScheduleDirective(
        [Description("Exact text to find in the current directive — copy it verbatim")] string old_string,
        [Description("Replacement text. Pass an empty string to delete the matched text.")] string new_string,
        [Description("Replace every occurrence instead of refusing an ambiguous match. Default false.")] bool replace_all = false)
    {
        _logger.LogInformation(
            "Tool call: EditScheduleDirective(task={Task}, replaceAll={ReplaceAll})", _taskName, replace_all);

        var result = await _store.EditDirectiveAsync(
            _taskName, old_string ?? string.Empty, new_string ?? string.Empty, replace_all);

        if (!result.IsSuccess)
            return $"Edit failed on the directive for schedule '{_taskName}': {result.Error}";

        var plural = result.ReplacementCount == 1 ? "occurrence" : "occurrences";
        return $"Directive for schedule '{_taskName}' edited — replaced {result.ReplacementCount} {plural} " +
               $"({result.OldLength} → {result.NewLength} chars). " +
               "It will be part of the system prompt on the next fire.";
    }
}
