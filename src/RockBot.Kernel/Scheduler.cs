using Cronos;
using Microsoft.Extensions.Logging;
using RockBot.Kernel.Store;
using RockBot.Kernel.Workspace;

namespace RockBot.Kernel;

/// <summary>
/// Fires due schedules: each fire queues the schedule's prompt in its session and moves its next
/// fire time in one transaction, then wakes the session. Fires missed while the host was down
/// happen once, at start, not once per missed time. A gated schedule runs its gate first (#971).
/// </summary>
public sealed class Scheduler(
    KernelStore store, SessionRunner runner, ILogger<Scheduler> logger, TimeProvider? time = null, ISandbox? sandbox = null, UserLocation? location = null)

{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    /// <summary>The exit code with which a gate says there is nothing new (rb's own codes are 1 to 5), and its time limit.</summary>
    public const int SkipExitCode = 10, GateTimeoutSeconds = 120;

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The first fire of <paramref name="cron"/> after <paramref name="after"/>, in its time zone.</summary>
    public static DateTimeOffset? NextFire(string cron, TimeZoneInfo zone, DateTimeOffset after) =>
        CronExpression.Parse(cron).GetNextOccurrence(after, zone);

    private string? _zone;

    /// <summary>The zone a schedule's stored zone means now: <c>local</c> follows the user (#973).</summary>
    private TimeZoneInfo ZoneOf(string zone) =>
        location?.ZoneOf(zone) ?? TimeZoneInfo.FindSystemTimeZoneById(zone == UserLocation.Local ? "UTC" : zone);

    /// <summary>
    /// When the user's zone changes, each repeating <c>local</c> schedule's next fire moves to the new zone.
    /// A one-shot <c>local</c> schedule keeps the time it was given in the zone of its creation.
    /// </summary>
    private async Task FollowUserAsync(DateTimeOffset now, CancellationToken ct)
    {
        var zone = location?.Zone;
        if (zone is null || zone.Id == _zone)
            return;
        _zone = zone.Id;
        // Also at start, for a move while the Host was down; a fire already due still fires once, as it would have.
        // A paused schedule is left alone: resuming recomputes its next fire anyway (#972).
        foreach (var s in (await store.ListSchedulesAsync(ct)).Where(s => s.Enabled && !s.Paused && s.Cron is not null && s.TimeZone == UserLocation.Local && s.NextFire > now))
        {
            if (NextFire(s.Cron!, zone, now) is { } next && next != s.NextFire)
            {
                await store.SetNextFireAsync(s.Id, next, ct);
                logger.LogInformation("Schedule {ScheduleId} follows the user to {Zone}: next fire {Next:O}", s.Id, zone.Id, next);
            }
        }
    }

    /// <summary>Fires what is due now and returns how many sessions it woke.</summary>
    public async Task<int> FireDueAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        await FollowUserAsync(now, ct);
        // Gates run before the fire's transaction, never inside it: a gate may take minutes.
        // A paused schedule does not fire, so its gate does not run either (#972).
        var gated = new Dictionary<string, string?>();
        foreach (var s in (await store.ListSchedulesAsync(ct)).Where(s => s.Enabled && !s.Paused && s.Gate is not null && s.NextFire <= now))
            gated[s.Id] = await GateAsync(s, ct);
        var (sessions, disabled) = await store.FireDueSchedulesAsync(now, s => s.Cron is null ? null : NextFire(s.Cron, ZoneOf(s.TimeZone), now), gated, ct);
        foreach (var (id, error) in disabled)
            logger.LogError("Schedule {ScheduleId} was disabled: its next fire time could not be computed: {Error}", id, error);
        foreach (var sessionId in sessions)
            runner.Wake(sessionId);
        return sessions.Count;
    }

    /// <summary>The fire's input after its gate, or null to skip. A failing gate is logged, and the model runs, told why.</summary>
    private async Task<string?> GateAsync(ScheduleInfo s, CancellationToken ct)
    {
        string note;
        try
        {
            var r = await (sandbox ?? throw new SandboxException("There is no sandbox.")).ExecAsync(
                s.Gate!, null, GateTimeoutSeconds, new Dictionary<string, string> { ["ROCKBOT_SESSION"] = s.SessionId }, ct);
            var output = r.Stdout.Trim() + (r.StdoutPath is null ? "" : $"\n(full output: {r.StdoutPath})");
            if (r.ExitCode == SkipExitCode && (s.MaxSkips <= 0 || s.Skips < s.MaxSkips))
                return null;
            note = r.ExitCode switch
            {
                0 => $"The gate passed. Its output:\n{output}",
                SkipExitCode => $"The gate found nothing new, but it has skipped {s.Skips} fires in a row, the most allowed, so this one runs. Its output:\n{output}",
                _ => throw new SandboxException(r.TimedOut ? $"it timed out after {GateTimeoutSeconds} s" : $"it exited {r.ExitCode}: {r.Stderr.Trim()}"),
            };
        }
        catch (SandboxException ex)
        {
            logger.LogError("The gate of schedule {ScheduleId} failed: {Error}", s.Id, ex.Message);
            note = $"The gate `{s.Gate}` failed ({ex.Message}), so this fire runs without it.";
        }
        return $"{s.Prompt}\n\n[{note}]";
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await FireDueAsync(ct);
                await Task.Delay(Interval, _time, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Firing due schedules failed; trying again shortly");
                await Task.Delay(Interval, _time, ct).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }
    }
}
