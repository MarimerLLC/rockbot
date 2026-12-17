// Ported from MarimerLLC/rockbot src/RockBot.Tools.Web/HttpWebBrowseProvider.cs,
// FallbackWebBrowseProvider.cs, GitHubApiWebBrowseProvider.cs and RenderServiceWebBrowseProvider.cs
// at ff6c5cc. Changed: non-HTML responses come back as they are (text) or as a file (binary),
// and the whole page is returned; the caller decides what to do with a long one.
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MiniRockBot.Web.Browser;

namespace MiniRockBot.Web.Fetch;

/// <summary>How a page's content was obtained.</summary>
public enum FetchMethod
{
    /// <summary>A plain HTTP GET; no JavaScript ran.</summary>
    Http,
    /// <summary>Rendered in the headless browser.</summary>
    Browser,
    /// <summary>Read from a site API instead of the HTML page (GitHub issues and pull requests).</summary>
    Api,
}

/// <summary>A fetched page: Markdown or text, or, for anything else, the bytes.</summary>
internal sealed record FetchedPage
{
    public required string SourceUrl { get; init; }
    public string Title { get; init; } = "";
    /// <summary>The page as Markdown, or a text response as it came. Null for a binary response.</summary>
    public string? Text { get; init; }
    /// <summary>The body of a response that isn't text, such as a PDF or an image.</summary>
    public byte[]? Bytes { get; init; }
    public string? MediaType { get; init; }
    public PageStatus Status { get; init; } = PageStatus.Ok;
    public FetchMethod Via { get; init; } = FetchMethod.Http;
    public bool ConsentDismissed { get; init; }
    /// <summary>One sentence on how the fetch went beyond the status, e.g. why rendering failed.</summary>
    public string? Note { get; init; }
}

