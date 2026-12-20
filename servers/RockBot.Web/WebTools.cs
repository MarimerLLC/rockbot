// Tool texts ported from MarimerLLC/rockbot src/RockBot.Tools.Web/WebToolRegistrar.cs and
// WebBrowseToolExecutor.cs at ff6c5cc. No chunking: the whole page is returned.
using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RockBot.Web.Browser;
using RockBot.Web.Fetch;
using RockBot.Web.Search;

namespace RockBot.Web;

/// <summary>The server's three tools: <c>web_search</c>, <c>web_fetch</c> and <c>render_html</c>.</summary>
[McpServerToolType]
internal sealed class WebTools(BraveSearch search, PageFetcher fetcher, PageRenderer renderer, WebOptions options, ILogger<WebTools> logger)
{
    [McpServerTool(Name = "web_search", Title = "Search the web", ReadOnly = true, OpenWorld = true, Idempotent = true)]
    [Description("Search the public web. Fast, read-only, no sign-in, no cost per call: try this first. " +
                 "Returns titles, URLs and snippets; read a page with web_fetch.")]
    public async Task<CallToolResult> SearchAsync(
        [Description("The search query.")] string query,
        [Description("How many results, 1 to 20. Default 10.")] int? count = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Error("Give a query.");
        try
        {
            var results = await search.SearchAsync(query, count ?? options.MaxSearchResults, ct);
            if (results.Count == 0)
                return Text("No results found.");
            var text = new StringBuilder();
            for (var i = 0; i < results.Count; i++)
            {
                text.AppendLine($"{i + 1}. [{results[i].Title}]({results[i].Url})");
                if (!string.IsNullOrWhiteSpace(results[i].Snippet))
                    text.AppendLine($"   {results[i].Snippet}");
            }
            return Text(text.ToString().TrimEnd());
        }
        catch (SearchFailedException ex)
        {
            return Error(ex.Message);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Search for {Query} failed", query);
            return Error($"Search failed: {ex.Message}");
        }
    }

    [McpServerTool(Name = "web_fetch", Title = "Read a web page", ReadOnly = true, OpenWorld = true)]
    [Description(
        "Read a public web page, anonymously: no sign-in, no clicking or typing. Fast, read-only, no cost per call: " +
        "try this first for any page. Returns all of the page as Markdown, starting with a Source line. Pages that need " +
        "JavaScript or hide behind a cookie banner are retried in a headless browser automatically. " +
        "Text files (JSON, CSV, plain text) come back as they are; other files, such as PDFs and images, " +
        "come back as an attached file. If the result has a \"[web_fetch status: ...]\" line, the page body " +
        "was NOT read: say so, and do not present facts about that page as confirmed. For pages behind a sign-in, " +
        "or that need clicking or filling in forms, use a signed-in browser tool if the user has one.")]
    public async Task<CallToolResult> FetchAsync(
        [Description("The page's URL, http:// or https://.")] string url,
        [Description("Render the page in the headless browser first. Use it for pages you know build their " +
                     "content with JavaScript; otherwise leave it off, since shells are retried in the browser anyway.")]
        bool render = false,
        CancellationToken ct = default)
    {
        try
        {
            var page = await fetcher.FetchAsync(url.Trim(), render, ct);
            var preamble = Preamble(page);
            if (page.Bytes is { } bytes)
            {
                return new CallToolResult
                {
                    Content =
                    [
                        new TextContentBlock { Text = $"{preamble}\nA {page.MediaType} file of {bytes.Length:N0} bytes, attached." },
                        new EmbeddedResourceBlock { Resource = BlobResourceContents.FromBytes(bytes, page.SourceUrl, page.MediaType) },
                    ],
                };
            }
            var body = string.IsNullOrWhiteSpace(page.Title) ? page.Text : $"# {page.Title}\n\n{page.Text}";
            return Text($"{preamble}\n\n{body}".TrimEnd());
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("Fetching {Url} failed: {Message}", url, ex.Message);
            return Error($"Failed to fetch {url}: {ex.Message}");
        }
    }

    /// <summary>Most files one <c>render_html</c> call may carry.</summary>
    internal const int MaxRenderFiles = 50;

    /// <summary>Most bytes the files of one <c>render_html</c> call may carry in all.</summary>
    internal const long MaxRenderBytes = 20 * 1024 * 1024;

