using System.Text;
using RockBot.Host;
using RockBot.Tools;

namespace RockBot.Tools.Scheduling;

/// <summary>
/// Executes the <c>list_schedules</c> tool: returns all current schedules.
/// </summary>
/// <param name="locationEnabled">
/// When true each task also shows its zone, its next fire time in that zone, its output format and
/// whether it runs once.
/// </param>
internal sealed class ListSchedulesExecutor(ISchedulerService scheduler, AgentClock clock, bool locationEnabled = false)
    : IToolExecutor
{
    public async Task<ToolInvokeResponse> ExecuteAsync(ToolInvokeRequest request, CancellationToken ct)
    {
        try
        {
            var now = clock.Now;
            var tasks = await scheduler.ListAsync(ct);

            string content;
            if (tasks.Count == 0)
            {
                content = $"No schedules. Current time: {now:yyyy-MM-dd HH:mm:ss} ({clock.Zone.Id})";
            }
            else
            {
                var sb = new StringBuilder();
                sb.AppendLine($"Current time: {now:yyyy-MM-dd HH:mm:ss} ({clock.Zone.Id})");
                sb.AppendLine($"Schedules ({tasks.Count}):");
                sb.AppendLine();
                foreach (var task in tasks)
                {
                    var next = scheduler.GetNextOccurrence(task);
                    sb.AppendLine($"**{task.Name}**");
                    sb.AppendLine($"  Cron: `{task.CronExpression}`");
                    if (locationEnabled)
                    {
                        var zone = clock.ResolveZone(task.TimeZone);
                        sb.AppendLine($"  Time zone: {CreateScheduleExecutor.DescribeZone(task.TimeZone, zone)}");
                        // What create_schedule needs to re-create the task without losing anything.
                        sb.AppendLine($"  Output format: {CreateScheduleExecutor.DescribeOutputFormat(task.ClientCapabilities)}");
                        if (task.RunOnce)
                            sb.AppendLine("  Run once: yes");
                        if (next.HasValue)
                            sb.AppendLine($"  Next fire: {TimeZoneInfo.ConvertTime(next.Value, zone):yyyy-MM-dd HH:mm:ss} ({zone.Id}){(next.Value < now ? " ⚠️ OVERDUE" : "")}");
                    }
                    else if (next.HasValue)
                        sb.AppendLine($"  Next fire: {next.Value:yyyy-MM-dd HH:mm:ss} ({clock.Zone.Id}){(next.Value < now ? " ⚠️ OVERDUE" : "")}");

                    if (!next.HasValue)
                        sb.AppendLine($"  Next fire: none (cron has no future occurrence — the schedule will be removed)");
                    sb.AppendLine($"  Description: {task.Description}");
                    if (task.Gate is { } gate)
                        sb.AppendLine($"  Gate: {DescribeGate(gate)}");
                    if (task.Skills is { Count: > 0 } taskSkills)
                        sb.AppendLine($"  Skills: {string.Join(", ", taskSkills)}");
                    var createdLocal = TimeZoneInfo.ConvertTime(task.CreatedAt, clock.Zone);
                    sb.AppendLine($"  Created: {createdLocal:yyyy-MM-dd HH:mm:ss} ({clock.Zone.Id})");
                    if (task.LastFiredAt.HasValue)
                    {
                        var firedLocal = TimeZoneInfo.ConvertTime(task.LastFiredAt.Value, clock.Zone);
                        sb.AppendLine($"  Last fired: {firedLocal:yyyy-MM-dd HH:mm:ss} ({clock.Zone.Id})");
                    }
                    sb.AppendLine();
                }
                content = sb.ToString().TrimEnd();
            }

            return new ToolInvokeResponse
            {
                ToolCallId = request.ToolCallId,
                ToolName = request.ToolName,
                Content = content,
                IsError = false
            };
        }
        catch (Exception ex)
        {
            return new ToolInvokeResponse
            {
                ToolCallId = request.ToolCallId,
                ToolName = request.ToolName,
                Content = $"Failed to list schedules: {ex.Message}",
                IsError = true
            };
        }
    }

    /// <summary>One line for a task's gate (#848): the wisp, when it lets the turn run, and the skip count.</summary>
    internal static string DescribeGate(ScheduleGate gate)
    {
        var mode = gate.Mode == ScheduleGateMode.Changed ? "changed" : "nonEmpty";
        var limit = gate.MaxConsecutiveSkips > 0 ? $"/{gate.MaxConsecutiveSkips}" : "";
        var by = string.IsNullOrWhiteSpace(gate.EnabledBy) ? "" : $", set by {gate.EnabledBy}";
        return $"wisp {gate.Target} (mode {mode}; skipped {gate.ConsecutiveSkips}{limit} in a row{by})";
    }
}
