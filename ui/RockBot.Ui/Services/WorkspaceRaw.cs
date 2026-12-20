namespace RockBot.Ui.Services;

/// <summary>
/// <c>GET /workspace/raw/{path}</c>: a workspace file's bytes, from the Host, served so the browser
/// can show it in the chat. Images and PDFs display as themselves. SVG and HTML were written by
/// the model, so they come with a sandbox Content-Security-Policy: they run as a page of no
/// origin, with no access to the UI's cookies or pages. Anything else is a download.
/// </summary>
public static class WorkspaceRaw
{
    private static readonly Dictionary<string, string> Shown = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml",
        [".pdf"] = "application/pdf",
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".txt"] = "text/plain; charset=utf-8",
        [".md"] = "text/plain; charset=utf-8",
        [".csv"] = "text/plain; charset=utf-8",
        [".json"] = "text/plain; charset=utf-8",
    };

    public static void MapWorkspaceRaw(this WebApplication app) =>
        app.MapGet("/workspace/raw/{**path}", async (string? path, HostClient host, HttpContext context, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(path))
                return Results.BadRequest();
            var content = await host.OpenWorkspaceFileAsync(path, ct);
            if (content is null)
                return Results.NotFound();

            var headers = context.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.CacheControl = "private, no-cache";
            var name = Path.GetFileName(path.Replace('\\', '/').TrimEnd('/'));
            var extension = Path.GetExtension(name);
            if (!Shown.TryGetValue(extension, out var type))
                return Results.Stream(content, "application/octet-stream", name);

            // A page runs scripts but gets no origin: it can't read the UI's cookies or pages, or
            // call anything. It may load the files beside it ('self'), though with sign-in on its
            // requests carry no cookie, so those come back as a sign-in redirect.
            var policy = extension.ToLowerInvariant() switch
            {
                ".html" or ".htm" => "sandbox allow-scripts; default-src 'self' 'unsafe-inline' data:; connect-src 'none'",
                ".pdf" => null, // the browser's PDF viewer won't show a sandboxed document
                _ => "sandbox; default-src 'none'; style-src 'unsafe-inline'; img-src data:",
            };
            if (policy is not null)
                headers.ContentSecurityPolicy = policy;
            return Results.Stream(content, type);
        }).RequireAuthorization();

    /// <summary>
    /// <c>GET /workspace/download/{path}</c>: a workspace file's bytes as a download, whatever
    /// they are. Same path handling as <see cref="MapWorkspaceRaw"/> — the Host refuses what it
    /// refuses, a missing file is a 404 — but the browser is told to save it rather than show it,
    /// so a file the model wrote never runs in the UI's page. This is what the Files panel's
    /// Download link points at. A path with no file name of its own saves as "download".
    /// </summary>
    public static void MapWorkspaceDownload(this WebApplication app) =>
        app.MapGet("/workspace/download/{**path}", async (string? path, HostClient host, HttpContext context, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(path))
                return Results.BadRequest();
            var content = await host.OpenWorkspaceFileAsync(path, ct);
            if (content is null)
                return Results.NotFound();

            // The raw route's headers: the bytes are not to be sniffed into a page, nor cached.
            var headers = context.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.CacheControl = "private, no-cache";
            var name = Path.GetFileName(path.Replace('\\', '/').TrimEnd('/'));
            if (name.Length == 0 || name == ".")
                name = "download";
            return Results.Stream(content, "application/octet-stream", name);
        }).RequireAuthorization();
}
