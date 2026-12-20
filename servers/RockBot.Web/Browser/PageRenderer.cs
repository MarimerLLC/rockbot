// Ported from MarimerLLC/rockbot src/RockBot.Browser/BrowserHost.cs, GuardedContext.cs and
// PageRenderer.cs at ff6c5cc. Here the browser runs in the same process as the fetch tool.
using System.Collections.Concurrent;
using Microsoft.Playwright;
using RockBot.Web.Fetch;

namespace RockBot.Web.Browser;

/// <summary>A page as the browser left it.</summary>
internal sealed record RenderedPage(string FinalUrl, int HttpStatus, string Title, string Html, bool ConsentDismissed);

/// <summary>A local page as <see cref="PageRenderer.ScreenshotAsync"/> left it.</summary>
/// <param name="Title">The page's title, as the browser saw it.</param>
/// <param name="FullPageHeight">How tall the whole page is, in pixels.</param>
/// <param name="Cut">True when the page was taller than the screenshot cap, so only the top is in the image.</param>
/// <param name="NotGiven">Names the page asked for at the render origin that were not given, in order, without repeats.</param>
/// <param name="Refused">Requests refused: to private or local addresses, or anything but GET and HEAD.</param>
/// <param name="Png">The screenshot.</param>
internal sealed record Screenshot(string Title, int FullPageHeight, bool Cut, IReadOnlyList<string> NotGiven, int Refused, byte[] Png);

/// <summary>
/// Loads one page in a throwaway Chromium context (no cookies or storage carry over), checks
/// every request against the <see cref="NetworkGuard"/> and makes every connection through the
/// <see cref="GuardProxy"/>, which checks the address actually used, clicks away a consent banner if there is
/// one, waits for the page to settle and returns the rendered DOM. Anonymous by design.
/// </summary>
internal sealed class PageRenderer(WebOptions options, NetworkGuard guard, GuardProxy proxy, ILogger<PageRenderer> logger) : IAsyncDisposable
{
    // The default headless user agent says "HeadlessChrome", which many sites refuse.
    internal const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly SemaphoreSlim _launchLock = new(1, 1);
    private readonly SemaphoreSlim _pages = new(Math.Max(1, options.Browser.MaxConcurrency));
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    public bool IsEnabled => options.Browser.Enabled;

