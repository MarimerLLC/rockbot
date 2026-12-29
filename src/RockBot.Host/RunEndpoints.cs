using RockBot.Kernel;
using RockBot.Kernel.Store;

namespace RockBot.Host;

/// <summary>
/// Background runs over HTTP, for the web UI's Operations panel: every run, whoever started it,
/// and a stop that the user made, so the session that started the run hears of it as an event. An
/// id that is not a run's is a 404; a run that has finished stops nothing and says so.
/// </summary>
public static class RunEndpoints
{
    /// <summary>One background run as JSON: what it is, who started it, what it did and what it is
    /// doing now. The task and the latest text are clipped here; the store returns them whole.</summary>
    public sealed record RunView(
        string Id, string? ParentId, string? ParentTitle, string Model, string Status, DateTimeOffset Created,
        DateTimeOffset LastActivity, long Steps, string Task, string? Latest);

    public static void MapRuns(this WebApplication app)
    {
        app.MapGet("/runs", async (bool? all, int? limit, KernelStore store, IModelCatalog models, CancellationToken ct) =>
        {
            var runs = await store.ListRunsAsync(parentId: null, all: all == true, Math.Clamp(limit ?? 50, 1, 200), ct);
            return Results.Ok(runs.Select(run => new RunView(
                run.Id, run.ParentId, run.ParentTitle, models.NameOf(run.Model), run.Status, run.Created, run.LastActivity,
                run.Steps, Clip(run.Task, 300), run.Latest is { } latest ? Clip(latest, 300) : null)));
        });

        app.MapPost("/runs/{id}/stop", async (string id, SessionRunner runner, KernelStore store, CancellationToken ct) =>
            await store.GetSessionAsync(id, ct) is not { Kind: SessionKinds.Run }
                ? Results.Json(new { error = $"There is no background run '{id}'." }, statusCode: StatusCodes.Status404NotFound)
                : Results.Ok(new { stopped = await runner.StopRunAsync(id, byUser: true, ct) }));
    }

    private static string Clip(string text, int max) => text.Length > max ? text[..max] + "…" : text;
}
