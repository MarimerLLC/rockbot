// Ported from MarimerLLC/rockbot src/RockBot.Tools.Web/HtmlPageConverter.cs and
// src/RockBot.Tools.Web/PageShellDetector.cs at ff6c5cc.
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Html.Dom;

namespace MiniRockBot.Web.Fetch;

/// <summary>Outcome of a page fetch, judged from what came back rather than from the HTTP status.</summary>
public enum PageStatus
{
    /// <summary>The page body was read.</summary>
    Ok,
    /// <summary>A cookie-consent wall stood in front of the content.</summary>
    BlockedByConsentWall,
    /// <summary>The page builds its content with JavaScript and the HTML held only a loader.</summary>
    JsRequired,
    /// <summary>The page returned almost no readable text, for no recognisable reason.</summary>
    Empty,
    /// <summary>The site asked for a sign-in (HTTP 401, or a short page with a password field).</summary>
    LoginRequired,
}

/// <summary>A page converted to Markdown, with a verdict on whether it held real content.</summary>
internal sealed record ConvertedPage(string Title, string Markdown, PageStatus Status);

/// <summary>
/// Turns HTML into Markdown, the same way for the plain HTTP path and the browser path, and
/// decides whether the page was content or a shell standing in for it. A shell must never reach
/// the model looking like a normal page: it reads as "the page says nothing", and the model fills
/// the gap from search snippets.
/// </summary>
internal static partial class HtmlPage
{
    // Noise without content. [hidden] covers banners and dialogs the page has not shown yet.
    // Not <form>: ASP.NET WebForms pages wrap the whole body in one (RockBot strips it).
    internal const string NoiseSelector =
        "script, style, noscript, template, svg, iframe, nav, header, footer, aside, " +
        "figure, picture, [hidden], [role=navigation], [role=banner], [role=contentinfo]";

    /// <summary>
    /// Containers of the common consent platforms, plus the plain ids and classes sites use for
    /// home-grown banners. Exact ids and class tokens only: a substring match on "cookie" would
    /// also hit a recipe site.
    /// </summary>
    internal const string ConsentSelector =
        "#onetrust-consent-sdk, #onetrust-banner-sdk, #CybotCookiebotDialog, #didomi-host, " +
        "#usercentrics-root, #qc-cmp2-container, .qc-cmp2-container, [id^=sp_message_container], " +
        "#cmpbox, #cookie-banner, #cookieBanner, #cookie-consent, #cookieConsent, #cookie-notice, " +
        "#cookie-law-info-bar, .cc-window, .cookie-banner, .cookie-consent, .cookie-notice";

    // Readable text this short, with no other clue, means the page came back empty.
    private const int EmptyChars = 50;

    // A page with a password field and less text than this is a sign-in page, not an article
    // that happens to have a login box in its header.
    private const int LoginMaxChars = 1500;

    private static readonly string[] ConsentMarkers =
    [
        "onetrust", "cookiebot", "didomi", "usercentrics", "quantcast", "consentmanager",
        "cookieconsent", "cookie-consent", "cookie consent", "we use cookies",
        "accept cookies", "accept all cookies", "cookies accepteren", "cookies zulassen",
    ];

    private static readonly string[] JsMarkers =
    [
        "enable javascript", "javascript is required", "requires javascript",
        "javascript is disabled", "turn on javascript", "javascript must be enabled",
        "without javascript", "blazor.webassembly.js",
    ];

    /// <param name="address">The page's URL: links and images in the Markdown are made absolute against it.</param>
    public static async Task<ConvertedPage> ConvertAsync(string html, string address, int shellMinContentChars, CancellationToken ct)
    {
        var context = BrowsingContext.New(Configuration.Default);
        using var document = await context.OpenAsync(req => req.Content(html).Address(address), ct);
        var title = document.Title ?? "";

        // Consent banners come out before measuring, so cookie legalese isn't taken for content.
        var consent = document.QuerySelectorAll(ConsentSelector).ToList();
        foreach (var element in consent)
            element.Remove();
        foreach (var element in document.QuerySelectorAll(NoiseSelector).ToList())
            element.Remove();
        // Absolute links, so the reader can fetch the next page from what it was given.
        foreach (var link in document.QuerySelectorAll("a[href]").OfType<IHtmlAnchorElement>())
            link.SetAttribute("href", link.Href);
        foreach (var image in document.QuerySelectorAll("img[src]").OfType<IHtmlImageElement>())
            image.SetAttribute("src", image.Source);

        var converter = new ReverseMarkdown.Converter(new ReverseMarkdown.Config
        {
            // Bypass, not Drop: Drop discards an unknown element with its children, and
            // ReverseMarkdown doesn't know <main>, <article> or <section>.
            UnknownTags = ReverseMarkdown.Config.UnknownTagsOption.Bypass,
            GithubFlavored = true,
            RemoveComments = true,
        });
        // Serialising escapes & in URLs, and the converter keeps the escape in link targets.
        var markdown = LinkTarget().Replace(converter.Convert(document.Body?.InnerHtml ?? html), m => m.Value.Replace("&amp;", "&"));
        // Looked for after the noise is gone, so a login box in a header or a hidden dialog doesn't count.
        var signIn = document.QuerySelector("input[type=password i]") is not null;
        return new ConvertedPage(title.Trim(), markdown.Trim(), Classify(html, markdown, consent.Count > 0, signIn, shellMinContentChars));
    }

    public static PageStatus Classify(string rawHtml, string markdown, bool consentElementFound, bool signInForm, int minContentChars)
    {
        var readable = ReadableLength(markdown);
        if (signInForm && readable < LoginMaxChars)
            return PageStatus.LoginRequired;
        if (readable >= minContentChars)
            return PageStatus.Ok;

        var lower = rawHtml.ToLowerInvariant();
        if (consentElementFound || ConsentMarkers.Any(lower.Contains))
            return PageStatus.BlockedByConsentWall;
        if (JsMarkers.Any(lower.Contains) || EmptyAppRoot().IsMatch(rawHtml))
            return PageStatus.JsRequired;
        if (readable < EmptyChars)
            return ScriptTag().Count(rawHtml) >= 3 ? PageStatus.JsRequired : PageStatus.Empty;
        return PageStatus.Ok;
    }

    /// <summary>Characters of text a reader would see: link text counts, URLs and Markdown syntax do not.</summary>
    internal static int ReadableLength(string markdown)
    {
        var text = MarkdownImage().Replace(markdown, " ");
        text = MarkdownLink().Replace(text, "$1");
        text = MarkdownSyntax().Replace(text, " ");
        text = Whitespace().Replace(text, " ");
        return text.Trim().Length;
    }

    [GeneratedRegex(@"!\[[^\]]*\]\([^)]*\)")]
    private static partial Regex MarkdownImage();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"[#*_>|`~=\[\]\-]+")]
    private static partial Regex MarkdownSyntax();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    // A single-page-app mount point the server sent empty: <div id="root"></div> and kin.
    [GeneratedRegex(@"<(div|main)\b[^>]*\bid\s*=\s*[""']?(root|app|__next|__nuxt|svelte)[""']?[^>]*>\s*</\1>|<app-root[^>]*>\s*</app-root>",
        RegexOptions.IgnoreCase)]
    private static partial Regex EmptyAppRoot();

    [GeneratedRegex(@"\]\([^)\s]*&amp;[^)]*\)")]
    private static partial Regex LinkTarget();

    [GeneratedRegex(@"<script\b", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptTag();
}
