using RockBot.Kernel;
using RockBot.Kernel.Store;

namespace RockBot.Host;

/// <summary>
/// Schedules over HTTP, for the CLI and the web UI: list, update, pause, resume and cancel.
/// Creating stays with the model's <c>schedule</c> tool. The work is the kernel's
/// <see cref="ScheduleCommands"/>, so all three behave the same; bad input is the message to show
/// the user (400), and an id that is not an active schedule is 404.
/// </summary>
public static class ScheduleEndpoints
{
    /// <summary>The fields a PATCH may carry; the ones it omits stay as they are.</summary>
    public sealed record UpdateBody(string? Prompt, string? Cron, string? At, string? TimeZone, string? Model, string? Gate, int? MaxSkips);

    /// <summary>One schedule as JSON: when it fires, in which zone, and what it does.</summary>
    public sealed record ScheduleView(
        string Id, string SessionId, string? Cron, DateTimeOffset? NextFire, string TimeZone, string Prompt, string? Model,
        bool Enabled, bool Paused, string? Gate, int MaxSkips, int Skips);

    public static void MapSchedules(this WebApplication app)
    {
        app.MapGet("/schedules", async (bool? all, KernelStore store, IModelCatalog models, CancellationToken ct) =>
        {
            var schedules = await store.ListSchedulesAsync(ct);
            if (all != true)
                schedules = schedules.Where(s => s.Enabled).ToList();
            return Results.Ok(schedules.Select(s => new ScheduleView(
                s.Id, s.SessionId, s.Cron, s.NextFire, s.TimeZone, s.Prompt, s.Model is null ? null : models.NameOf(s.Model), s.Enabled, s.Paused, s.Gate, s.MaxSkips, s.Skips)));
        });

        app.MapPatch("/schedules/{id}", async (string id, UpdateBody? body, ScheduleCommands commands, CancellationToken ct) =>
            await RunAsync(() => commands.UpdateAsync(id, body?.Prompt, body?.Cron, body?.At, body?.TimeZone, body?.Model, body?.Gate, body?.MaxSkips, ct)));
        app.MapPost("/schedules/{id}/pause", async (string id, ScheduleCommands commands, CancellationToken ct) =>
            await RunAsync(() => commands.PauseAsync(id, ct)));
        app.MapPost("/schedules/{id}/resume", async (string id, ScheduleCommands commands, CancellationToken ct) =>
            await RunAsync(() => commands.ResumeAsync(id, ct)));
        app.MapPost("/schedules/{id}/cancel", async (string id, ScheduleCommands commands, CancellationToken ct) =>
            await RunAsync(() => commands.CancelAsync(id, ct)));
    }

    /// <summary>The message to show on success; on failure, the message to show: 400 for bad input, 404 for an id that is not active.</summary>
    private static async Task<IResult> RunAsync(Func<Task<string>> action)
    {
        try
        {
            return Results.Ok(new { message = await action() });
        }
        catch (ScheduleNotFoundException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status404NotFound);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
        }
    }
}
