using Microsoft.AspNetCore.Http.Features;
using RockBot.Kernel.Workspace;

namespace RockBot.Host;

/// <summary>
/// The workspace for a person: <c>GET /workspace/files</c> lists a directory,
/// <c>GET /workspace/download</c> sends a file's bytes, and <c>POST /workspace/uploads</c> takes a
/// file the person hands the agent. All go through the sandbox's file API, which refuses paths
/// outside the workspace.
/// </summary>
public static class WorkspaceEndpoints
{
    public sealed record Listing(string Path, IReadOnlyList<WorkspaceEntry> Entries);

    /// <summary>One file an upload stored: where it landed, what it is called, and how many bytes.</summary>
    public sealed record UploadedFile(string Path, string Name, long Size);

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

        app.MapPost("/workspace/uploads", async (HttpContext context, ISandbox sandbox, HostOptions options, CancellationToken ct) =>
        {
            // Kestrel's 30 MB default would cut a body of files up to the cap; allow ten times the cap.
            context.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize = options.MaxUploadBytes * 10;

            IFormCollection form;
            try
            {
                form = await context.Request.ReadFormAsync(ct);
            }
            catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException or IOException)
            {
                return Results.Text($"The upload could not be read: {ex.Message}", statusCode: StatusCodes.Status400BadRequest);
            }

            if (form.Files.Count == 0)
                return Results.Text("The request carries no files.", statusCode: StatusCodes.Status400BadRequest);

            // Refuse the whole request when any file is over the cap, so nothing is stored for it.
            var over = form.Files.FirstOrDefault(file => file.Length > options.MaxUploadBytes);
            if (over is not null)
                return Results.Text($"'{over.FileName}' is over the upload limit of {options.MaxUploadBytes} bytes.",
                    statusCode: StatusCodes.Status413PayloadTooLarge);

            var stored = new List<UploadedFile>(form.Files.Count);
            try
            {
                foreach (var file in form.Files)
                {
                    using var memory = new MemoryStream();
                    await file.CopyToAsync(memory, ct);
                    stored.Add(await StoreUploadAsync(sandbox, file.FileName, memory.ToArray(), ct));
                }
            }
            catch (SandboxException ex)
            {
                return Results.Text(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            return Results.Ok(new { files = stored });
        });
    }

    /// <summary>Stores a file the person hands the agent, in a new directory of its own under <c>inbox/uploads/</c>.</summary>
    internal static async Task<UploadedFile> StoreUploadAsync(ISandbox sandbox, string? fileName, byte[] content, CancellationToken ct)
    {
        var name = SafeUploadName(fileName);
        var path = $"inbox/uploads/{Guid.NewGuid().ToString("N")[..12]}/{name}";
        await sandbox.WriteBytesAsync(path, content, ct);
        return new UploadedFile(path, name, content.Length);
    }

    /// <summary>
    /// An uploaded file's name made safe to store: its last path segment, without control characters
    /// or the characters an operating system reserves, trimmed of spaces and dots, and cut to 120
    /// characters with its extension kept. An empty name becomes <c>upload</c>.
    /// </summary>
    private static string SafeUploadName(string? fileName)
    {
        var name = System.IO.Path.GetFileName((fileName ?? "").Replace('\\', '/'));
        name = new string(name.Select(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c).ToArray());
        name = name.Trim(' ', '.');
        if (name.Length > 120)
        {
            var extension = System.IO.Path.GetExtension(name);
            name = extension.Length >= 120 ? name[..120] : name[..(120 - extension.Length)] + extension;
        }
        return name.Length == 0 ? "upload" : name;
    }
}
