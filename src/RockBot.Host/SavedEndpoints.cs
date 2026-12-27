using RockBot.Kernel.Store;

namespace RockBot.Host;

/// <summary>The user's saved responses over HTTP: one list, shared by every client.</summary>
public static class SavedEndpoints
{
    /// <summary>A response to save; without <paramref name="SavedAt"/> it is saved as of now.</summary>
    public sealed record SaveBody(string? Label, string? Text, string? ThreadId, DateTimeOffset? SavedAt);

    public static void MapSaved(this WebApplication app)
    {
        app.MapGet("/saved", (KernelStore store, CancellationToken ct) => store.ListSavedResponsesAsync(ct));

        // The client picks the id, so sending the same response twice saves it once.
        app.MapPut("/saved/{id}", async (string id, SaveBody body, KernelStore store, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Text))
                return Results.Json(new { error = "There is no text to save." }, statusCode: StatusCodes.Status400BadRequest);
            await store.SaveResponseAsync(new SavedResponse(
                id, body.Label?.Trim() ?? "", body.Text, body.ThreadId ?? "", body.SavedAt ?? DateTimeOffset.UtcNow), ct);
            return Results.NoContent();
        });

        app.MapDelete("/saved/{id}", async (string id, KernelStore store, CancellationToken ct) =>
        {
            await store.DeleteSavedResponseAsync(id, ct);
            return Results.NoContent();
        });
    }
}
