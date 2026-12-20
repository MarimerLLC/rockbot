using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using RockBot.Web;
using RockBot.Web.Browser;
using RockBot.Web.Fetch;
using RockBot.Web.Search;

namespace RockBot.Web.Tests;

/// <summary>
/// The tools against a local site that stands in for the web (and for Brave and GitHub). The
/// browser is off: these tests cover the HTTP paths, the guard and the result shapes.
/// </summary>
[TestClass]
public sealed class WebServerTests
{
    private static WebApplication _site = null!;
    private static string _base = null!;

    private const string Article =
        "<html><head><title>Falcon notes</title></head><body><nav>Home | About</nav><main><h1>Falcon</h1>" +
        "<p>See <a href=\"/guide?a=1&amp;b=2\">the guide</a>. The Falcon project ships its first release in March. The team fixed the flaky date test, moved the build " +
        "to the new runners, and wrote a migration guide for the old configuration format that most users still have.</p>" +
        "</main><footer>(c) example</footer></body></html>";

    [ClassInitialize]
    public static async Task StartSiteAsync(TestContext _)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _site = builder.Build();
        _site.MapGet("/article", () => Results.Content(Article, "text/html; charset=utf-8"));
        _site.MapGet("/moved", () => Results.Redirect("/article"));
        _site.MapGet("/consent", () => Results.Content(
            "<html><body><div id=\"onetrust-consent-sdk\">We use cookies. Accept all cookies?</div></body></html>", "text/html"));
        _site.MapGet("/spa", () => Results.Content(
            "<html><head><title>App</title></head><body><div id=\"root\"></div><script src=\"/a.js\"></script></body></html>", "text/html"));
        _site.MapGet("/data.json", () => Results.Content("{\"answer\":42}", "application/json"));
        _site.MapGet("/report.pdf", () => Results.Bytes(Encoding.ASCII.GetBytes("%PDF-1.4 fake"), "application/pdf"));
        _site.MapGet("/big", () => Results.Bytes(new byte[4096], "application/octet-stream"));
        _site.MapGet("/forbidden", () => Results.StatusCode(403));
        _site.MapGet("/private", () => Results.StatusCode(401));
        _site.MapGet("/webforms", () => Results.Content(
            "<html><body><form id=\"aspnetForm\"><div>" + string.Concat(Enumerable.Repeat("Council minutes for the March meeting. ", 20)) +
            "</div></form></body></html>", "text/html"));
        _site.MapGet("/brief", () => Results.Content(
            "<html><body><header><form><input type=\"password\"></form></header><div hidden><input type=PASSWORD></div>" +
            "<p>" + string.Concat(Enumerable.Repeat("A short news brief. ", 15)) + "</p></body></html>", "text/html"));
        _site.MapGet("/app.js", () => Results.Content(
            "document.getElementById('root').innerHTML = '<p>' + 'Rendered by script. '.repeat(20) + '</p>';", "text/javascript"));
        _site.MapGet("/script-spa", () => Results.Content(
            "<html><head><title>Script app</title></head><body><div id=\"root\"></div><script src=\"/app.js\"></script></body></html>", "text/html"));
        _site.MapGet("/login", () => Results.Content(
            "<html><body><h1>Sign in</h1><form><input name=user><input type=\"password\" name=pw></form></body></html>", "text/html"));
        _site.MapGet("/repos/acme/falcon/issues/7", () => Results.Content(
            """{"title":"Date test is flaky","state":"open","body":"Fails near midnight.","user":{"login":"dana"},"labels":[{"name":"bug"}],"html_url":"https://github.com/acme/falcon/issues/7"}""",
            "application/json"));
        var searches = 0;
        _site.MapGet("/search", (HttpContext context) =>
        {
            if (context.Request.Headers["X-Subscription-Token"] != "brave-key")
                return Results.StatusCode(401);
            if (context.Request.Query["q"] == "busy" && Interlocked.Increment(ref searches) == 1)
                return Results.StatusCode(429);
            return Results.Content(
                """{"web":{"results":[{"title":"Falcon home","url":"https://falcon.example/","description":"The <strong>Falcon</strong> project &amp; more."},{"title":null,"url":"x"}]}}""",
                "application/json");
        });
        await _site.StartAsync();
        _base = _site.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    [ClassCleanup]
    public static async Task StopSiteAsync() => await _site.DisposeAsync();

