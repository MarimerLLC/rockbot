using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>The UI against a fake Host: the prerendered page shows the thread list and the loading
/// state — the transcript loads on the circuit's pass, which this suite cannot run — and the token
/// stays on the server.</summary>
[TestClass]
public sealed class ChatPageTests
{
    private const string Token = "ui-test-token";
    private WebApplication _host = null!;
    private string _hostUrl = "";
    private readonly ConcurrentQueue<string?> _authorizations = new();
    private WebApplicationFactory<Program> _ui = null!;
    private readonly ConcurrentQueue<string> _runBodies = new();
    private volatile string? _brokenThreads; // a content type to answer /agui/threads with garbage in
    private volatile bool _mainRunning; // whether the thread list says main is working
    private volatile string? _extraUserThread; // when set, a user thread newer than main rides the list

    [TestInitialize]
    public async Task Init()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _host = builder.Build();
        _host.Use(async (context, next) =>
        {
            _authorizations.Enqueue(context.Request.Headers.Authorization.ToString());
            await next();
        });
        _host.MapGet("/agui/threads", () =>
        {
            if (_brokenThreads is { } type)
                return Results.Text("<html>not json", type);
            // The Host lists most recently active first; _extraUserThread rides the list as a user
            // thread newer than main, when the test sets one.
            var threads = new List<object>
            {
                new { id = "main", kind = "user", model = "strong", created = DateTimeOffset.UtcNow, lastActivity = DateTimeOffset.UtcNow, running = _mainRunning },
                new { id = "schedule-1", kind = "schedule", model = "local", created = DateTimeOffset.UtcNow, lastActivity = DateTimeOffset.UtcNow, running = true },
            };
            if (_extraUserThread is { } extra)
                threads.Insert(0, new { id = extra, kind = "user", model = "strong", created = DateTimeOffset.UtcNow, lastActivity = DateTimeOffset.UtcNow.AddMinutes(5), running = false });
            return Results.Json(new { defaultModel = "strong", models = new[] { "strong", "local" }, threads });
        });
        _host.MapGet("/agui/threads/{id}/messages", (string id) => id == "main"
            ? Results.Json(new[]
            {
                new { seq = 1L, role = "user", text = "What is on today?", at = DateTimeOffset.UtcNow },
                new { seq = 2L, role = "assistant", text = "**Two** meetings.", at = DateTimeOffset.UtcNow },
                new { seq = 3L, role = "user", text = "[Event: watch]\nThe gate opened at dawn.", at = DateTimeOffset.UtcNow },
            })
            : id == _extraUserThread
                ? Results.Json(new[] { new { seq = 1L, role = "user", text = "The newest thread says hello.", at = DateTimeOffset.UtcNow } })
                : Results.NotFound());
        _host.MapPost("/agui/threads/{id}/cancel", (string id) => Results.Json(new { stopped = id == "main" }));
        _host.MapPost("/agui", async (HttpContext context) =>
        {
            var body = await new StreamReader(context.Request.Body).ReadToEndAsync();
            _runBodies.Enqueue(body);
            if (body.Contains("refuse me"))
                return Results.Json(new { error = "That thread is busy." }, statusCode: 409);
            context.Response.ContentType = "text/event-stream";
            foreach (var e in new[]
            {
                """{"type":"RUN_STARTED","threadId":"main","runId":"r1"}""",
                """{"type":"TEXT_MESSAGE_START","messageId":"m1","role":"assistant"}""",
                """{"type":"TEXT_MESSAGE_CONTENT","messageId":"m1","delta":"Hel"}""",
                """{"type":"TEXT_MESSAGE_CONTENT","messageId":"m1","delta":"lo"}""",
                """{"type":"TOOL_CALL_START","toolCallId":"t1","toolCallName":"shell"}""",
                """{"type":"TOOL_CALL_RESULT","toolCallId":"t1","content":"ok"}""",
                """{"type":"RUN_FINISHED","threadId":"main","runId":"r1"}""",
            })
                await context.Response.WriteAsync($"data: {e}\n\n");
            return Results.Empty;
        });
        _host.MapGet("/workspace/download", (string path) => path switch
        {
            "chart.png" => Results.Bytes([0x89, 0x50, 0x4E, 0x47], "application/octet-stream", "chart.png"),
            "report.html" => Results.Bytes("<h1>hi</h1>"u8.ToArray(), "application/octet-stream", "report.html"),
            "docs/a b.pdf" => Results.Bytes("%PDF"u8.ToArray(), "application/octet-stream", "a b.pdf"),
            "data.bin" => Results.Bytes([1, 2, 3], "application/octet-stream", "data.bin"),
            _ => Results.NotFound(),
        });
        await _host.StartAsync();
        _hostUrl = _host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        _ui = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Host:Url", _hostUrl);
            b.UseSetting("Host:AccessToken", Token);
        });
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _ui.DisposeAsync();
        await _host.DisposeAsync();
    }

    [TestMethod]
    public async Task ThePrerenderedPage_ShowsTheThreadList_AndTheLoadingState_NotATranscript()
    {
        // The prerender pass has no JavaScript: it cannot read the browser's remembered thread, so
        // it picks the newest user thread for the picker and loads no transcript — one loaded
        // there would be replaced when the circuit's pass opens the remembered one, a visible
        // switch. The circuit's pass loads the history; this suite cannot run it.
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, html);

        StringAssert.Contains(html, "schedule-1 (schedule)");
        StringAssert.Contains(html, "Loading…");
        Assert.DoesNotContain("What is on today?", html, "the transcript loads on the circuit's pass, not the prerender");
        Assert.DoesNotContain(Token, html, "the Host token never reaches the browser");
        Assert.IsGreaterThanOrEqualTo(2, _authorizations.Count);
        Assert.IsTrue(_authorizations.All(a => a == $"Bearer {Token}"));
    }

    [TestMethod]
    public async Task ThePrerenderedPage_PicksTheNewestUserThread_NotAnOlderOne()
    {
        // The prerendered page cannot know the conversation the reader was last in (no
        // localStorage there), so it picks the newest user thread — not the first one the list
        // carries nor a default named "main" — for the picker; its transcript, like every
        // transcript here, loads on the circuit's pass.
        _extraUserThread = "recent";
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, html);
        StringAssert.Contains(html, "value=\"recent\"", "the newest user thread is the open one");
        Assert.DoesNotContain("The newest thread says hello.", html, "its transcript loads on the circuit's pass, not the prerender");
        Assert.DoesNotContain("What is on today?", html, "the older user thread's transcript stays shut");
    }

    [TestMethod]
    public async Task ThePage_HostsTheConnectionPillAndTheActivityButton()
    {
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        // The pill starts reconnecting (the feed loop begins with the circuit) and offers the
        // version popover; the activity button opens the feed's panel.
        StringAssert.Contains(html, "conn-pill");
        StringAssert.Contains(html, "Reconnecting");
        StringAssert.Contains(html, "rb-version-popover");
        StringAssert.Contains(html, "Activity feed");
        StringAssert.Contains(html, "rb-activity-panel");
    }

    [TestMethod]
    [DataRow("application/json")]
    [DataRow("text/html")]
    public async Task AnAnswerThatIsNotAThreadList_ShowsTheError_NotA500(string type)
    {
        _brokenThreads = type;
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, html);
        StringAssert.Contains(html, "Can&#x27;t reach RockBot&#x27;s Host");
    }

    [TestMethod]
    public async Task Health_IsAnonymous()
    {
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/health");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task Run_PostsTheMessageAndModel_AndYieldsTheEvents()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        var types = new List<string>();
        await foreach (var e in host.RunAsync("main", "Say hello", "local"))
            types.Add(e.GetProperty("type").GetString()!);

        CollectionAssert.AreEqual(new[] { "RUN_STARTED", "TEXT_MESSAGE_START", "TEXT_MESSAGE_CONTENT", "TEXT_MESSAGE_CONTENT",
            "TOOL_CALL_START", "TOOL_CALL_RESULT", "RUN_FINISHED" }, types);
        Assert.IsTrue(_runBodies.TryDequeue(out var body));
        using var input = System.Text.Json.JsonDocument.Parse(body);
        Assert.AreEqual("main", input.RootElement.GetProperty("threadId").GetString());
        Assert.AreEqual("local", input.RootElement.GetProperty("forwardedProps").GetProperty("model").GetString());
        var message = input.RootElement.GetProperty("messages")[0];
        Assert.AreEqual("user", message.GetProperty("role").GetString());
        Assert.AreEqual("Say hello", message.GetProperty("content").GetString());
        Assert.IsTrue(_authorizations.All(a => a == $"Bearer {Token}"));
    }

    [TestMethod]
    public async Task Run_TheHostsRefusal_IsItsReason()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        var ex = await Assert.ThrowsExactlyAsync<HostRefusedException>(async () =>
        {
            await foreach (var _ in host.RunAsync("main", "refuse me", null)) { }
        });
        Assert.AreEqual("That thread is busy.", ex.Message);
    }

    [TestMethod]
    public async Task ARunningUserThread_ShowsStopBesideSend_NotInsteadOfIt()
    {
        _mainRunning = true; // the thread list says main is working (another client started its run)
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        // #988: the Send button stays; the Stop button shows beside it while the user thread runs.
        StringAssert.Contains(html, "btn-send");
        StringAssert.Contains(html, "composer-cancel");
    }

    [TestMethod]
    public async Task Stop_PostsToTheThreadsCancel_AndSaysWhetherARunStopped()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();

        Assert.IsTrue(await host.StopRunAsync("main"));
        Assert.IsFalse(await host.StopRunAsync("elsewhere"));
        Assert.IsTrue(_authorizations.All(a => a == $"Bearer {Token}"));
    }

    [TestMethod]
    [DataRow("chart.png", "image/png", "sandbox; default-src 'none'")]
    [DataRow("report.html", "text/html; charset=utf-8", "sandbox allow-scripts")]
    [DataRow("docs/a%20b.pdf", "application/pdf", "")]
    [DataRow("data.bin", "application/octet-stream", null)]
    public async Task WorkspaceRaw_ServesTheFile_WithItsTypeAndSandbox(string path, string type, string? policy)
    {
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync($"/workspace/raw/{path}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(type, response.Content.Headers.ContentType!.ToString());
        Assert.AreEqual("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        var csp = response.Headers.TryGetValues("Content-Security-Policy", out var values) ? values.Single() : null;
        if (policy == "")
        {
            Assert.IsNull(csp, "a PDF isn't sandboxed: the browser's viewer would refuse it");
        }
        else if (policy is null)
        {
            Assert.IsNull(csp);
            Assert.AreEqual("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        }
        else
        {
            StringAssert.StartsWith(csp, policy);
        }
    }

    [TestMethod]
    public async Task WorkspaceRaw_AMissingFile_Is404()
    {
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/workspace/raw/nope.png");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public void Markdown_WorkspaceLinks_PointAtTheUi_OtherLinksDoNot()
    {
        var html = SafeMarkdownRenderer.RenderSafe(
            "![chart](charts/q4%20sales.png) ![abs](/work/out.svg) [report](report.html) [site](https://example.com/a.png) [mine](/ui/x.png) [top](#top)");

        StringAssert.Contains(html, "src=\"/workspace/raw/charts/q4%20sales.png\"");
        StringAssert.Contains(html, "src=\"/workspace/raw/out.svg\"");
        StringAssert.Contains(html, "href=\"/workspace/raw/report.html\" target=\"_blank\" rel=\"noopener noreferrer\"");
        StringAssert.Contains(html, "href=\"https://example.com/a.png\"");
        StringAssert.Contains(html, "href=\"/ui/x.png\"");
        StringAssert.Contains(html, "href=\"#top\"");
        CollectionAssert.AreEqual(new[] { "report.html" }, SafeMarkdownRenderer.LinkedPages(html).ToArray());
    }

    [TestMethod]
    public async Task ServerSentEvents_JoinsMultiLineData_AndSkipsOtherFields()
    {
        var stream = new MemoryStream("event: x\ndata: one\ndata: two\n\n: comment\ndata:three\n\n"u8.ToArray());
        var data = new List<string>();
        await foreach (var d in ServerSentEvents.ReadDataAsync(stream))
            data.Add(d);
        CollectionAssert.AreEqual(new[] { "one\ntwo", "three" }, data);
    }

    [TestMethod]
    [DataRow("", "token")]
    [DataRow("not a url", "token")]
    [DataRow("http://host:8080", "")]
    public void MissingConnectionSettings_AreRefused(string url, string token) =>
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            HostClient.Validate(new HostConnectionOptions { Url = url, AccessToken = token }));
}