    /// <summary>Renders <paramref name="uri"/>. Throws with a one-line reason when it can't.</summary>
    public async Task<RenderedPage> RenderAsync(Uri uri, CancellationToken ct)
    {
        var dnsCache = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (!await guard.IsAllowedAsync(uri, dnsCache, ct))
            throw new InvalidOperationException("The URL points at a private or local network address.");

        var timeout = Math.Max(1_000, options.Browser.TimeoutMs);
        await _pages.WaitAsync(ct);
        try
        {
            var browser = await GetBrowserAsync(ct);
            await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
            {
                UserAgent = UserAgent,
                Locale = "en-US",
                ViewportSize = new ViewportSize { Width = 1280, Height = 1600 },
                ServiceWorkers = ServiceWorkerPolicy.Block,
                AcceptDownloads = false,
            });
            context.SetDefaultTimeout(timeout);
            await context.RouteAsync("**/*", async route =>
            {
                var request = route.Request;
                // Text is all that is returned; skip the heavy bytes.
                if (request.ResourceType is "image" or "media" or "font")
                {
                    await route.AbortAsync();
                    return;
                }
                if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var target) ||
                    !await guard.IsAllowedAsync(target, dnsCache, CancellationToken.None))
                {
                    logger.LogWarning("Blocked a request from {Page} to {Target}", uri.Host, request.Url);
                    await route.AbortAsync("blockedbyclient");
                    return;
                }
                await route.ContinueAsync();
            });

            var page = await context.NewPageAsync();
            using var cancel = ct.Register(() => _ = page.CloseAsync());
            var response = await page.GotoAsync(uri.ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeout });

            await SettleAsync(page, LoadState.Load);
            var dismissed = await ConsentDismisser.TryDismissAsync(page);
            await SettleAsync(page, LoadState.NetworkIdle);

            // Redirect hops and later navigations aren't routed; the proxy refused any private
            // connection, and this says so plainly if the page still ended up at such an address.
            if (Uri.TryCreate(page.Url, UriKind.Absolute, out var landed) && !await guard.IsAllowedAsync(landed, dnsCache, ct))
                throw new InvalidOperationException("The page went to a private or local network address.");

            var html = await page.ContentAsync();
            var title = await page.TitleAsync();
            logger.LogInformation("Rendered {Url}: HTTP {Status}, {Length} chars of HTML, consent dismissed {Dismissed}",
                uri, response?.Status, html.Length, dismissed);
            return new RenderedPage(page.Url, response?.Status ?? 0, title, html, dismissed);
        }
        catch (PlaywrightException ex) when (!ct.IsCancellationRequested)
        {
            // Playwright errors carry a call log after the first line; the first line is the story.
            throw new InvalidOperationException(ex.Message.Split('\n', 2)[0].Trim(), ex);
        }
        finally
        {
            _pages.Release();
        }
    }

    /// <summary>The host given files are served at: nothing resolves there, so every request to it
    /// is answered from the given bytes, and only a name that was given can be fetched.</summary>
    internal const string RenderOriginHost = "render.invalid";

    /// <summary>How tall a full-page screenshot may be, in pixels: the image height models accept.</summary>
    internal const int MaxScreenshotHeight = 8_000;

    /// <summary>
    /// Screenshots a page made only of <paramref name="files"/>, served at a synthetic origin
    /// (<c>https://render.invalid/</c>): a request for a given name is fulfilled from its bytes, and
    /// every other request goes through the <see cref="NetworkGuard"/> and the <see cref="GuardProxy"/>
    /// like <see cref="RenderAsync"/>'s, except that images and fonts are let through — a page is
    /// looked at, not read. Private addresses are refused and counted. The whole page is captured,
    /// capped at <see cref="MaxScreenshotHeight"/> px tall.
    /// </summary>
    public async Task<Screenshot> ScreenshotAsync(IReadOnlyDictionary<string, byte[]> files, string page,
        int width, int height, bool fullPage, CancellationToken ct)
    {
        var dnsCache = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var sync = new object();
        var notGiven = new List<string>();
        var notGivenSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refused = 0;
        var timeout = Math.Max(1_000, options.Browser.TimeoutMs);
        await _pages.WaitAsync(ct);
        try
        {
            var browser = await GetBrowserAsync(ct);
            await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
            {
                UserAgent = UserAgent,
                Locale = "en-US",
                ViewportSize = new ViewportSize { Width = width, Height = height },
                ServiceWorkers = ServiceWorkerPolicy.Block,
                AcceptDownloads = false,
            });
            context.SetDefaultTimeout(timeout);
            await context.RouteAsync("**/*", async route =>
            {
                var request = route.Request;
                if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var target))
                {
                    // Not a URL the guard can judge; the browser fails it as RenderAsync does.
                    await route.AbortAsync("blockedbyclient");
                    return;
                }
                if (target.Host.Equals(RenderOriginHost, StringComparison.OrdinalIgnoreCase))
                {
                    var name = NameOf(target);
                    if (files.TryGetValue(name, out var bytes))
                    {
                        await route.FulfillAsync(new RouteFulfillOptions { BodyBytes = bytes, ContentType = ContentTypeOf(name) });
                        return;
                    }
                    // The browser asks for it on its own, and a page can do nothing with the answer.
                    if (!name.Equals("favicon.ico", StringComparison.OrdinalIgnoreCase))
                        lock (sync)
                        {
                            if (notGivenSeen.Add(name))
                                notGiven.Add(name.Length == 0 ? "/" : name);
                        }
                    await route.FulfillAsync(new RouteFulfillOptions { Status = 404, ContentType = "text/plain; charset=utf-8" });
                    return;
                }
                // Only reads go out: the page's own script must not send the given files anywhere.
                if (request.Method is not ("GET" or "HEAD") || !await guard.IsAllowedAsync(target, dnsCache, CancellationToken.None))
                {
                    lock (sync) refused++;
                    logger.LogWarning("Blocked a {Method} request from {Page} to {Target}", request.Method, page, request.Url);
                    await route.AbortAsync("blockedbyclient");
                    return;
                }
                await route.ContinueAsync();
            });

            var browserPage = await context.NewPageAsync();
            using var cancel = ct.Register(() => _ = browserPage.CloseAsync());
            await browserPage.GotoAsync(PageUrl(page), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = timeout });
            await SettleAsync(browserPage, LoadState.Load);
            await SettleAsync(browserPage, LoadState.NetworkIdle);

            var title = await browserPage.TitleAsync();
            var tall = await browserPage.EvaluateAsync<int>(
                "() => Math.max(document.documentElement?.scrollHeight ?? 0, document.body?.scrollHeight ?? 0)");
            var wide = await browserPage.EvaluateAsync<int>(
                "() => Math.max(document.documentElement?.scrollWidth ?? 0, document.body?.scrollWidth ?? 0)");
            var cut = fullPage && tall > MaxScreenshotHeight;
            // Clipped to the page's own width, so horizontal overflow (often the fault) stays in the picture.
            var png = cut
                ? await browserPage.ScreenshotAsync(new PageScreenshotOptions { FullPage = true, Clip = new Clip { X = 0, Y = 0, Width = Math.Max(width, wide), Height = MaxScreenshotHeight } })
                : await browserPage.ScreenshotAsync(new PageScreenshotOptions { FullPage = fullPage });
            lock (sync)
            {
                return new Screenshot(title, tall, cut, [.. notGiven], refused, png);
            }
        }
        catch (PlaywrightException ex) when (!ct.IsCancellationRequested)
        {
            // Playwright errors carry a call log after the first line; the first line is the story.
            throw new InvalidOperationException(ex.Message.Split('\n', 2)[0].Trim(), ex);
        }
        finally
        {
            _pages.Release();
        }
    }

    /// <summary>The name a request for the render origin asks for: its path, unescaped, without the leading slash.</summary>
    private static string NameOf(Uri url)
    {
        var path = url.AbsolutePath.TrimStart('/');
        try
        {
            path = Uri.UnescapeDataString(path);
        }
        catch (UriFormatException)
        {
        }
        return path;
    }

    /// <summary>The URL a given name is served at, every segment escaped, so names with spaces work.</summary>
    private static string PageUrl(string name) =>
        $"https://{RenderOriginHost}/{string.Join('/', name.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString))}";

    /// <summary>The content type a given file is served with, from its extension.</summary>
    internal static string ContentTypeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".xml" => "application/xml; charset=utf-8",
        ".txt" => "text/plain; charset=utf-8",
        ".csv" => "text/csv; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".avif" => "image/avif",
        ".ico" => "image/x-icon",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".ogg" => "audio/ogg",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".pdf" => "application/pdf",
        ".wasm" => "application/wasm",
        _ => "application/octet-stream",
    };

    // Best effort: pages that keep polling never go idle, and are taken as they stand.
    private async Task SettleAsync(IPage page, LoadState state)
    {
        try
        {
            await page.WaitForLoadStateAsync(state, new PageWaitForLoadStateOptions { Timeout = options.Browser.SettleMs });
        }
        catch (PlaywrightException)
        {
        }
    }

    /// <summary>The one Chromium process, launched on first use and relaunched if it died.</summary>
    private async Task<IBrowser> GetBrowserAsync(CancellationToken ct)
    {
        if (_browser is { IsConnected: true })
            return _browser;
        await _launchLock.WaitAsync(ct);
        try
        {
            if (_browser is { IsConnected: true })
                return _browser;
            if (_browser is not null)
            {
                logger.LogWarning("Chromium disconnected; relaunching");
                await _browser.DisposeAsync();
            }
            _playwright ??= await Playwright.CreateAsync();
            // Containers give /dev/shm 64 MB by default, too little for Chromium.
            _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true,
                Args = ["--disable-dev-shm-usage"],
                // Every connection through the guard. "<-loopback>" drops Chromium's built-in
                // exemption for localhost, which would otherwise go around the proxy.
                Proxy = new Proxy { Server = proxy.Start(), Bypass = "<-loopback>" },
            });
            logger.LogInformation("Chromium {Version} launched", _browser.Version);
            return _browser;
        }
        finally
        {
            _launchLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null)
            await _browser.DisposeAsync();
        _playwright?.Dispose();
    }
}
