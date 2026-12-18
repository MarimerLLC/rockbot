using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Cronos;
using Microsoft.Extensions.AI;
using RockBot.Kernel.Store;

namespace RockBot.Kernel;

/// <summary>The <c>spawn</c> and <c>schedule</c> tools.</summary>
public static partial class KernelTools
{
    /// <param name="runner">Resolved on first use: the runner depends on the loop, which holds these tools.</param>
    public static IEnumerable<AIFunction> Create(
        KernelStore store, IModelCatalog models, Func<SessionRunner> runner, KernelOptions options, TimeProvider? time = null,
        UserLocation? location = null)
    {
        time ??= TimeProvider.System;
        location ??= new UserLocation(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<UserLocation>.Instance);
        return
        [
            AIFunctionFactory.Create(
                async (
                    AIFunctionArguments arguments,
                    [Description("What the background run should do. It starts with no other context, so say everything it needs.")] string prompt,
                    [Description("Model alias for the run. Default: this session's model.")] string? model = null,
                    CancellationToken ct = default) =>
                {
                    var caller = ToolSet.SessionOf(arguments);
                    var alias = CheckModel(models, model ?? caller.Model);
                    var id = $"run-{Guid.NewGuid().ToString("N")[..8]}";
                    await store.GetOrCreateSessionAsync(id, SessionKinds.Run, alias, caller.Id, ct);
                    // A run the user started passes that on, so its watches quote the user (phase 3 plan, Instructions).
                    var inputs = ToolSet.InputsOf(arguments);
                    var kind = inputs.Contains(InputKinds.User) || inputs.Contains(InputKinds.UserTask) ? InputKinds.UserTask : InputKinds.Task;
                    await runner().SubmitAsync(id, kind, prompt, ct);
                    KernelDiagnostics.Spawned(alias);
                    return $"Started background run {id} on model '{alias}'. Its outcome will arrive in this session as an event.";
                },
                "spawn",
                "Start a background run: a separate session that works on the prompt while this one goes on."),

            AIFunctionFactory.Create(
                async (
                    AIFunctionArguments arguments,
                    [Description("create, list, gate (set, change or clear the gate of an existing schedule) or cancel.")] string action,
                    [Description("create: what to do each time it fires. It starts with no other context, so say everything it needs.")] string? prompt = null,
                    [Description("create: a 5-field cron expression, for a repeating schedule.")] string? cron = null,
                    [Description("create: a date and time to fire once, e.g. 2026-12-24T09:00.")] string? at = null,
                    [Description("create: IANA time zone for cron and at, or local: follow the user's current zone, from their phone's location (a repeating schedule moves when they travel). Default: the user's home time zone.")] string? time_zone = null,
                    [Description("create: model alias. Default: this session's model.")] string? model = null,
                    [Description("create or gate, optional: a shell command run in the workspace before each fire; gate without it clears it. Exit 0: the model runs, with its output. Exit 10: nothing new, the model is not called.")] string? gate = null,
                    [Description("create or gate: with a gate, how many fires in a row it may skip before one runs anyway (0: no limit). Default: 6.")] int max_skips = 6,
                    [Description("gate or cancel: the schedule's id.")] string? id = null,
                    CancellationToken ct = default) => action switch
                {
                    "create" => await CreateAsync(store, models, location, time, ToolSet.SessionOf(arguments), prompt, cron, at, time_zone, model, gate, max_skips, ct),
                    "list" => await ListAsync(store, location, ct),
                    "gate" => await store.SetScheduleGateAsync(id ?? "", string.IsNullOrWhiteSpace(gate) ? null : gate, max_skips, ct)
                        ? string.IsNullOrWhiteSpace(gate) ? $"Removed the gate of {id}." : $"Set the gate of {id}."
                        : throw new InvalidOperationException($"There is no active schedule '{id}'."),
                    "cancel" => await store.CancelScheduleAsync(id ?? "", ct)
                        ? $"Cancelled {id}."
                        : throw new InvalidOperationException($"There is no active schedule '{id}'."),
                    _ => throw new InvalidOperationException($"Unknown action '{action}': use create, list, gate or cancel."),
                },
                "schedule",
                "Create, list, gate or cancel schedules. Each schedule fires its prompt into its own persistent session; its replies go to the user's notification feed, not their phone (that takes notify_user)."),
        ];
    }

    private static async Task<string> CreateAsync(
        KernelStore store, IModelCatalog models, UserLocation location, TimeProvider time, SessionInfo caller,
        string? prompt, string? cron, string? at, string? timeZone, string? model, string? gate, int maxSkips, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            throw new InvalidOperationException("create needs a prompt.");
        if ((cron is null) == (at is null))
            throw new InvalidOperationException("create needs either cron or at, not both.");
        var zoneId = string.IsNullOrWhiteSpace(timeZone) ? location.Home.Id : timeZone.Trim();
        if (zoneId.Equals(UserLocation.Local, StringComparison.OrdinalIgnoreCase))
            zoneId = UserLocation.Local;
        else if (!TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out _))
            throw new InvalidOperationException($"Unknown time zone '{zoneId}'.");
        var zone = location.ZoneOf(zoneId);
        var alias = CheckModel(models, model ?? caller.Model);

        var now = time.GetUtcNow();
        DateTimeOffset? next;
        if (cron is not null)
        {
            try
            {
                next = Scheduler.NextFire(cron, zone, now);
            }
            catch (CronFormatException ex)
            {
                throw new InvalidOperationException($"'{cron}' is not a valid cron expression: {ex.Message}");
            }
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
        await store.CreateScheduleAsync(new ScheduleInfo(id, id, cron, zoneId, prompt, next, true, string.IsNullOrWhiteSpace(gate) ? null : gate, maxSkips), alias, caller.Id, ct);
        return $"Created {id}; it next fires {Local(next.Value, zone)}.";
    }

    private static async Task<string> ListAsync(KernelStore store, UserLocation location, CancellationToken ct)
    {
        var schedules = await store.ListSchedulesAsync(ct);
        if (schedules.Count == 0)
            return "There are no schedules.";
        var text = new StringBuilder();
        foreach (var s in schedules)
        {
            var zone = location.ZoneOf(s.TimeZone);
            var when = (s.Cron is null ? "once" : $"cron '{s.Cron}'") + (s.TimeZone == UserLocation.Local ? " in the user's local time" : "");
            var state = !s.Enabled ? "ended or cancelled" : s.NextFire is { } next ? $"next {Local(next, zone)}" : "ended";
            var prompt = s.Prompt.Length > 120 ? s.Prompt[..120] + "…" : s.Prompt;
            var gated = s.Gate is null ? "" : $", gate `{s.Gate}` (skipped {s.Skips} in a row, max {(s.MaxSkips > 0 ? s.MaxSkips.ToString() : "none")})";
            text.AppendLine($"- {s.Id}: {when}, {state}{gated}: {prompt.ReplaceLineEndings(" ")}");
        }
        return text.ToString().TrimEnd();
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

    private static string CheckModel(IModelCatalog models, string alias) =>
        models.Find(alias) is not null
            ? alias
            : throw new InvalidOperationException($"No model is configured with the alias '{alias}'. Configured: {string.Join(", ", models.Aliases)}.");

    private static string Local(DateTimeOffset when, TimeZoneInfo zone) =>
        $"{TimeZoneInfo.ConvertTime(when, zone):yyyy-MM-dd HH:mm} ({zone.Id})";

    [GeneratedRegex(@"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex HasOffset();
}