    private static WebTools Tools(Action<WebOptions>? configure = null)
    {
        var options = new WebOptions
        {
            BraveApiKey = "brave-key",
            AllowPrivateNetworks = true,
            SearchMinIntervalMs = 0,
            SearchRetryBaseDelayMs = 10,
            MaxDownloadBytes = 1024,
            Browser = { Enabled = false },
        };
        configure?.Invoke(options);
        var guard = new NetworkGuard(options);
        var services = new ServiceCollection();
        foreach (var name in new[] { BraveSearch.HttpClientName, PageFetcher.HttpClientName, PageFetcher.GitHubClientName })
            services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { ConnectCallback = guard.ConnectAsync, UseProxy = false });
        var factory = services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        var renderer = new PageRenderer(options, guard, new GuardProxy(guard, NullLogger<GuardProxy>.Instance), NullLogger<PageRenderer>.Instance);
        return new WebTools(
            new BraveSearch(factory, options, NullLogger<BraveSearch>.Instance) { Endpoint = $"{_base}/search" },
            new PageFetcher(factory, renderer, options, NullLogger<PageFetcher>.Instance) { GitHubApi = _base },
            renderer, options, NullLogger<WebTools>.Instance);
    }

    private static string TextOf(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));

    [TestMethod]
    public async Task Fetch_returns_the_page_as_markdown_without_navigation()
    {
        var result = await Tools().FetchAsync($"{_base}/moved");

        Assert.IsFalse(result.IsError ?? false, TextOf(result));
        var text = TextOf(result);
        StringAssert.StartsWith(text, $"Source: {_base}/article (via http)");
        StringAssert.Contains(text, "# Falcon notes");
        StringAssert.Contains(text, "first release in March");
        StringAssert.Contains(text, $"[the guide]({_base}/guide?a=1&b=2)");
        Assert.DoesNotContain("Home | About", text, "nav is noise");
        Assert.DoesNotContain("web_fetch status", text);
    }

    [TestMethod]
    public async Task Fetch_says_when_the_page_was_not_read()
    {
        var consent = TextOf(await Tools().FetchAsync($"{_base}/consent"));
        StringAssert.Contains(consent, "[web_fetch status: blocked_by_consent_wall]");
        StringAssert.Contains(consent, PageFetcher.RenderUnavailable);

        var spa = TextOf(await Tools().FetchAsync($"{_base}/spa"));
        StringAssert.Contains(spa, "[web_fetch status: js_required]");
    }

    [TestMethod]
    public async Task Fetch_points_sign_in_pages_to_a_signed_in_browser()
    {
        foreach (var path in new[] { "/login", "/private" })
        {
            var result = await Tools().FetchAsync($"{_base}{path}");
            Assert.IsFalse(result.IsError ?? false, path);
            var text = TextOf(result);
            StringAssert.Contains(text, "[web_fetch status: login_required]", path);
            StringAssert.Contains(text, "signed-in browser tool", path);
            Assert.DoesNotContain(PageFetcher.RenderUnavailable, text, path);
        }
    }

    [TestMethod]
    public async Task Fetch_keeps_pages_wrapped_in_a_form_and_ignores_hidden_or_header_logins()
    {
        var webforms = TextOf(await Tools().FetchAsync($"{_base}/webforms"));
        StringAssert.Contains(webforms, "Council minutes for the March meeting.");
        Assert.DoesNotContain("web_fetch status", webforms);

        var brief = TextOf(await Tools().FetchAsync($"{_base}/brief"));
        StringAssert.Contains(brief, "A short news brief.");
        Assert.DoesNotContain("web_fetch status", brief);
    }

    [TestMethod]
    public async Task Fetch_renders_script_pages_in_the_browser()
    {
        var result = await Tools(o => o.Browser.Enabled = true).FetchAsync($"{_base}/script-spa");
        var text = TextOf(result);
        if (text.Contains("Headless rendering was tried and failed") && text.Contains("Executable doesn't exist"))
            Assert.Inconclusive("Chromium for this Playwright version isn't installed here.");

        StringAssert.Contains(text, "(via headless browser)", text);
        StringAssert.Contains(text, "Rendered by script.");
    }

    [TestMethod]
    public async Task The_browser_proxy_refuses_private_addresses()
    {
        var options = new WebOptions();
        await using var proxy = new GuardProxy(new NetworkGuard(options), NullLogger<GuardProxy>.Instance);
        var port = int.Parse(proxy.Start().Split(':')[^1]);
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { 5, 1, 0 });
        var greeting = new byte[2];
        await stream.ReadExactlyAsync(greeting);
        CollectionAssert.AreEqual(new byte[] { 5, 0 }, greeting);

        // CONNECT 169.254.169.254:80
        await stream.WriteAsync(new byte[] { 5, 1, 0, 1, 169, 254, 169, 254, 0, 80 });
        var reply = new byte[10];
        await stream.ReadExactlyAsync(reply);
        Assert.AreEqual(2, reply[1], "not allowed by ruleset");
    }

    [TestMethod]
    public async Task Fetch_returns_text_as_it_is_and_binaries_as_a_file()
    {
        StringAssert.Contains(TextOf(await Tools().FetchAsync($"{_base}/data.json")), "{\"answer\":42}");

        var pdf = await Tools().FetchAsync($"{_base}/report.pdf");
        var blob = pdf.Content.OfType<EmbeddedResourceBlock>().Single().Resource as BlobResourceContents;
        Assert.IsNotNull(blob);
        Assert.AreEqual("application/pdf", blob.MimeType);
        Assert.AreEqual($"{_base}/report.pdf", blob.Uri);
        Assert.AreEqual("%PDF-1.4 fake", Encoding.ASCII.GetString(blob.DecodedData.ToArray()));
    }

    [TestMethod]
    public async Task Fetch_refuses_responses_over_the_limit_and_failed_statuses()
    {
        var big = await Tools().FetchAsync($"{_base}/big");
        Assert.IsTrue(big.IsError);
        StringAssert.Contains(TextOf(big), "1,024");

        var forbidden = await Tools().FetchAsync($"{_base}/forbidden");
        Assert.IsTrue(forbidden.IsError);
        StringAssert.Contains(TextOf(forbidden), "403");

        var ftp = await Tools().FetchAsync("ftp://example.com/file");
        Assert.IsTrue(ftp.IsError);
    }

    [TestMethod]
    public async Task Fetch_refuses_private_addresses_unless_allowed()
    {
        var result = await Tools(o => o.AllowPrivateNetworks = false).FetchAsync($"{_base}/article");

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(TextOf(result), "private or local network address");
    }

    [TestMethod]
    public async Task Fetch_reads_github_issues_through_the_api()
    {
        var text = TextOf(await Tools().FetchAsync("https://github.com/acme/falcon/issues/7"));

        StringAssert.StartsWith(text, "Source: https://github.com/acme/falcon/issues/7 (via site API)");
        StringAssert.Contains(text, "# Issue #7: Date test is flaky [acme/falcon]");
        StringAssert.Contains(text, "**Labels:** bug");
        StringAssert.Contains(text, "Fails near midnight.");
    }

    [TestMethod]
    public async Task Search_lists_results_and_retries_after_429()
    {
        var result = await Tools().SearchAsync("busy");

        Assert.IsFalse(result.IsError ?? false, TextOf(result));
        Assert.AreEqual("1. [Falcon home](https://falcon.example/)\n   The Falcon project & more.", TextOf(result).ReplaceLineEndings("\n"));
    }

    [TestMethod]
    public async Task Search_without_a_key_says_so()
    {
        var result = await Tools(o => o.BraveApiKey = null).SearchAsync("falcon");

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(TextOf(result), "no Brave Search API key");
    }

    [TestMethod]
    public void Public_addresses_are_told_apart()
    {
        foreach (var ip in new[] { "10.1.2.3", "172.20.0.1", "192.168.0.60", "127.0.0.1", "169.254.169.254", "100.119.138.35", "::1", "::", "fd00::1",
                                   "fe80::1", "::ffff:10.0.0.1", "64:ff9b::a9fe:a9fe", "2002:c0a8:1::1", "::10.0.0.1" })
            Assert.IsFalse(NetworkGuard.IsPublic(IPAddress.Parse(ip)), ip);
        foreach (var ip in new[] { "93.184.216.34", "1.1.1.1", "2606:4700:4700::1111", "64:ff9b::101:101" })
            Assert.IsTrue(NetworkGuard.IsPublic(IPAddress.Parse(ip)), ip);
    }

    [TestMethod]
    public void Retry_delay_honours_retry_after_and_caps_it()
    {
        var options = new WebOptions { SearchRetryBaseDelayMs = 1000, SearchRetryMaxDelayMs = 8000 };
        using var plain = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        Assert.AreEqual(TimeSpan.FromSeconds(4), BraveSearch.RetryDelay(plain, 3, options, DateTimeOffset.UtcNow));

        using var asked = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        asked.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
        Assert.AreEqual(TimeSpan.FromSeconds(8), BraveSearch.RetryDelay(asked, 1, options, DateTimeOffset.UtcNow));
    }

    [TestMethod]
    public void Render_file_names_are_normalised_and_bad_ones_refused()
    {
        Assert.AreEqual("css/a.css", WebTools.NormalizeName("css/a.css"));
        Assert.AreEqual("css/a.css", WebTools.NormalizeName("./css/a.css"));
        Assert.AreEqual("css/a.css", WebTools.NormalizeName("/css/a.css"));
        Assert.AreEqual("css/a.css", WebTools.NormalizeName(@"css\a.css"));
        Assert.AreEqual("a.css", WebTools.NormalizeName("././a.css"));
        Assert.AreEqual("site/a.css", WebTools.NormalizeName("  site/a.css  "));
        foreach (var bad in new string?[] { null, "", "   ", "/", "//", "./", "..", "../a.css", "css/..", "css//a.css" })
            Assert.IsNull(WebTools.NormalizeName(bad), bad ?? "(null)");
    }

    [TestMethod]
    public async Task Render_html_refuses_bad_files_before_it_renders()
    {
        var tools = Tools(o => o.Browser.Enabled = true);
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

        var none = await tools.RenderHtmlAsync(null);
        Assert.IsTrue(none.IsError);
        StringAssert.Contains(TextOf(none), "Give the page and its assets as files.");

        var staged = await tools.RenderHtmlAsync([new RenderFile("a.html", null, "att-1", null)]);
        Assert.IsTrue(staged.IsError);
        StringAssert.Contains(TextOf(staged), "staged attachment");

        var noContent = await tools.RenderHtmlAsync([new RenderFile("a.html", null, null, null)]);
        Assert.IsTrue(noContent.IsError);
        StringAssert.Contains(TextOf(noContent), "has no content");

        var badBase64 = await tools.RenderHtmlAsync([new RenderFile("a.html", "@@not-base64@@", null, null)]);
        Assert.IsTrue(badBase64.IsError);
        StringAssert.Contains(TextOf(badBase64), "not valid base64");

        var duplicate = await tools.RenderHtmlAsync(
            [new RenderFile("a.html", B64("<html></html>"), null, null), new RenderFile("a.html", B64("<html></html>"), null, null)]);
        Assert.IsTrue(duplicate.IsError);
        StringAssert.Contains(TextOf(duplicate), "duplicates");

        var tooMany = await tools.RenderHtmlAsync(Enumerable.Range(0, WebTools.MaxRenderFiles + 1)
            .Select(i => new RenderFile($"f{i}.html", B64("<html></html>"), null, null)).ToList());
        Assert.IsTrue(tooMany.IsError);
        StringAssert.Contains(TextOf(tooMany), "Too many files");

        var noPage = await tools.RenderHtmlAsync([new RenderFile("style.css", B64("body{}"), null, null)]);
        Assert.IsTrue(noPage.IsError);
        StringAssert.Contains(TextOf(noPage), "No .html or .htm");
    }

    [TestMethod]
    public async Task Render_html_screenshots_a_page_and_reports_what_was_not_given()
    {
        var html = "<!doctype html><html><head><title>Render test page</title>" +
                   "<link rel=\"stylesheet\" href=\"style.css\"></head><body>" +
                   "<h1 class=\"x\">Hello</h1><img src=\"missing.png\"></body></html>";
        var result = await Tools(o => o.Browser.Enabled = true).RenderHtmlAsync(
            [
                new RenderFile("report.html", Convert.ToBase64String(Encoding.UTF8.GetBytes(html)), null, null),
                new RenderFile("style.css", Convert.ToBase64String(Encoding.UTF8.GetBytes(".x{color:red}")), null, null),
            ]);
        var text = TextOf(result);
        if (text.Contains("Executable doesn't exist"))
            Assert.Inconclusive("Chromium for this Playwright version isn't installed here.");

        Assert.IsFalse(result.IsError ?? false, text);
        var png = result.Content.OfType<ImageContentBlock>().Single();
        Assert.AreEqual("image/png", png.MimeType);
        Assert.IsGreaterThan(0, png.DecodedData.Length);
        StringAssert.Contains(text, "report.html");
        StringAssert.Contains(text, "Render test page");
        StringAssert.Contains(text, "Not given");
        StringAssert.Contains(text, "missing.png");
    }

    [TestMethod]
    public async Task Render_html_caps_a_very_tall_page_at_the_image_height_limit()
    {
        var html = "<!doctype html><html><head><title>Tall</title></head><body>" +
                   "<div style=\"height:10000px\"></div></body></html>";
        var result = await Tools(o => o.Browser.Enabled = true).RenderHtmlAsync(
            [new RenderFile("tall.html", Convert.ToBase64String(Encoding.UTF8.GetBytes(html)), null, null)]);
        var text = TextOf(result);
        if (text.Contains("Executable doesn't exist"))
            Assert.Inconclusive("Chromium for this Playwright version isn't installed here.");

        Assert.IsFalse(result.IsError ?? false, text);
        StringAssert.Contains(text, "cut at 8,000");
        var png = result.Content.OfType<ImageContentBlock>().Single();
        Assert.AreEqual(PageRenderer.MaxScreenshotHeight, PngHeight(png.DecodedData));
    }

    // The PNG's height, from the IHDR chunk: signature (8) + length (4) + "IHDR" (4), then width (4) + height (4).
    private static int PngHeight(ReadOnlyMemory<byte> png)
    {
        var b = png.Span;
        return b[20] << 24 | b[21] << 16 | b[22] << 8 | b[23];
    }
}