    [McpServerTool(Name = "render_html", Title = "Render an HTML page", ReadOnly = true, OpenWorld = true, Idempotent = true)]
    [Description("Render an HTML page in a headless browser and return a screenshot of it. " +
                 "Pass the page and its assets as files: each item is {\"path\": \"<workspace path>\"}, and the file is sent " +
                 "when the call runs; add \"name\" to keep folders for relative links " +
                 "({\"path\": \"site/css/a.css\", \"name\": \"css/a.css\"}). Public URLs the page uses (scripts, fonts, images) " +
                 "are fetched like web_fetch fetches pages (reads only: the page cannot send data out); private addresses are refused. Each file may be at most 20 MB. " +
                 "The PNG is saved in the workspace: read it to look at it before telling the user the page is ready.")]
    public async Task<CallToolResult> RenderHtmlAsync(
        [Description("The page and its assets: items with a \"path\" (a workspace file, sent when the call runs), " +
                     "each with an optional \"name\": the file's name, folders allowed so relative links resolve.")]
        IReadOnlyList<RenderFile>? files = null,
        [Description("Which file to open: one of the files' names. Default: the first .html or .htm item.")]
        string? page = null,
        [Description("The viewport's width in pixels, 320 to 1920. Default 1280.")]
        int? width = null,
        [Description("The viewport's height in pixels, 200 to 1080. Default 800.")]
        int? height = null,
        [Description("Capture the whole page, not only the viewport. Default true; the image is at most 8000 px tall.")]
        bool? fullPage = null,
        CancellationToken ct = default)
    {
        if (!renderer.IsEnabled)
            return Error(PageFetcher.RenderUnavailable);
        if (files is null or { Count: 0 })
            return Error("Give the page and its assets as files.");
        if (files.Count > MaxRenderFiles)
            return Error($"Too many files: {files.Count}; at most {MaxRenderFiles} per call.");

        var byName = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>(files.Count);
        var total = 0L;
        for (var i = 0; i < files.Count; i++)
        {
            var item = files[i];
            if (!string.IsNullOrWhiteSpace(item.AttachmentId))
                return Error($"files[{i}] is a staged attachment: this server has no staging endpoint to fetch it from, " +
                             "so pass the file itself — an item with \"path\" is sent when the call runs.");
            var name = NormalizeName(item.Name);
            if (name is null)
                return Error($"files[{i}]: give it a usable \"name\": the file's name, folders allowed (\"css/a.css\"), " +
                             "without \"..\" and not empty.");
            if (item.Base64Content is null)
                return Error($"files[{i}] ('{name}') has no content: an item with \"path\" is read from the workspace " +
                             "when the call runs; this one arrived without its file.");
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(item.Base64Content);
            }
            catch (FormatException)
            {
                return Error($"files[{i}] ('{name}') is not valid base64.");
            }
            total += bytes.Length;
            if (total > MaxRenderBytes)
                return Error($"The files are too large: {total:N0} bytes in all; at most {MaxRenderBytes:N0} per call.");
            if (!byName.TryAdd(name, bytes))
                return Error($"files[{i}] duplicates '{name}': two files cannot share a name.");
            names.Add(name);
        }

