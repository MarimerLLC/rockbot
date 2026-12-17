// Ported from MarimerLLC/rockbot src/RockBot.Browser/BrowserHost.cs, GuardedContext.cs and
// PageRenderer.cs at ff6c5cc. Here the browser runs in the same process as the fetch tool.
using System.Collections.Concurrent;
using Microsoft.Playwright;
using MiniRockBot.Web.Fetch;

namespace MiniRockBot.Web.Browser;

/// <summary>A page as the browser left it.</summary>
internal sealed record RenderedPage(string FinalUrl, int HttpStatus, string Title, string Html, bool ConsentDismissed);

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
