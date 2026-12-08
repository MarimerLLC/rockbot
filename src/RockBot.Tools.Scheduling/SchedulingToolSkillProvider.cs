using RockBot.Host;
using RockBot.Tools;

namespace RockBot.Tools.Scheduling;

/// <summary>
/// Provides the agent with a usage guide for the scheduling tools.
/// Registered automatically when <c>AddSchedulingTools()</c> is called.
/// </summary>
/// <param name="userLocation">
/// Present when the agent follows the user's location (#740); the guide then also covers schedule
/// time zones and <c>set_schedule_time_zone</c>. Without it the guide is unchanged.
/// </param>
internal sealed class SchedulingToolSkillProvider(UserLocationState? userLocation = null) : IToolSkillProvider
{
    public string Name => "scheduling";

    /// <inheritdoc/>
    public IReadOnlyList<string> ToolNames =>
        ["create_schedule", "cancel_schedule", "list_schedules", "set_schedule_gate", "set_schedule_time_zone", "set_schedule_skills"];

    public string Summary => userLocation is null
        ? "Create one-time or recurring schedules with cron expressions (create_schedule, cancel_schedule, list_schedules, set_schedule_gate)."
        : "Create one-time or recurring schedules with cron expressions, each in the user's local or home time zone (create_schedule, cancel_schedule, list_schedules, set_schedule_gate, set_schedule_time_zone).";

    public string GetDocument() => userLocation is null ? Document : LocationDocument;

    internal const string ZoneAnchor = "Timing is evaluated in the agent's configured timezone.";
    internal const string ToolsAnchor = "## Cron Expression Format";

    private const string ZoneText = """
        Each schedule's cron is read in its own time zone: `local`, `home`, or a fixed IANA id
        (see **Time Zones** below).
        """;

    private const string TimeZoneSection = """
        ### set_schedule_time_zone
        Change only the zone an existing schedule runs in. Everything else is kept: cron,
        description, output format, directive.

        ```
        set_schedule_time_zone(name: "daily-operational-brief", timeZone: "local")
        ```

        The cron fields are not converted: a `0 10 * * 1-5` schedule moved from home to local
        still fires at 10:00, now 10:00 wherever the user is.


        ## Time Zones

        The user's phone reports their location, so they have a **home** zone (the configured
        one) and a **current** zone that follows them. Your datetime context shows the current
        zone, and also names the home zone while they are away.

        Every schedule is marked with the zone its cron is read in, and `create_schedule` requires
        `timeZone`. The examples in this guide leave it out for brevity.

        | timeZone        | Runs on                         | Use for                                        |
        |-----------------|---------------------------------|------------------------------------------------|
        | `local`         | wherever the user currently is  | their own day: morning brief, evening summary, "remind me at dinner", one-time relative reminders |
        | `home`          | the user's home zone            | home-office hours, other people at home, cost guards and digests tied to home |
        | IANA id         | that zone, always               | an event in a specific place ("9am London time") |

        Schedules created before zones existed have none; they run on home time and
        `list_schedules` shows them as `home`.

        A one-time `local` schedule is pinned to the zone the user is in when you schedule it, so
        "remind me in 2 hours" can't drift if they cross a border meanwhile.

        **Changing a schedule:** use `set_schedule_time_zone` to change only its zone. Calling
        `create_schedule` with the same name replaces the whole schedule, so pass everything again:
        `list_schedules` shows each schedule's output format and whether it runs once. A
        replaced schedule loses its directive, gate and skills.


        """;

    internal static readonly string LocationDocument = Document
        .Replace("Four tools let you", "Five tools let you")
        .Replace(ZoneAnchor, ZoneText.TrimEnd())
        .Replace(ToolsAnchor, TimeZoneSection + ToolsAnchor);