/// <summary>
/// Fetches a page: the GitHub API for issue and pull-request links, else plain HTTP, and the
/// headless browser when HTTP is not enough (a shell, a refusal with 403/503, or the caller asks).
/// </summary>
internal sealed partial class PageFetcher(
    IHttpClientFactory http, PageRenderer renderer, WebOptions options, ILogger<PageFetcher> logger)
{
    internal const string HttpClientName = "page";
    internal const string GitHubClientName = "github";
    internal const string RenderUnavailable = "Headless rendering is not available on this server.";
    internal const string RenderStillEmpty = "Headless rendering was tried but the page still showed no content.";

    /// <summary>The GitHub API's base URL, replaceable for tests.</summary>
    internal string GitHubApi { get; init; } = "https://api.github.com";

    public async Task<FetchedPage> FetchAsync(string url, bool render, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Only absolute http:// or https:// URLs can be fetched.");

        if (GitHubItem().Match(url) is { Success: true } item)
        {
            try
            {
                return await FetchGitHubAsync(item, url, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Any failure of the API (timeout, odd body): read the page itself instead.
                logger.LogWarning("GitHub API request for {Url} failed: {Message}", url, ex.Message);
            }
        }

        FetchedPage? forced = null;
        string? forcedFailure = null;
        if (render && renderer.IsEnabled)
        {
            (forced, forcedFailure) = await TryRenderAsync(uri, ct);
            if (forced is { Status: PageStatus.Ok or PageStatus.LoginRequired })
                return forced;
            forcedFailure ??= RenderStillEmpty;
        }

        FetchedPage page;
        try
        {
            page = await FetchHttpAsync(uri, ct);
        }
        catch (Exception ex) when (forced is not null && !ct.IsCancellationRequested)
        {
            // The forced render said more than nothing; keep it rather than report only the HTTP failure.
            logger.LogInformation("HTTP fetch of {Url} failed after a render: {Message}", url, ex.Message);
            return forced with { Note = forcedFailure };
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.ServiceUnavailable
                                               && renderer.IsEnabled && forcedFailure is null)
        {
            logger.LogInformation("{Url} refused the HTTP client ({Status}); rendering", url, ex.StatusCode);
            var (rendered, _) = await TryRenderAsync(uri, ct);
            if (rendered is null) throw;
            return rendered;
        }

        // A sign-in page looks no different in a browser that has no sign-in.
        if (page.Status == PageStatus.LoginRequired)
            return page;
        if (page.Status == PageStatus.Ok)
            return render ? page with { Note = forcedFailure ?? RenderUnavailable } : page;
        if (!renderer.IsEnabled)
            return page with { Note = RenderUnavailable };
        // A forced render already ran and did not help; don't render twice.
        if (forcedFailure is not null)
            return Better(forced, page) with { Note = forcedFailure };

        logger.LogInformation("HTTP result for {Url} is a shell ({Status}); rendering", url, page.Status);
        var (second, failure) = await TryRenderAsync(uri, ct);
        if (second is null)
            return page with { Note = failure };
        return second.Status == PageStatus.Ok ? second : Better(second, page) with { Note = RenderStillEmpty };
    }

    // Both came back as shells: keep whichever said more.
    private static FetchedPage Better(FetchedPage? rendered, FetchedPage http) =>
        rendered is not null && HtmlPage.ReadableLength(rendered.Text ?? "") >= HtmlPage.ReadableLength(http.Text ?? "") ? rendered : http;

    private async Task<FetchedPage> FetchHttpAsync(Uri uri, CancellationToken ct)
    {
        using var client = http.CreateClient(HttpClientName);
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return new FetchedPage { SourceUrl = uri.ToString(), Text = "", Status = PageStatus.LoginRequired };
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"The site answered HTTP {(int)response.StatusCode} {response.ReasonPhrase}.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > options.MaxDownloadBytes)
            throw new InvalidOperationException(
                $"The response is {response.Content.Headers.ContentLength:N0} bytes; this server reads at most {options.MaxDownloadBytes:N0}.");

        var bytes = await ReadLimitedAsync(response.Content, ct);
        var source = response.RequestMessage?.RequestUri?.ToString() ?? uri.ToString();
        var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();

        if (IsHtml(mediaType, bytes))
        {
            var html = Decode(bytes, response.Content.Headers.ContentType);
            var converted = await HtmlPage.ConvertAsync(html, source, options.ShellMinContentChars, ct);
            return new FetchedPage { SourceUrl = source, Title = converted.Title, Text = converted.Markdown, Status = converted.Status, MediaType = mediaType };
        }
        if (IsText(mediaType))
            return new FetchedPage { SourceUrl = source, Text = Decode(bytes, response.Content.Headers.ContentType), MediaType = mediaType };
        return new FetchedPage { SourceUrl = source, Bytes = bytes, MediaType = mediaType ?? "application/octet-stream" };
    }

    private async Task<byte[]> ReadLimitedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > options.MaxDownloadBytes)
                throw new InvalidOperationException($"The response is larger than the {options.MaxDownloadBytes:N0} bytes this server reads.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    internal static bool IsHtml(string? mediaType, byte[] bytes) =>
        mediaType is "text/html" or "application/xhtml+xml" ||
        (mediaType is null && Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 512)).TrimStart().StartsWith('<'));

    internal static bool IsText(string? mediaType) =>
        mediaType is not null &&
        (mediaType.StartsWith("text/", StringComparison.Ordinal) || mediaType.EndsWith("+json", StringComparison.Ordinal) ||
         mediaType.EndsWith("+xml", StringComparison.Ordinal) ||
         mediaType is "application/json" or "application/xml" or "application/javascript" or "application/x-yaml" or "application/yaml");

    private static string Decode(byte[] bytes, MediaTypeHeaderValue? contentType)
    {
        try
        {
            if (contentType?.CharSet is { Length: > 0 } charset)
                return Encoding.GetEncoding(charset.Trim('"')).GetString(bytes);
        }
        catch (ArgumentException)
        {
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private async Task<(FetchedPage? Page, string? Failure)> TryRenderAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            var rendered = await renderer.RenderAsync(uri, ct);
            if (rendered.HttpStatus == 401)
                return (new FetchedPage { SourceUrl = rendered.FinalUrl, Text = "", Status = PageStatus.LoginRequired, Via = FetchMethod.Browser }, null);
            if (rendered.HttpStatus >= 400)
                throw new HttpRequestException($"The rendered page answered HTTP {rendered.HttpStatus}.");
            var converted = await HtmlPage.ConvertAsync(rendered.Html, rendered.FinalUrl, options.ShellMinContentChars, ct);
            return (new FetchedPage
            {
                SourceUrl = string.IsNullOrWhiteSpace(rendered.FinalUrl) ? uri.ToString() : rendered.FinalUrl,
                Title = converted.Title.Length > 0 ? converted.Title : rendered.Title,
                Text = converted.Markdown,
                Status = converted.Status,
                Via = FetchMethod.Browser,
                ConsentDismissed = rendered.ConsentDismissed,
                MediaType = "text/html",
            }, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Rendering {Url} failed: {Message}", uri, ex.Message);
            return (null, $"Headless rendering was tried and failed: {ex.Message}");
        }
    }

    // github.com/{owner}/{repo}/issues/{number} or /pull/{number}
    [GeneratedRegex(@"^https?://github\.com/(?<owner>[^/]+)/(?<repo>[^/]+)/(?<kind>issues|pull)/(?<number>\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubItem();

    private async Task<FetchedPage> FetchGitHubAsync(Match match, string url, CancellationToken ct)
    {
        var (owner, repo, number) = (match.Groups["owner"].Value, match.Groups["repo"].Value, match.Groups["number"].Value);
        var isPr = match.Groups["kind"].Value.Equals("pull", StringComparison.OrdinalIgnoreCase);
        using var client = http.CreateClient(GitHubClientName);
        using var response = await client.GetAsync($"{GitHubApi}/repos/{owner}/{repo}/{(isPr ? "pulls" : "issues")}/{number}", ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}", null, response.StatusCode);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var item = json.RootElement;

        string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        var labels = item.TryGetProperty("labels", out var l) && l.ValueKind == JsonValueKind.Array
            ? l.EnumerateArray().Select(x => Str(x, "name")).OfType<string>().ToList()
            : [];
        var author = item.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object ? Str(u, "login") : null;

        var text = new StringBuilder()
            .AppendLine($"**Repository:** {owner}/{repo}")
            .AppendLine($"**State:** {Str(item, "state") ?? "unknown"}")
            .AppendLine($"**Author:** {author ?? "unknown"}");
        if (Str(item, "created_at") is { } created) text.AppendLine($"**Created:** {created}");
        if (Str(item, "updated_at") is { } updated) text.AppendLine($"**Updated:** {updated}");
        if (labels.Count > 0) text.AppendLine($"**Labels:** {string.Join(", ", labels)}");
        text.AppendLine($"**URL:** {Str(item, "html_url") ?? url}").AppendLine().AppendLine("---").AppendLine()
            .AppendLine(Str(item, "body") ?? "(no description)");

        return new FetchedPage
        {
            SourceUrl = url,
            Title = $"{(isPr ? "PR" : "Issue")} #{number}: {Str(item, "title") ?? "(no title)"} [{owner}/{repo}]",
            Text = text.ToString().TrimEnd(),
            Via = FetchMethod.Api,
        };
    }
}
