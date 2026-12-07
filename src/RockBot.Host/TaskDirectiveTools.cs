using System.ComponentModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace RockBot.Host;

/// <summary>
/// Per-scheduled-task tool surface that lets the executing agent rewrite the task's evolving
/// directive body. The directive is injected as a system message on every fire of the task
/// (see <c>ScheduledTaskHandler</c>) — this is how a recurring task accumulates and refines
/// its own checklist over time without parking the content in the skill store.
///
/// Constructed per-fire so the task name is baked in and a tool call cannot accidentally
/// mutate a different task's directive.
/// </summary>
public sealed class TaskDirectiveTools
{
    private readonly IScheduledTaskStore _store;
    private readonly string _taskName;
    private readonly ILogger _logger;
    private readonly ISkillStore? _skillStore;

    /// <summary>
    /// What every directive tool says about where rules go (#910): a directive is read only by its
    /// own task, so a rule about a kind of work belongs in that work's skill.
    /// </summary>
    internal const string RoutingGuidance =
        "Keep only what is specific to this task here: when it runs, what it does in what order, and what " +
        "it reports. A rule about how to handle a kind of work (email, calendar, files, …) belongs in that " +
        "domain's skill (edit_skill, or save_skill for a new one) — this directive is read by this task " +
        "alone, while the domain skill reaches every task, patrol, subagent and conversation doing that work.";

    public TaskDirectiveTools(IScheduledTaskStore store, string taskName, ILogger logger, ISkillStore? skillStore = null)
    {
        _store = store;
        _taskName = taskName;
        _logger = logger;
        _skillStore = skillStore;

        // Tool names are pinned to snake_case rather than inherited from the method
        // names: every prompt and directive in the repo refers to them that way, and
        // pointing the model at a name it cannot call is what produced issue #493.
        Tools =
        [
            AIFunctionFactory.Create(UpdateTaskDirective,
                new AIFunctionFactoryOptions { Name = "update_task_directive" }),
            AIFunctionFactory.Create(EditTaskDirective,
                new AIFunctionFactoryOptions { Name = "edit_task_directive" }),
            AIFunctionFactory.Create(SetTaskSkills,
                new AIFunctionFactoryOptions { Name = "set_task_skills" })
        ];
    }

    public IList<AITool> Tools { get; }

    [Description(
        "Replace the entire body of the current scheduled task's evolving directive — the running " +
        "checklist or notes the agent maintains across runs of this task. The new content " +
        "becomes part of the system prompt on the next fire of this task. " +
        "Use this to write the first version of a directive, or to deliberately start over. " +
        "To change part of an existing directive, use edit_task_directive instead — this tool " +
        "discards everything you do not restate. " + RoutingGuidance + " " +
        "This tool is only available inside a scheduled-task execution and only edits the " +
        "directive of the task that is currently running.")]
    public async Task<string> UpdateTaskDirective(
        [Description("The new directive content. Replaces the existing directive entirely.")] string content)
    {
        _logger.LogInformation(
            "Tool call: UpdateTaskDirective(task={Task}, length={Length})",
            _taskName, content?.Length ?? 0);

        await _store.UpdateDirectiveAsync(_taskName, content ?? string.Empty);
        return $"Directive for task '{_taskName}' updated ({(content ?? string.Empty).Length} chars). " +
               "It will be part of the system prompt on the next fire.";
    }

    [Description(
        "Change part of the current scheduled task's directive, leaving the rest of it exactly as it is. " +
        "This is how a recurring task adds a checklist item, corrects a note, or records what to watch " +
        "next time without restating the whole directive — which is what update_task_directive requires, " +
        "and what quietly loses the lines you forget. " +
        "The directive is shown to you in the system prompt on each fire; copy old_string from there " +
        "verbatim. If it appears more than once the edit is refused — include more surrounding text or " +
        "set replace_all. " + RoutingGuidance)]
    public async Task<string> EditTaskDirective(
        [Description("Exact text to find in the current directive — copy it verbatim")] string old_string,
        [Description("Replacement text. Pass an empty string to delete the matched text.")] string new_string,
        [Description("Replace every occurrence instead of refusing an ambiguous match. Default false.")] bool replace_all = false)
    {
        _logger.LogInformation(
            "Tool call: EditTaskDirective(task={Task}, replaceAll={ReplaceAll})", _taskName, replace_all);

        var result = await _store.EditDirectiveAsync(
            _taskName, old_string ?? string.Empty, new_string ?? string.Empty, replace_all);

        if (!result.IsSuccess)
            return $"Edit failed on the directive for task '{_taskName}': {result.Error}";

        var plural = result.ReplacementCount == 1 ? "occurrence" : "occurrences";
        return $"Directive for task '{_taskName}' edited — replaced {result.ReplacementCount} {plural} " +
               $"({result.OldLength} → {result.NewLength} chars). " +
               "It will be part of the system prompt on the next fire.";
    }

    [Description(
        "Set the skills loaded in full on every fire of the current scheduled task (with the skills they " +
        "require). Use it for rules no tool call brings in on its own, such as the format of a briefing. " +
        "Domain rules usually need no entry: they load when the task calls that domain's tools, through " +
        "the requires links of the tools' guide (set_skill_requires). Replaces the whole list; pass an " +
        "empty list to clear it. Only edits the task that is currently running.")]
    public async Task<string> SetTaskSkills(
        [Description("Names of existing skills (e.g. ['briefing-format']). Empty clears the list.")] IReadOnlyList<string>? skills = null)
    {
        var names = SkillRequires.Clean(skills);
        _logger.LogInformation("Tool call: SetTaskSkills(task={Task}, skills={Skills})",
            _taskName, string.Join(",", names));

        var resolved = new List<string>();
        if (_skillStore is not null)
        {
            var unknown = new List<string>();
            foreach (var name in names)
            {
                if (await _skillStore.GetAsync(name) is { } skill)
                    resolved.Add(skill.Name);
                else
                    unknown.Add(name);
            }
            if (unknown.Count > 0)
                return $"No skill named {string.Join(", ", unknown.Select(n => $"'{n}'"))}. Create it first " +
                       "(save_skill) or use the exact name from list_skills. Nothing was changed.";
        }
        else
        {
            resolved.AddRange(names);
        }

        if (!await _store.UpdateSkillsAsync(_taskName, resolved))
            return $"Could not update the skills of task '{_taskName}'.";

        return resolved.Count == 0
            ? $"Task '{_taskName}' no longer loads skills of its own."
            : $"Task '{_taskName}' now loads {string.Join(", ", resolved)} on every fire.";
    }
}
