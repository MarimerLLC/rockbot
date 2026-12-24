using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Cronos;
using RockBot.Kernel.Store;

namespace RockBot.Kernel;

/// <summary>An id that is not that of an active schedule: it never existed, or it has ended or been cancelled.</summary>
public sealed class ScheduleNotFoundException(string id) : InvalidOperationException($"There is no active schedule '{id}'.");

/// <summary>
/// What the <c>schedule</c> tool, the Host's endpoints and the CLI do with schedules (#972): create,
/// update, pause, resume, list, gate and cancel. One implementation, so all three behave the same.
/// Bad input throws <see cref="InvalidOperationException"/> carrying the message to show the user;
/// an id that is not an active schedule throws <see cref="ScheduleNotFoundException"/>, which extends it.
/// </summary>
public sealed partial class ScheduleCommands(KernelStore store, IModelCatalog models, UserLocation location, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Creates a schedule and its own session; the caller's session is its parent, its model the default.</summary>
    public async Task<string> CreateAsync(
        SessionInfo caller, string? prompt, string? cron, string? at, string? timeZone, string? model, string? gate,
        int? maxSkips, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            throw new InvalidOperationException("create needs a prompt.");
        if ((cron is null) == (at is null))
            throw new InvalidOperationException("create needs either cron or at, not both.");
        var zoneId = string.IsNullOrWhiteSpace(timeZone) ? location.Home.Id : ZoneId(timeZone);
        var zone = location.ZoneOf(zoneId);
        var alias = KernelTools.CheckModel(models, model ?? caller.Model);

        var now = _time.GetUtcNow();
        DateTimeOffset? next;
        if (cron is not null)
        {
            next = Next(cron, zone, now);
            if (next is null)
                throw new InvalidOperationException($"'{cron}' never fires.");
        }
        else
        {
            next = ParseAt(at!, zone);
            if (next <= now)
                throw new InvalidOperationException($"{Local(next.Value, zone)} is in the past.");
        }

        var id = $"schedule-{Guid.NewGuid().ToString("N")[..8]}";
        await store.CreateScheduleAsync(new ScheduleInfo(id, id, cron, zoneId, prompt, next, true,
            string.IsNullOrWhiteSpace(gate) ? null : gate, maxSkips ?? 6), alias, caller.Id, ct);
        return $"Created {id}; it next fires {Local(next.Value, zone)}.";
    }

    /// <summary>
    /// Changes a schedule in place, keeping its id and its session's history (#972). What is omitted stays
    /// as it is; a whitespace-only prompt, time zone, model or gate counts as omitted. <paramref name="cron"/>
    /// makes it repeating and <paramref name="at"/> one-shot, validated as create validates; giving both, or
    /// nothing at all, is an error. A zone alone recomputes a repeating schedule's next fire in the new zone;
    /// a one-shot's needs <paramref name="at"/> too. A gate, when given, is set as the gate action sets it,
    /// resetting the skips. A paused schedule stays paused.
    /// </summary>
    public async Task<string> UpdateAsync(
        string id, string? prompt, string? cron, string? at, string? timeZone, string? model, string? gate,
        int? maxSkips, CancellationToken ct = default)
    {
        var schedule = await store.GetScheduleAsync(id, ct) ?? throw new ScheduleNotFoundException(id);
        var promptGiven = !string.IsNullOrWhiteSpace(prompt);
        var cronGiven = cron is not null;
        var atGiven = at is not null;
        var zoneGiven = !string.IsNullOrWhiteSpace(timeZone);
        var modelGiven = !string.IsNullOrWhiteSpace(model);
        var gateGiven = !string.IsNullOrWhiteSpace(gate);
        if (!promptGiven && !cronGiven && !atGiven && !zoneGiven && !modelGiven && !gateGiven && maxSkips is null)
            throw new InvalidOperationException("update needs at least one of prompt, cron, at, time_zone, model, gate.");
        if (cronGiven && atGiven)
            throw new InvalidOperationException("update needs either cron or at, not both.");

        var zoneId = schedule.TimeZone;
        var newCron = schedule.Cron;
        var nextFire = schedule.NextFire;
        if (cronGiven || atGiven || zoneGiven)
        {
            if (zoneGiven)
                zoneId = ZoneId(timeZone!);
            var zone = location.ZoneOf(zoneId);
            var now = _time.GetUtcNow();
            if (cronGiven)
            {
                nextFire = Next(cron!, zone, now);
                if (nextFire is null)
                    throw new InvalidOperationException($"'{cron}' never fires.");
                newCron = cron;
            }
            else if (atGiven)
            {
                var when = ParseAt(at!, zone);
                if (when <= now)
                    throw new InvalidOperationException($"{Local(when, zone)} is in the past.");
                nextFire = when;
                newCron = null;
            }
            else if (newCron is { } existing)
            {
                nextFire = Next(existing, zone, now);
                if (nextFire is null)
                    throw new InvalidOperationException($"'{existing}' never fires.");
            }
            else
                throw new InvalidOperationException("Changing a one-shot schedule's time zone needs `at` too.");
        }

        if (modelGiven)
            await store.SetSessionModelAsync(schedule.SessionId, KernelTools.CheckModel(models, model!), ct);
        if (gateGiven)
            await store.SetScheduleGateAsync(id, gate, maxSkips ?? schedule.MaxSkips, ct);
        else if (maxSkips is { } max)
            await store.SetScheduleMaxSkipsAsync(id, max, ct);
        if (promptGiven || cronGiven || atGiven || zoneGiven)
            await store.UpdateScheduleAsync(id, promptGiven ? prompt! : schedule.Prompt, newCron, zoneId, nextFire, ct);
        return schedule.Paused
            ? $"Updated {id}; it is paused."
            : $"Updated {id}; it next fires {Local(nextFire!.Value, location.ZoneOf(zoneId))}.";
    }

    /// <summary>Lists every schedule, ended ones included: when each fires, its state, its gate and its prompt.</summary>
    public async Task<string> ListAsync(CancellationToken ct = default)
    {
        var schedules = await store.ListSchedulesAsync(ct);
        if (schedules.Count == 0)
            return "There are no schedules.";
        var text = new StringBuilder();
        foreach (var s in schedules)
        {
            var zone = location.ZoneOf(s.TimeZone);
            var when = (s.Cron is null ? "once" : $"cron '{s.Cron}'") + (s.TimeZone == UserLocation.Local ? " in the user's local time" : "");
            var state = !s.Enabled ? "ended or cancelled"
                : s.Paused ? (s.NextFire is { } paused ? $"paused (next would be {Local(paused, zone)})" : "paused")
                : s.NextFire is { } next ? $"next {Local(next, zone)}" : "ended";
            var model = s.Model is null ? "" : $", model {models.NameOf(s.Model)}";
            var prompt = s.Prompt.Length > 120 ? s.Prompt[..120] + "…" : s.Prompt;
            var gated = s.Gate is null ? "" : $", gate `{s.Gate}` (skipped {s.Skips} in a row, max {(s.MaxSkips > 0 ? s.MaxSkips.ToString() : "none")})";
            text.AppendLine($"- {s.Id}: {when}, {state}{model}{gated}: {prompt.ReplaceLineEndings(" ")}");
        }
        return text.ToString().TrimEnd();
    }

    /// <summary>Pauses a schedule: it stops firing until resumed. Pausing an already paused schedule changes nothing.</summary>
    public async Task<string> PauseAsync(string id, CancellationToken ct = default)
    {
        if (!await store.PauseScheduleAsync(id, ct))
            throw new ScheduleNotFoundException(id);
        return $"Paused {id}.";
    }

    /// <summary>
    /// Resumes a paused schedule: its skips reset, and its next fire is recomputed from now — the fires it
    /// missed while paused are not caught up. A one-shot whose time has passed needs a new <c>at</c> first.
    /// </summary>
    public async Task<string> ResumeAsync(string id, CancellationToken ct = default)
    {
        var schedule = await store.GetScheduleAsync(id, ct) ?? throw new ScheduleNotFoundException(id);
        if (!schedule.Paused)
            throw new InvalidOperationException($"Schedule '{id}' is not paused.");
        var zone = location.ZoneOf(schedule.TimeZone);
        var now = _time.GetUtcNow();
        DateTimeOffset next;
        if (schedule.Cron is { } cron)
        {
            var following = Next(cron, zone, now);
            if (following is null)
                throw new InvalidOperationException($"'{cron}' never fires.");
            next = following.Value;
        }
        else if (schedule.NextFire is { } when && when > now)
            next = when;
        else
            throw new InvalidOperationException($"{id}'s time has passed; give it a new `at` with update, then resume.");
        await store.ResumeScheduleAsync(id, next, ct);
        return $"Resumed {id}; it next fires {Local(next, zone)}.";
    }

    /// <summary>Sets or clears a schedule's gate, resetting its skips; a whitespace-only gate clears it.</summary>
    public async Task<string> GateAsync(string id, string? gate, int? maxSkips, CancellationToken ct = default)
    {
        if (!await store.SetScheduleGateAsync(id, string.IsNullOrWhiteSpace(gate) ? null : gate, maxSkips ?? 6, ct))
            throw new ScheduleNotFoundException(id);
        return string.IsNullOrWhiteSpace(gate) ? $"Removed the gate of {id}." : $"Set the gate of {id}.";
    }

    /// <summary>Cancels a schedule: it never fires again. Its session and its history stay.</summary>
    public async Task<string> CancelAsync(string id, CancellationToken ct = default)
    {
        if (!await store.CancelScheduleAsync(id, ct))
            throw new ScheduleNotFoundException(id);
        return $"Cancelled {id}.";
    }

    /// <summary>The zone id a schedule stores: <c>local</c> as given, else a known IANA id.</summary>
    private string ZoneId(string timeZone)
    {
        var zoneId = timeZone.Trim();
        if (zoneId.Equals(UserLocation.Local, StringComparison.OrdinalIgnoreCase))
            return UserLocation.Local;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out _))
            throw new InvalidOperationException($"Unknown time zone '{zoneId}'.");
        return zoneId;
    }

    /// <summary>The first fire of <paramref name="cron"/> after <paramref name="now"/>, or the message why it is not valid.</summary>
    private static DateTimeOffset? Next(string cron, TimeZoneInfo zone, DateTimeOffset now)
    {
        try
        {
            return Scheduler.NextFire(cron, zone, now);
        }
        catch (CronFormatException ex)
        {
            throw new InvalidOperationException($"'{cron}' is not a valid cron expression: {ex.Message}");
        }
    }

    /// <summary>A time with an offset or Z as given; one without, in <paramref name="zone"/>.</summary>
    private static DateTimeOffset ParseAt(string at, TimeZoneInfo zone)
    {
        if (HasOffset().IsMatch(at.Trim()) && DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
            return exact;
        if (!DateTime.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            throw new InvalidOperationException($"'{at}' is not a date and time.");
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    private static string Local(DateTimeOffset when, TimeZoneInfo zone) =>
        $"{TimeZoneInfo.ConvertTime(when, zone):yyyy-MM-dd HH:mm} ({zone.Id})";

    [GeneratedRegex(@"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex HasOffset();
}
