// Tool texts ported from MarimerLLC/rockbot src/RockBot.Tools.Web/WebToolRegistrar.cs and
// WebBrowseToolExecutor.cs at ff6c5cc. No chunking: the whole page is returned.
using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MiniRockBot.Web.Fetch;
using MiniRockBot.Web.Search;

namespace MiniRockBot.Web;

/// <summary>The server's two tools: <c>web_search</c> and <c>web_fetch</c>.</summary>
[McpServerToolType]
internal sealed class WebTools(BraveSearch search, PageFetcher fetcher, WebOptions options, ILogger<WebTools> logger)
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
