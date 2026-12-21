namespace RockBot.Ui.Services;

/// <summary>What the edit form holds (app.js's editSchedule): the five fields as typed, before the
/// comparison with the schedule's own values.</summary>
public sealed record ScheduleForm(string Prompt, string Cron, string At, string TimeZone, string Model);

/// <summary>
/// The pure helpers behind the Schedules panel (UI.5a): the card's timing, state and meta line,
/// the zone a next fire shows in, and the fields a PATCH carries — all as the plain client
/// (src/RockBot.Host/ui/app.js at 3d02433, since retired) writes them in scheduleCard, confirmCancel and saveSchedule.
/// </summary>
public static class ScheduleText
{
    /// <summary>The cancel button's first click (app.js's confirmCancel): two clicks, not the
    /// browser's confirm. The button asks again after this long.</summary>
    public const string CancelConfirm = "Cancel? Click again";

    public static readonly TimeSpan CancelConfirmTime = TimeSpan.FromSeconds(4);

    /// <summary>When a schedule fires (app.js's scheduleCard): a cron expression, or once.</summary>
    public static string Timing(Schedule schedule) =>
        schedule.Cron is { } cron ? $"cron '{cron}'" : "one-shot";

    /// <summary>The zone a schedule's next fire shows in (app.js's scheduleCard): the schedule's
    /// own. "local" follows the user, so the browser's zone; an id the server can't find falls
    /// back the same way (app.js's try/catch shows the browser's zone then).</summary>
    public static TimeZoneInfo ZoneOf(string timeZone, TimeZoneInfo browserZone) =>
        timeZone == "local" || !TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone)
            ? browserZone
            : zone;

    /// <summary>A schedule's state (app.js's scheduleCard): what it no longer does, what waits
    /// while it is paused, its next fire, or that it has ended.</summary>
    public static string StateText(Schedule schedule, string next) => !schedule.Enabled
        ? "ended or cancelled"
        : schedule.Paused
            ? next.Length > 0 ? $"paused (next would be {next})" : "paused"
            : next.Length > 0 ? $"next {next}" : "ended";

    /// <summary>The card's meta line (app.js's scheduleCard): the timing, the zone as configured,
    /// the state with the next fire in the schedule's zone, the model and the gate. The gate keeps
    /// app.js's backticks around its id.</summary>
    public static string Meta(Schedule schedule, TimeZoneInfo browserZone)
    {
        var next = schedule.NextFire is { } fire ? ApprovalText.When(fire, ZoneOf(schedule.TimeZone, browserZone)) : "";
        var meta = $"{Timing(schedule)}, {schedule.TimeZone}, {StateText(schedule, next)}";
        if (schedule.Model is { Length: > 0 } model)
            meta += $" · model {model}";
        if (schedule.Gate is { Length: > 0 } gate)
            meta += $" · gate `{gate}`";
        return meta;
    }

    /// <summary>The prompt as the card shows it, capped (app.js's short(s.prompt, 300)).</summary>
    public static string Prompt(Schedule schedule) => ApprovalText.Short(schedule.Prompt, 300);

    /// <summary>The fields a save sends (app.js's saveSchedule): only the ones that changed and
    /// are not empty — a cleared prompt or cron stays as it is, and an "At" always goes when it is
    /// given, making the schedule one-shot. Null when nothing changed: the save then only
    /// reloads.</summary>
    public static ScheduleUpdate? UpdateFrom(Schedule schedule, ScheduleForm form)
    {
        var prompt = form.Prompt.Trim();
        var cron = form.Cron.Trim();
        var at = form.At.Trim();
        var zone = form.TimeZone.Trim();
        var model = form.Model.Trim();
        var update = new ScheduleUpdate(
            Prompt: prompt.Length > 0 && prompt != schedule.Prompt ? prompt : null,
            Cron: cron.Length > 0 && cron != (schedule.Cron ?? "") ? cron : null,
            At: at.Length > 0 ? at : null,
            TimeZone: zone.Length > 0 && zone != schedule.TimeZone ? zone : null,
            Model: model.Length > 0 && model != schedule.Model ? model : null);
        return update.Prompt is null && update.Cron is null && update.At is null
            && update.TimeZone is null && update.Model is null
            ? null
            : update;
    }
}