using RockBot.Kernel;
using RockBot.Kernel.Store;

namespace RockBot.Host;

/// <summary>
/// Background runs over HTTP, for the web UI's Operations panel and the CLI: every run, whoever
/// started it, a stop that the user made (so the session that started the run hears of it as an
/// event) and a message to the run itself. An id that is not a run's is a 404; a run that has
/// finished stops nothing and says so, and runs again on a message.
/// </summary>
public static class RunEndpoints
{
    /// <summary>One background run as JSON: what it is, who started it, what it did and what it is
    /// doing now. The task and the latest text are clipped here; the store returns them whole.</summary>
    public sealed record RunView(
        string Id, string? ParentId, string? ParentTitle, string Model, string Status, DateTimeOffset Created,
        DateTimeOffset LastActivity, long Steps, string Task, string? Latest);

    /// <summary>The body of <c>POST /runs/{id}/messages</c>: the message to send the run.</summary>
    public sealed record MessageBody(string? Message);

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

        // The message follows the kernel's rules for `runs send`: what the run does with it is the
        // answer, and a refusal — it is stopping, or too many runs would wait — is a 409 with the reason.
        app.MapPost("/runs/{id}/messages", async (string id, MessageBody? body, KernelStore store, RunCommands runs, CancellationToken ct) =>
            await store.GetSessionAsync(id, ct) is not { Kind: SessionKinds.Run }
                ? Results.Json(new { error = $"There is no background run '{id}'." }, statusCode: StatusCodes.Status404NotFound)
                : string.IsNullOrWhiteSpace(body?.Message)
                    ? Results.Json(new { error = "A message is needed." }, statusCode: StatusCodes.Status400BadRequest)
                    : await MessageAsync(runs, id, body!.Message!, ct));
    }

    private static async Task<IResult> MessageAsync(RunCommands runs, string id, string message, CancellationToken ct)
    {
        try
        {
            var state = await runs.MessageAsync(id, message, ct);
            return Results.Ok(new { state = state.ToString().ToLowerInvariant() });
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static string Clip(string text, int max) => text.Length > max ? text[..max] + "…" : text;
}
