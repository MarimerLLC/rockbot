using System.Globalization;

namespace RockBot.Ui.Services;

/// <summary>
/// The pure helpers behind the Files panel (UI.5a): the size text, the breadcrumb's parts, the
/// entry sort and hidden filter, and the download/raw URLs — all as the plain client
/// (src/RockBot.Host/ui/app.js at 3d02433, since retired) writes them in loadFiles and formatSize.
/// </summary>
public static class FilesText
{
    /// <summary>A file's size as the plain client shows it (app.js's formatSize): bytes under a
    /// kibibyte, else kibibytes or mebibytes with one decimal. A directory has no size.</summary>
    public static string FormatSize(long? size) => size switch
    {
        null => "",
        < 1024 => size.Value.ToString(CultureInfo.InvariantCulture) + " B",
        < 1048576 => (size.Value / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB",
        _ => (size.Value / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
    };

    /// <summary>The path's parts, for the breadcrumb (app.js's loadFiles): "." is the workspace
    /// itself and has none; empty and "." segments are dropped.</summary>
    public static IReadOnlyList<string> BreadcrumbParts(string path) =>
        path == "." ? [] : [.. path.Split('/').Where(part => part.Length > 0 && part != ".")];

    /// <summary>The entries a directory shows (app.js's loadFiles): hidden ones — a name starting
    /// with "." — only with "Show hidden" on, directories first, then by name.</summary>
    public static IReadOnlyList<WorkspaceFile> VisibleEntries(IReadOnlyList<WorkspaceFile> entries, bool showHidden) =>
        [.. entries
            .Where(entry => showHidden || !entry.Name.StartsWith(".", StringComparison.Ordinal))
            .OrderByDescending(entry => entry.Directory)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>Whether a file name is one the browser can show beside the chat: an image, a PDF,
    /// an SVG or an HTML file (UI.5a's previews). The name links to the UI's own
    /// <c>/workspace/raw/</c>, which fetches the bytes from the Host.</summary>
    public static bool IsPreviewable(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".svg" or ".pdf" or ".html" or ".htm" => true,
        _ => false,
    };

    /// <summary>The UI address that downloads a workspace file: the path in the URL's path, each
    /// segment escaped, so a name with a space or a "#" arrives as one file.</summary>
    public static string DownloadUrl(string path) => "/workspace/download/" + EscapePath(path);

    /// <summary>The UI address that shows a workspace file inline (the previews' new tab), as the
    /// chat's own workspace links do.</summary>
    public static string RawUrl(string path) => SafeMarkdownRenderer.WorkspaceRawUrl(path);

    /// <summary>A path joined under the directory being listed (app.js's loadFiles' join).</summary>
    public static string Join(string directory, string name) =>
        directory == "." ? name : directory.TrimEnd('/') + "/" + name;

    private static string EscapePath(string path) =>
        string.Join('/', path.Replace('\\', '/').Split('/').Where(part => part.Length > 0).Select(Uri.EscapeDataString));
}