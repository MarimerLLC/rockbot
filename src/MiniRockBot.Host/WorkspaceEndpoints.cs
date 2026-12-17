using MiniRockBot.Kernel.Workspace;

namespace MiniRockBot.Host;

/// <summary>
/// The workspace for a person: <c>GET /workspace/files</c> lists a directory and
/// <c>GET /workspace/download</c> sends a file's bytes, so documents the agent makes can be taken
/// away. Both go through the sandbox's file API, which refuses paths outside the workspace.
/// </summary>
public static class WorkspaceEndpoints
{
    public sealed record Listing(string Path, IReadOnlyList<WorkspaceEntry> Entries);

    public static void MapWorkspace(this WebApplication app)
    {
        app.MapGet("/workspace/files", async (string? path, ISandbox sandbox, CancellationToken ct) =>
        {
            var directory = string.IsNullOrWhiteSpace(path) ? "." : path;
            try
            {
                return Results.Ok(new Listing(directory, await sandbox.ListAsync(directory, ct)));
            }
            catch (SandboxException ex)
            {
                return Results.Text(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        app.MapGet("/workspace/download", async (string? path, ISandbox sandbox, HttpContext context, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(path))
                return Results.Text("path is required.", statusCode: StatusCodes.Status400BadRequest);
            Stream? content;
            try
            {
                content = await sandbox.OpenReadAsync(path, ct);
            }
            catch (SandboxException ex)
            {
                return Results.Text(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
            if (content is null)
                return Results.Text($"'{path}' does not exist.", statusCode: StatusCodes.Status404NotFound);

            // Always an attachment of no particular type, so a browser never renders agent-made content.
            context.Response.Headers.XContentTypeOptions = "nosniff";
            var name = System.IO.Path.GetFileName(path.Replace('\\', '/').TrimEnd('/'));
            return Results.Stream(content, "application/octet-stream", string.IsNullOrEmpty(name) ? "download" : name);
        });
    }
}