        string pageName;
        if (!string.IsNullOrWhiteSpace(page))
        {
            var asked = NormalizeName(page);
            if (asked is null)
                return Error($"\"{page}\" is not a usable page name.");
            if (!byName.ContainsKey(asked))
                return Error($"\"{page}\" is not among the given files.");
            pageName = asked;
        }
        else
        {
            pageName = names.FirstOrDefault(n => n.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                                                 n.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)) ?? "";
            if (pageName.Length == 0)
                return Error("No .html or .htm file among the files: give the page to open with \"page\".");
        }

        try
        {
            var viewportWidth = Math.Clamp(width ?? 1280, 320, 1920);
            var viewportHeight = Math.Clamp(height ?? 800, 200, 1080);
            var shot = await renderer.ScreenshotAsync(byName, pageName, viewportWidth, viewportHeight, fullPage ?? true, ct);

            var text = new StringBuilder()
                .AppendLine($"Page: {pageName}")
                .AppendLine($"Viewport: {viewportWidth}x{viewportHeight}");
            if (!string.IsNullOrWhiteSpace(shot.Title))
                text.AppendLine($"Title: {shot.Title}");
            text.AppendLine($"Full-page height: {shot.FullPageHeight:N0} px");
            if (shot.NotGiven.Count > 0)
                text.AppendLine($"Not given: {string.Join(", ", shot.NotGiven)}; add {(shot.NotGiven.Count == 1 ? "it" : "them")} to files.");
            if (shot.Refused > 0)
                text.AppendLine($"Refused requests: {shot.Refused} (private or local addresses, or requests that send data).");
            if (shot.Cut)
                text.AppendLine($"Note: cut at {PageRenderer.MaxScreenshotHeight:N0} px: the page is {shot.FullPageHeight:N0} px tall, " +
                                $"so only the top {PageRenderer.MaxScreenshotHeight:N0} px are shown.");
            return new CallToolResult
            {
                Content =
                [
                    new TextContentBlock { Text = text.ToString().TrimEnd() },
                    ImageContentBlock.FromBytes(shot.Png, "image/png"),
                ],
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("Rendering {Page} failed: {Message}", pageName, ex.Message);
            return Error($"Failed to render {pageName}: {ex.Message}");
        }
    }

    /// <summary>
    /// A file name as the render origin serves it: backslashes to slashes, leading "./" and "/"
    /// trimmed. Null when it is empty, has a ".." or an empty segment, or is otherwise unusable.
    /// </summary>
    internal static string? NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var clean = name.Trim().Replace('\\', '/');
        while (true)
        {
            if (clean.StartsWith("./", StringComparison.Ordinal))
                clean = clean[2..];
            else if (clean.Length > 0 && clean[0] == '/')
                clean = clean[1..];
            else
                break;
        }
        if (clean.Length == 0)
            return null;
        // "." segments are dropped, as the browser drops them from the URL it asks for.
        var segments = clean.Split('/', StringSplitOptions.None).Where(s => s != ".").ToList();
        if (segments.Count == 0 || segments.Any(s => s.Length == 0 || s == ".."))
            return null;
        return string.Join('/', segments);
    }

    /// <summary>
    /// Where the content came from and, when the page was not actually read, a status line that
    /// says so in words the model can't mistake for page content.
    /// </summary>
    internal static string Preamble(FetchedPage page)
    {
        var via = page.Via switch
        {
            FetchMethod.Browser => page.ConsentDismissed ? "headless browser, consent banner dismissed" : "headless browser",
            FetchMethod.Api => "site API",
            _ => "http",
        };
        var text = new StringBuilder($"Source: {page.SourceUrl} (via {via})");
        if (page.Status != PageStatus.Ok)
        {
            var (code, what) = page.Status switch
            {
                PageStatus.BlockedByConsentWall => ("blocked_by_consent_wall", "The site answered with a cookie-consent wall; the page body was NOT read."),
                PageStatus.JsRequired => ("js_required", "The page builds its content with JavaScript; the page body was NOT read."),
                PageStatus.LoginRequired => ("login_required",
                    "The page asks for a sign-in; the page body was NOT read. This tool browses anonymously: " +
                    "for this page, use a signed-in browser tool if the user has one."),
                _ => ("empty", "The page returned almost no readable text; the page body was NOT read."),
            };
            text.Append($"\n[web_fetch status: {code}] {what}");
            if (!string.IsNullOrWhiteSpace(page.Note))
                text.Append($" {page.Note}");
            text.Append(" Do not present facts about this page as confirmed: say you could not read it, " +
                        "and label anything taken from search results as unconfirmed.");
        }
        else if (!string.IsNullOrWhiteSpace(page.Note))
        {
            text.Append($"\nNote: {page.Note}");
        }
        return text.ToString();
    }

    private static CallToolResult Text(string text) => new() { Content = [new TextContentBlock { Text = text }] };

    private static CallToolResult Error(string text) => new() { Content = [new TextContentBlock { Text = text }], IsError = true };
}

/// <summary>
/// One file of a <c>render_html</c> call, as the model or the bridge sends it. The bridge turns a
/// <c>path</c> into <c>name</c> + <c>base64Content</c> before the call runs; this server never sees
/// a workspace path of its own and has no staging endpoint, so an <c>attachmentId</c> is refused.
/// </summary>
/// <param name="Name">The file's name at the render origin; folders allowed, so relative links resolve.</param>
/// <param name="Base64Content">The file's bytes, base64. What the bridge sends for a <c>path</c> item.</param>
/// <param name="AttachmentId">A staged file's id. This server cannot fetch one, so it is refused.</param>
/// <param name="Path">A workspace path, which the bridge replaces with <c>name</c> and content first.</param>
internal sealed record RenderFile(string? Name, string? Base64Content, string? AttachmentId, string? Path);