    internal const string Document =
        """
        # Scheduling Tools Guide

        Four tools let you create, inspect, and remove schedules that fire automatically
        on a cron schedule. Schedules can be one-time (fire once at a specific moment) or
        recurring (fire on a repeating pattern). When a schedule fires, the agent executes
        the description and sends the response to the user.


        ## Available Tools

        ### create_schedule
        Create or replace a schedule.

        **Parameters**
        - `name` (string, required) — Unique identifier for the schedule. Use short,
          descriptive slugs: `daily-email-check`, `weekly-report`, `remind-at-2pm`.
        - `cron` (string, required) — Cron expression defining when the schedule fires.
          See **Cron Expression Format** below.
        - `description` (string, required) — What the agent should do when this schedule
          fires. Write it as a clear, self-contained instruction.

        ```
        create_schedule(
          name: "daily-email-check",
          cron: "0 8 * * 1-5",
          description: "Check my inbox and summarise any unread emails from the past 24 hours."
        )
        ```

        If a schedule with the same name already exists it is replaced — useful for
        updating the schedule or description without cancelling first.


        ### cancel_schedule
        Remove a schedule so it no longer fires.

        ```
        cancel_schedule(name: "daily-email-check")
        ```


        ### list_schedules
        Show all active schedules with their cron expressions, descriptions,
        creation time, and last-fired time.

        ```
        list_schedules()
        ```


        ### set_schedule_gate
        Put a saved wisp in front of a recurring schedule so a run that would find nothing new
        costs almost nothing. On every fire the wisp runs first, with no LLM. If it returns no
        results the schedule's LLM turn is skipped; if it finds something, the turn runs with the
        wisp's output already in context (use it; don't fetch the same data again).

        ```
        set_schedule_gate(name: "weekly-inbox-sweep", skill: "inbox-sweep", resource: "new-mail.wisp.json")
        set_schedule_gate(name: "weekly-inbox-sweep", clear: true)
        ```

        - `mode`: `nonEmpty` (default) runs the turn when there are any results; `changed`
          runs it only when they differ from the last run's.
        - The wisp can use `{{last_run_at}}` (ISO 8601) and `{{last_run_date}}` (`yyyy/MM/dd`),
          filled from the schedule's last fire, to fetch only what is new.
        - A failed wisp lets the turn run, and so does the run after `maxConsecutiveSkips`
          (default 6) skips in a row.
        - The dream cycle may switch a gate on by itself, but only for a wisp that only reads.
        - `create_schedule` with the same name replaces the schedule and drops its gate.


        ## Cron Expression Format

        Two formats are supported:

        ### 5-field (minute resolution)

        ```
        ┌───────────── minute (0–59)
        │ ┌─────────── hour (0–23)
        │ │ ┌───────── day of month (1–31)
        │ │ │ ┌─────── month (1–12 or JAN–DEC)
        │ │ │ │ ┌───── day of week (0–6, Sun=0, or SUN–SAT)
        │ │ │ │ │
        * * * * *
        ```

        ### 6-field (second resolution — leading seconds field)

        ```
        ┌─────────────── second (0–59)
        │ ┌───────────── minute (0–59)
        │ │ ┌─────────── hour (0–23)
        │ │ │ ┌───────── day of month (1–31)
        │ │ │ │ ┌─────── month (1–12)
        │ │ │ │ │ ┌───── day of week (0–6, Sun=0)
        │ │ │ │ │ │
        * * * * * *
        ```

        Timing is evaluated in the agent's configured timezone.

        ### Common Patterns

        | Expression          | Format | Meaning                             |
        |---------------------|--------|-------------------------------------|
        | `0 8 * * 1-5`      | 5-field | Weekdays at 8:00 AM                |
        | `0 9 * * *`        | 5-field | Every day at 9:00 AM               |
        | `0 17 * * 5`       | 5-field | Fridays at 5:00 PM                 |
        | `0 12 1 * *`       | 5-field | 1st of each month at noon          |
        | `*/15 * * * *`     | 5-field | Every 15 minutes                   |
        | `0 8,12,17 * * 1-5`| 5-field | Weekdays at 8 AM, noon, and 5 PM   |
        | `0 0 9 * * *`      | 6-field | Every day at 9:00:00 AM            |
        | `30 * * * * *`     | 6-field | Every minute at :30 seconds        |
        | `*/10 * * * * *`   | 6-field | Every 10 seconds                   |

        ### Special Values

        - `*` — every value
        - `*/n` — every nth value (e.g. `*/5` every 5 units)
        - `n-m` — range (e.g. `1-5` Mon–Fri)
        - `n,m` — list (e.g. `8,12,17` at hours 8, 12, and 17)


        ## One-Time Schedules

        To fire once at a specific future time, pin all fields to that exact moment
        and set `runOnce: true` — the schedule is automatically deleted after it fires.

        **Example:** Current time is 14:22:10 on March 5. User says "remind me in 2 minutes."
        Target = 14:24. Use 5-field: `24 14 5 3 *`, `runOnce: true`

        **Example:** Current time is 14:22:45 on March 5. User says "do this in 30 seconds."
        Target = 14:23:15. Use 6-field: `15 23 14 5 3 *`, `runOnce: true`

        **Example:** User says "remind me at 3 PM today" and today is March 5.
        Use 5-field: `0 15 5 3 *`, `runOnce: true`

        Always set `runOnce: true` for one-time schedules. Schedules without `runOnce` stay
        and re-fire on their next occurrence (which may be a year away).


        ## Relative-Time Requests

        When the user says "in X minutes/seconds/hours":
        1. Read the current time from your system prompt.
        2. Add the offset to compute the target datetime.
        3. Choose 5-field for minute-or-greater offsets, 6-field for second-level.
        4. Pin the target fields; use `*` for day-of-week to avoid the AND logic trap.

        ⚠️ **AND logic trap**: When both day-of-month AND day-of-week are specified
        (not `*`), most cron libraries require BOTH to match. Always set day-of-week
        to `*` for one-time schedules unless you specifically want a weekday constraint.


        ## Schedule Descriptions — Best Practices

        The description is the agent's instruction when the schedule fires. Write it as a
        clear, self-contained action:

        **Good:**
        - "Say hello to the user."
        - "Check my inbox for unread emails from the past 24 hours and summarise them."
        - "Search for the latest AI news and write a brief digest."

        **Too vague:**
        - "Check email" (what should I do with it?)
        - "Do morning tasks" (which tasks?)


        ## Alerting

        A schedule's result is shown in the user's scheduled session, which they read when they open
        RockBot. When the user wants to be interrupted, say so in the description ("…and alert me
        if the build failed"): the run then calls `notify_user`, which reaches their phone or chat
        app. A run notifies only when its description asks it to, and only for what it names; the
        rest of the result stays in the session.

        **Good:** "Check last night's build; if it failed, alert me with the failing step."


        ## Rules for the Work vs. Rules for the Schedule

        Keep the description (and the directive a schedule builds up) about this schedule: when it
        runs, what it does in what order, what it reports. How to handle a kind of work — which
        email matters, how to file it — belongs in that domain's skill (e.g. `email-handling`),
        which loads whenever a run uses that work's tools, in this schedule and everywhere else.

        For rules no tool call brings in (a briefing's format, say), pass `skills` to
        `create_schedule` (or `set_schedule_skills` for an existing schedule, which keeps its directive and
        gate): those skills load in full on every
        fire. `list_schedules` shows them.


        ## Persistence

        Schedules survive agent restarts — stored on disk and reloaded automatically.
        Missed runs are not back-filled; the schedule fires at its next scheduled occurrence.


        ## Workflow Examples

        **Recurring — weekday morning briefing:**
        ```
        create_schedule(
          name: "morning-calendar-check",
          cron: "0 8 * * 1-5",
          description: "Check my calendar for today's events and summarise what's coming up."
        )
        ```

        **One-time — reminder in 5 minutes (current time 09:17, day 5, month 3):**
        ```
        create_schedule(
          name: "five-min-reminder",
          cron: "22 9 5 3 *",
          description: "Remind the user that 5 minutes have passed."
        )
        ```

        **One-time — in 45 seconds (current time 09:17:20, day 5, month 3):**
        ```
        create_schedule(
          name: "quick-ping",
          cron: "5 18 9 5 3 *",
          description: "Say hello to the user."
        )
        ```
        """;
}
