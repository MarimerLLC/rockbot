using System.Text.Json;
using RockBot.Host;
using RockBot.Tools;

namespace RockBot.Tools.Scheduling;

/// <summary>
/// Executes the <c>set_task_skills</c> tool (#910): sets the skills an existing scheduled task loads
/// in full on every fire, keeping everything else about the task, which re-scheduling it with
/// <c>schedule_task</c> would not do.
/// </summary>
/// <param name="store">Writes only the skills (<see cref="IScheduledTaskStore.UpdateSkillsAsync"/>).</param>
/// <param name="skills">Checks each name is a stored skill. Optional: without it the check is skipped.</param>
internal sealed class SetTaskSkillsExecutor(
    ISchedulerService scheduler,
    IScheduledTaskStore store,
    ISkillStore? skills = null) : IToolExecutor
{
    public async Task<ToolInvokeResponse> ExecuteAsync(ToolInvokeRequest request, CancellationToken ct)
    {
        string? name;
        IReadOnlyList<string> names;
        try
        {
            var args = string.IsNullOrWhiteSpace(request.Arguments)
                ? []
                : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(request.Arguments) ?? [];
            name = args.TryGetValue("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            names = ScheduleTaskExecutor.GetOptionalStringList(args, "skills");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return Response(request, $"Invalid arguments: {ex.Message}", isError: true);
        }

        if (string.IsNullOrWhiteSpace(name))
            return Response(request, "Missing required argument: name", isError: true);

        var tasks = await scheduler.ListAsync(ct);
        var task = tasks.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (task is null)
        {
            var known = tasks.Count == 0 ? "none" : string.Join(", ", tasks.Select(t => t.Name));
            return Response(request, $"No scheduled task named '{name}'. Scheduled tasks: {known}.", isError: true);
        }

        var resolved = new List<string>();
        var unknown = new List<string>();
        foreach (var skillName in names)
        {
            if (skills is null)
                resolved.Add(skillName);
            else if (await skills.GetAsync(skillName) is { } skill)
                resolved.Add(skill.Name);
            else
                unknown.Add(skillName);
        }
        if (unknown.Count > 0)
            return Response(request,
                $"No skill named {string.Join(", ", unknown.Select(u => $"'{u}'"))}. Create it first (save_skill) " +
                "or use the exact name from list_skills. Nothing was changed.", isError: true);

        if (!await store.UpdateSkillsAsync(task.Name, resolved))
            return Response(request, $"Could not update the skills of task '{task.Name}'.", isError: true);

        return Response(request, resolved.Count == 0
            ? $"Task '{task.Name}' no longer loads skills of its own. Everything else about it is unchanged."
            : $"Task '{task.Name}' now loads {string.Join(", ", resolved)} on every fire. Everything else about it is unchanged.",
            isError: false);
    }

    private static ToolInvokeResponse Response(ToolInvokeRequest request, string content, bool isError) => new()
    {
        ToolCallId = request.ToolCallId,
        ToolName = request.ToolName,
        Content = content,
        IsError = isError
    };
}
