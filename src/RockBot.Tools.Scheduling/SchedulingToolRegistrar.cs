using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RockBot.Host;
using RockBot.Tools;

namespace RockBot.Tools.Scheduling;

/// <summary>
/// Hosted service that registers the scheduling tools with the tool registry at startup.
/// </summary>
internal sealed class SchedulingToolRegistrar(
    IToolRegistry registry,
    ISchedulerService scheduler,
    AgentClock clock,
    ILogger<SchedulingToolRegistrar> logger,
    UserLocationState? userLocation = null,
    ISkillStore? skillStore = null,
    ISavedWispRunner? wispRunner = null,
    IScheduleStore? taskStore = null) : IHostedService
{
    private const string ScheduleSchema = """
        {
          "type": "object",
          "properties": {
            "name": {
              "type": "string",
              "description": "Unique name for the schedule (e.g. 'daily-email-check')"
            },
            "cron": {
              "type": "string",
                "description": "Cron expression. 5-field: 'minute hour day month dow' (e.g. '0 8 * * 1-5'). 6-field with seconds: 'second minute hour day month dow' (e.g. '15 23 14 5 3 *'). For one-time schedules pin every field to the exact target moment — read the current time WITH SECONDS from your system prompt, add the offset, and pin each field. Always use * for day-of-week on one-time schedules."
            },
            "description": {
              "type": "string",
              "description": "What the agent should do when this schedule fires"
            },
            "runOnce": {
              "type": "boolean",
              "description": "Set to true for one-time schedules (reminders, deferred actions). The schedule is automatically deleted after it fires. Omit or set false for recurring schedules."
            },
            "outputFormat": {
              "type": "string",
              "enum": ["plain", "markdown", "rich"],
              "description": "Rendering format the schedule's output is authored for. 'plain' (default) emits plain text. 'markdown' permits headings, tables, code blocks, links. 'rich' additionally permits inline HTML for color and inline SVG for charts — use only for schedules whose audience will read the output in a client that renders HTML (e.g. the Blazor UI). Persists with the schedule; ignored on CLI/text-only clients."
            },
            "skills": {
              "type": "array",
              "items": { "type": "string" },
              "description": "Optional: names of existing skills loaded in full on every fire (with the skills they require), for rules no tool call brings in, such as a briefing format. Domain rules (email, calendar, files) need no entry: they load when the schedule uses that domain's tools."
            }
          },
          "required": ["name", "cron", "description"]
        }
        """;

    // Added to create_schedule only when the agent follows the user's location (#740).
    private const string TimeZoneProperty = """
        {
          "type": "string",
          "description": "Which zone the cron fields are written in: 'local' (follows the user as they travel), 'home' (the user's home zone), or a fixed IANA id such as 'Europe/London'."
        }
        """;

    private const string TimeZoneGuidance = """
        TIME ZONE (required): every schedule is marked 'local' or 'home' (or a fixed IANA id).
          local — tied to the user's own day wherever they are: a morning brief, "remind me at dinner".
          home  — tied to home-office hours or to other people at home.
          One-time relative reminders ("in 20 minutes") use local.
        Write the cron fields in the zone you choose. When the user is away from home, your datetime
        context shows both their current zone and their home zone.
        To change only an existing schedule's zone, use set_schedule_time_zone. Calling create_schedule with
        the same name replaces the whole schedule: pass its current outputFormat (shown by
        list_schedules) or it falls back to plain, and its directive, gate and skills are dropped.
        """;

    private const string SetTimeZoneSchema = """
        {
          "type": "object",
          "properties": {
            "name": {
              "type": "string",
              "description": "Name of the existing schedule"
            },
            "timeZone": {
              "type": "string",
              "description": "'local' (follows the user as they travel), 'home' (the user's home zone), or a fixed IANA id such as 'Europe/London'."
            }
          },
          "required": ["name", "timeZone"]
        }
        """;

    internal const string SetTimeZoneDescription = """
        Change which zone an existing schedule runs in, keeping everything else about it (cron,
        description, output format, directive). The cron fields are not converted: "0 10 * * 1-5"
        moved from home to local still fires at 10:00, now 10:00 wherever the user is.
          local — tied to the user's own day wherever they are: a morning brief, an evening summary.
          home  — tied to home-office hours or to other people at home.
        list_schedules shows each schedule's current zone.
        """;

    /// <summary>The <c>create_schedule</c> parameter schema, with a required <c>timeZone</c> when location is enabled.</summary>
    internal static string BuildScheduleSchema(bool locationEnabled)
    {
        if (!locationEnabled)
            return ScheduleSchema;

        var schema = JsonNode.Parse(ScheduleSchema)!.AsObject();
        schema["properties"]!.AsObject()["timeZone"] = JsonNode.Parse(TimeZoneProperty);
        schema["required"]!.AsArray().Add("timeZone");
        return schema.ToJsonString();
    }

    private const string SetGateSchema = """
        {
          "type": "object",
          "properties": {
            "name": {
              "type": "string",
              "description": "Name of the existing schedule"
            },
            "skill": {
              "type": "string",
              "description": "The skill the saved wisp is attached to"
            },
            "resource": {
              "type": "string",
              "description": "The saved wisp's resource file name on that skill (e.g. 'new-mail.wisp.json')"
            },
            "mode": {
              "type": "string",
              "enum": ["nonEmpty", "changed"],
              "description": "'nonEmpty' (default): run the LLM turn when the wisp returns any results. 'changed': run it only when the results differ from the last run's."
            },
            "maxConsecutiveSkips": {
              "type": "integer",
              "description": "Skipped runs in a row after which the schedule runs anyway (default 6). 0 never forces a run."
            },
            "clear": {
              "type": "boolean",
              "description": "Set true to remove the schedule's gate. skill and resource are then ignored."
            }
          },
          "required": ["name"]
        }
        """;

    internal const string SetGateDescription = """
        Put a saved wisp in front of an existing schedule (or remove it with clear: true). On
        every fire the wisp runs first, with no LLM. When it finds nothing (or, in 'changed' mode,
        nothing different from last time) the schedule's LLM turn is skipped, so a recurring "anything
        new?" check costs almost nothing. When it finds something, the turn runs with the wisp's output
        already in context. The wisp can use {{last_run_at}} (ISO 8601) and {{last_run_date}}
        (yyyy/MM/dd) to fetch only what is new since the last fire. A failed wisp lets the turn run;
        so does the run after maxConsecutiveSkips skips. Everything else about the schedule is kept.
        """;

    private const string SetSkillsSchema = """
        {
          "type": "object",
          "properties": {
            "name": {
              "type": "string",
              "description": "Name of the existing schedule"
            },
            "skills": {
              "type": "array",
              "items": { "type": "string" },
              "description": "Names of existing skills to load in full on every fire. Empty clears the list."
            }
          },
          "required": ["name"]
        }
        """;

    internal const string SetSkillsDescription = """
        Set the skills an existing schedule loads in full on every fire (with the skills they
        require), for rules no tool call brings in, such as a briefing's format. Domain rules (email,
        calendar, files) need no entry: they load when the schedule uses that domain's tools. Replaces
        the whole list; pass an empty list to clear it. Everything else about the schedule is kept.
        """;

    private const string CancelSchema = """
        {
          "type": "object",
          "properties": {
            "name": {
              "type": "string",
              "description": "Name of the schedule to cancel"
            }
          },
          "required": ["name"]
        }
        """;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var locationEnabled = userLocation is not null;

        registry.Register(new ToolRegistration
        {
            Name = "create_schedule",
            Description = locationEnabled ? ScheduleDescription + "\n\n" + TimeZoneGuidance : ScheduleDescription,
            ParametersSchema = BuildScheduleSchema(locationEnabled),
            Source = "scheduling"
        }, new CreateScheduleExecutor(scheduler, clock, locationEnabled));
        logger.LogInformation("Registered scheduling tool: create_schedule");

        registry.Register(new ToolRegistration
        {
            Name = "cancel_schedule",
            Description = "Cancel and remove a schedule by name.",
            ParametersSchema = CancelSchema,
            Source = "scheduling"
        }, new CancelScheduleExecutor(scheduler));
        logger.LogInformation("Registered scheduling tool: cancel_schedule");

        registry.Register(new ToolRegistration
        {
            Name = "list_schedules",
            Description = "List all current schedules with their cron expressions and descriptions.",
            ParametersSchema = null,
            Source = "scheduling"
        }, new ListSchedulesExecutor(scheduler, clock, locationEnabled));
        logger.LogInformation("Registered scheduling tool: list_schedules");

        // #848. It writes the gate through the schedule store, which AddScheduling always registers.
        if (taskStore is not null)
        {
            registry.Register(new ToolRegistration
            {
                Name = "set_schedule_gate",
                Description = SetGateDescription,
                ParametersSchema = SetGateSchema,
                Source = "scheduling"
            }, new SetScheduleGateExecutor(scheduler, taskStore, skillStore, wispRunner));
            logger.LogInformation("Registered scheduling tool: set_schedule_gate");

            // #910: change a schedule's skills without re-scheduling it (which drops directive and gate).
            registry.Register(new ToolRegistration
            {
                Name = "set_schedule_skills",
                Description = SetSkillsDescription,
                ParametersSchema = SetSkillsSchema,
                Source = "scheduling"
            }, new SetScheduleSkillsExecutor(scheduler, taskStore, skillStore));
            logger.LogInformation("Registered scheduling tool: set_schedule_skills");
        }

        if (locationEnabled)
        {
            registry.Register(new ToolRegistration
            {
                Name = "set_schedule_time_zone",
                Description = SetTimeZoneDescription,
                ParametersSchema = SetTimeZoneSchema,
                Source = "scheduling"
            }, new SetScheduleTimeZoneExecutor(scheduler, clock));
            logger.LogInformation("Registered scheduling tool: set_schedule_time_zone");
        }

        return Task.CompletedTask;
    }

    internal const string ScheduleDescription = """
                Create a one-time or recurring schedule. When the schedule fires, the agent executes the
                description and the response is shown to the user.

                TWO CRON FORMATS:
                  5-field (minute resolution): minute hour day month day-of-week
                    Example recurring: "0 8 * * 1-5" = weekdays at 8 AM
                  6-field (second resolution): second minute hour day month day-of-week
                    Example recurring: "*/10 * * * * *" = every 10 seconds

                ONE-TIME SCHEDULES — pin all fields to the exact target moment.
                Your system prompt contains the CURRENT date and time including seconds.
                Add the requested offset to get the target, then pin each field.

                Example — user says "say hello in 30 seconds", current time is 14:22:45 on March 5:
                  Target = 14:23:15 → 6-field cron: "15 23 14 5 3 *"
                  (second=15, minute=23, hour=14, day=5, month=3, day-of-week=*)

                Example — user says "remind me in 2 minutes", current time is 14:22 on March 5:
                  Target = 14:24 → 5-field cron: "24 14 5 3 *"
                  (minute=24, hour=14, day=5, month=3, day-of-week=*)

                Always set day-of-week to * for one-time schedules to avoid AND-logic issues.
                Set runOnce=true for one-time schedules so they are automatically removed after firing.
                """;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
