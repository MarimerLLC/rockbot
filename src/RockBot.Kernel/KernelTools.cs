using System.ComponentModel;
using Microsoft.Extensions.AI;
using RockBot.Kernel.Store;

namespace RockBot.Kernel;

/// <summary>The <c>spawn</c> and <c>schedule</c> tools.</summary>
public static class KernelTools
{
    /// <param name="runner">Resolved on first use: the runner depends on the loop, which holds these tools.</param>
    public static IEnumerable<AIFunction> Create(
        KernelStore store, IModelCatalog models, Func<SessionRunner> runner, KernelOptions options, TimeProvider? time = null,
        UserLocation? location = null)
    {
        time ??= TimeProvider.System;
        location ??= new UserLocation(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<UserLocation>.Instance);
        var commands = new ScheduleCommands(store, models, location, time);
        var runs = new RunCommands(store, models, runner, options);
        return
        [
            AIFunctionFactory.Create(
                async (
                    AIFunctionArguments arguments,
                    [Description("What the background run should do. It starts with no other context, so say everything it needs.")] string prompt,
                    [Description("Model for the run, by name. Default: this session's model.")] string? model = null,
                    CancellationToken ct = default) =>
                {
                    var caller = ToolSet.SessionOf(arguments);
                    var alias = CheckModel(models, model ?? caller.Model);
                    var slots = runner().Slots;
                    if (WaitingRefusal(slots, options) is { } refusal)
                        throw new InvalidOperationException(refusal);
                    // Asked before the run is submitted, so the run's own slot doesn't count as busy.
                    var busy = slots?.Busy(alias);
                    var id = $"run-{Guid.NewGuid().ToString("N")[..8]}";
                    await store.GetOrCreateSessionAsync(id, SessionKinds.Run, alias, caller.Id, ct);
                    await runner().SubmitAsync(id, TaskKindOf(ToolSet.InputsOf(arguments)), prompt, ct);
                    KernelDiagnostics.Spawned(alias);
                    var started = $"Started background run {id} on model '{models.NameOf(alias)}'.";
                    if (busy is { } full)
                    {
                        var which = full.PerModel ? $"All {full.Cap} slots for model '{models.NameOf(alias)}'" : $"All {full.Cap} background slots";
                        return $"{started} {which} are busy, so it is queued and starts when one frees. Its outcome will arrive in this session as an event.";
                    }
                    return $"{started} Its outcome will arrive in this session as an event.";
                },
                "spawn",
                "Start a background run: a separate session that works on the prompt while this one goes on."),

            AIFunctionFactory.Create(
                async (
                    AIFunctionArguments arguments,
                    [Description("list, send or stop.")] string action,
                    [Description("send or stop: the run's id.")] string? id = null,
                    [Description("send: the message — more instructions, or a follow-up question after it finished.")] string? message = null,
                    CancellationToken ct = default) => action switch
                {
                    "list" => await runs.ListAsync(ToolSet.SessionOf(arguments), ct),
                    "send" => await runs.SendAsync(ToolSet.SessionOf(arguments), ToolSet.InputsOf(arguments), id ?? "", message ?? "", ct),
                    "stop" => await runs.StopAsync(ToolSet.SessionOf(arguments), id ?? "", ct),
                    _ => throw new InvalidOperationException($"Unknown action '{action}': use list, send or stop."),
                },
                "runs",
                "List the background runs this session started (what each is doing), send one a message (more instructions, or a follow-up question after it finished), or stop one."),

            AIFunctionFactory.Create(
                async (
                    AIFunctionArguments arguments,
                    [Description("create, list, update, pause, resume, gate (set, change or clear the gate of an existing schedule) or cancel.")] string action,
                    [Description("create or update: what to do each time it fires. It starts with no other context, so say everything it needs.")] string? prompt = null,
                    [Description("create or update: a 5-field cron expression, for a repeating schedule.")] string? cron = null,
                    [Description("create or update: a date and time to fire once, e.g. 2026-12-24T09:00.")] string? at = null,
                    [Description("create or update: IANA time zone for cron and at, or local: follow the user's current zone, from their phone's location (a repeating schedule moves when they travel). Default: the user's home time zone; on update, omitting it keeps the schedule's zone.")] string? time_zone = null,
                    [Description("create or update: model name. Default: this session's model; on update, omitting it keeps the schedule's model.")] string? model = null,
                    [Description("create, update or gate, optional: a shell command run in the workspace before each fire; gate without it clears it. Exit 0: the model runs, with its output. Exit 10: nothing new, the model is not called.")] string? gate = null,
                    [Description("create, update or gate: with a gate, how many fires in a row it may skip before one runs anyway (0: no limit). Default: 6.")] int? max_skips = null,
                    [Description("update, pause, resume, gate or cancel: the schedule's id.")] string? id = null,
                    CancellationToken ct = default) => action switch
                {
                    "create" => await commands.CreateAsync(ToolSet.SessionOf(arguments), prompt, cron, at, time_zone, model, gate, max_skips, ct),
                    "list" => await commands.ListAsync(ct),
                    "update" => await commands.UpdateAsync(id ?? "", prompt, cron, at, time_zone, model, gate, max_skips, ct),
                    "pause" => await commands.PauseAsync(id ?? "", ct),
                    "resume" => await commands.ResumeAsync(id ?? "", ct),
                    "gate" => await commands.GateAsync(id ?? "", gate, max_skips, ct),
                    "cancel" => await commands.CancelAsync(id ?? "", ct),
                    _ => throw new InvalidOperationException($"Unknown action '{action}': use create, list, update, pause, resume, gate or cancel."),
                },
                "schedule",
                "Create, list, update, pause, resume, gate or cancel schedules. Each schedule fires its prompt into its own persistent session; its replies go to the user's notification feed, not their phone (that takes notify_user)."),
        ];
    }

    internal static string CheckModel(IModelCatalog models, string alias) =>
        models.Find(alias) is { } model
            ? model.Alias
            : throw new InvalidOperationException($"No model is configured with the name '{alias}'. Configured: {string.Join(", ", models.Names)}.");

    /// <summary>The kind a background run's first input takes: a run the user started passes that
    /// on, so its watches quote the user (phase 3 plan, Instructions); otherwise the task is the
    /// session's own.</summary>
    internal static string TaskKindOf(IReadOnlyList<string> inputs) =>
        inputs.Contains(InputKinds.User) || inputs.Contains(InputKinds.UserTask) ? InputKinds.UserTask : InputKinds.Task;

    /// <summary>Why a new background turn may not start — too many already wait for a slot — or
    /// null when one may. <c>spawn</c> and <c>runs send</c> ask it the same way.</summary>
    internal static string? WaitingRefusal(BackgroundSlots? slots, KernelOptions options) =>
        slots is not null && options.MaxWaitingBackgroundRuns > 0 && slots.Waiting >= options.MaxWaitingBackgroundRuns
            ? $"Not started: {slots.Waiting} background runs are already waiting for a slot ({options.MaxConcurrentBackgroundRuns} running at once). Wait for some to finish before starting more."
            : null;
}
