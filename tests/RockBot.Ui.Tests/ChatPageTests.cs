using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using RockBot.Ui.Pages;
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
    private volatile string? _mainTitle; // the title the thread list carries for main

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
                new { id = "main", kind = "user", model = "strong", created = DateTimeOffset.UtcNow, lastActivity = DateTimeOffset.UtcNow, running = _mainRunning, title = _mainTitle },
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

        StringAssert.Contains(html, "label=\"Schedules\"");
        StringAssert.Contains(html, "schedule-1 &#xB7; local &#xB7; ", "the schedule thread reads its name, model and last activity");
        StringAssert.Contains(html, " &#xB7; working", "the running schedule thread says it is working");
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
    public async Task ThePrerenderedPage_LabelsAThread_WithItsTitle()
    {
        // The picker's option reads the conversation's title when it has one — the id only while
        // it has none — and the kind is the group's, not the option's.
        _mainTitle = "Trip plan";
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, html);
        StringAssert.Contains(html, "Trip plan &#xB7; strong &#xB7; ", "the titled thread shows its title, not its id");
        StringAssert.Contains(html, "schedule-1 &#xB7; local &#xB7; ", "the untitled thread keeps its id as its name");
        Assert.DoesNotContain("(schedule)", html, "the group says the kind; the option doesn't repeat it");
        StringAssert.Contains(html, "value=\"main\"", "the open thread is still the one chosen");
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


/// <summary>
/// Renaming and removing the open conversation: the Chat page's pencil and trash against a
/// recording handler standing in for the Host (the ServersPanelTests pattern). The rename input
/// swaps the picker and sends the title; Remove asks in the page — never in a browser dialog —
/// then the Host archives the conversation, its transcript copy leaves the browser's cache, and
/// the newest remaining thread opens; the Host's 409 refusal shows in the page's error.
/// </summary>
[TestClass]
public sealed class ChatThreadNamingTests
{
    private RecordingHandler _handler = null!;
    private BunitContext _ctx = null!;
    private FeedService _feed = null!;

    [TestInitialize]
    public void Init()
    {
        _handler = new RecordingHandler();
        var http = new HttpClient(_handler) { BaseAddress = new Uri("http://host.test/") };
        _ctx = new BunitContext();
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose; // the page's many chat.js calls need no setup
        var host = new HostClient(http, new StubFactory(http));
        _feed = new FeedService(host, NullLogger<FeedService>.Instance);
        _ctx.Services.AddSingleton(host);
        _ctx.Services.AddSingleton(_feed);
        _ctx.Services.AddSingleton(new UiOptions());
        // bUnit's authentication doubles, unauthenticated: the page's sign-out form (an
        // AuthorizeView) renders nothing for a user who is not signed in, and the transcript
        // cache and saved responses key off the anonymous user.
        _ctx.AddAuthorization().SetNotAuthorized();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _ctx.Dispose();
        _feed.Dispose();
    }

    [TestMethod]
    public void ThePicker_LabelsTheThread_WithItsTitle()
    {
        // CascadingAuthenticationState, as the app's Routes.razor gives the page: the sign-out
        // form's AuthorizeView and the page's own auth state both read it from there.
        var cut = _ctx.Render<CascadingAuthenticationState>(p => p.AddChildContent<Chat>());

        // The fake Host's threads: main titled "Trip plan", last active Dec 20; schedule-1
        // untitled, last active Dec 19 — both on the "strong" model, neither running, in UTC
        // (the browser's zone report hasn't landed; bUnit's loose interop reports none).
        cut.WaitForAssertion(() => Assert.Contains("Trip plan · strong · Dec 20, 12:00 AM", cut.Markup));
        Assert.Contains("schedule-1 · strong · Dec 19, 12:00 AM", cut.Markup);
    }

    [TestMethod]
    public async Task Rename_SwapsThePickerForAnInput_AndSendsTheTitle()
    {
        // CascadingAuthenticationState, as the app's Routes.razor gives the page: the sign-out
        // form's AuthorizeView and the page's own auth state both read it from there.
        var cut = _ctx.Render<CascadingAuthenticationState>(p => p.AddChildContent<Chat>());
        cut.WaitForAssertion(() => Assert.Contains("Trip plan", cut.Markup));

        // The pencil swaps the picker for the input, prefilled with the current title.
        await cut.Find("#rename-thread").ClickAsync();
        cut.WaitForAssertion(() => Assert.IsNotNull(cut.Find("#thread-rename")));
        Assert.DoesNotContain("thread-picker", cut.Markup, "the picker goes while the input is open");
        Assert.AreEqual("Trip plan", cut.Find("#thread-rename").GetAttribute("value"));

        await cut.Find("#thread-rename").InputAsync("  Holiday  ");
        await Button(cut, "Save name").ClickAsync();

        cut.WaitForAssertion(() =>
        {
            var patched = _handler.Of(HttpMethod.Patch, "/agui/threads/main").Single();
            Assert.AreEqual("Holiday", JsonNode.Parse(patched.Body!)!["title"]!.GetValue<string>(), "the title goes trimmed");
        });
        cut.WaitForAssertion(() => Assert.Contains("Holiday", cut.Markup));
        Assert.DoesNotContain("thread-rename", cut.Markup);
    }

    [TestMethod]
    public async Task Rename_AnEmptyTitle_ClearsIt_BackToTheId()
    {
        // CascadingAuthenticationState, as the app's Routes.razor gives the page: the sign-out
        // form's AuthorizeView and the page's own auth state both read it from there.
        var cut = _ctx.Render<CascadingAuthenticationState>(p => p.AddChildContent<Chat>());
        cut.WaitForAssertion(() => Assert.Contains("Trip plan", cut.Markup));

        await cut.Find("#rename-thread").ClickAsync();
        await cut.Find("#thread-rename").InputAsync("   ");
        await Button(cut, "Save name").ClickAsync();

        cut.WaitForAssertion(() => Assert.Contains("value=\"main\"", cut.Find("#thread-picker").OuterHtml));
    }

    [TestMethod]
    public async Task Rename_EscapeCancels_AndSendsNothing()
    {
        // CascadingAuthenticationState, as the app's Routes.razor gives the page: the sign-out
        // form's AuthorizeView and the page's own auth state both read it from there.
        var cut = _ctx.Render<CascadingAuthenticationState>(p => p.AddChildContent<Chat>());
        cut.WaitForAssertion(() => Assert.Contains("Trip plan", cut.Markup));

        await cut.Find("#rename-thread").ClickAsync();
        await cut.Find("#thread-rename").InputAsync("Holiday");
        await cut.Find("#thread-rename").KeyDownAsync(Key.Escape);

        cut.WaitForAssertion(() => Assert.DoesNotContain("thread-rename", cut.Markup));
        Assert.IsEmpty(_handler.Of(HttpMethod.Patch, "/agui/threads/main"));
        Assert.Contains("Trip plan", cut.Markup, "the title stays as it was");
    }

    [TestMethod]
    public async Task RenameAndRemove_AreDisabled_ForANewConversation()
    {
        // A conversation the Host doesn't know yet — the page's own new one — has no name to
        // give and nothing to remove.
        // CascadingAuthenticationState, as the app's Routes.razor gives the page: the sign-out
        // form's AuthorizeView and the page's own auth state both read it from there.
        var cut = _ctx.Render<CascadingAuthenticationState>(p => p.AddChildContent<Chat>());
        cut.WaitForAssertion(() => Assert.Contains("Trip plan", cut.Markup));

        await cut.Find("#new-chat").ClickAsync();

        cut.WaitForAssertion(() =>
        {
            Assert.IsTrue(cut.Find("#rename-thread").HasAttribute("disabled"));
            Assert.IsTrue(cut.Find("#remove-thread").HasAttribute("disabled"));
        });
    }

    [TestMethod]
    public async Task Remove_IsDisabled_WhileTheThreadWorks_SayStopItFirst()
    {
        _handler.Running.Add("main"); // the Host's list says main is working
        // CascadingAuthenticationState, as the app's Routes.razor gives the page: the sign-out
        // form's AuthorizeView and the page's own auth state both read it from there.
        var cut = _ctx.Render<CascadingAuthenticationState>(p => p.AddChildContent<Chat>());
        cut.WaitForAssertion(() => Assert.Contains("Trip plan", cut.Markup));

        var trash = cut.Find("#remove-thread");
        Assert.IsTrue(trash.HasAttribute("disabled"));
        Assert.AreEqual("Stop it first", trash.GetAttribute("title"));
    }

    [TestMethod]
    public async Task Remove_AsksFirst_ThenRemoves_AndOpensTheNewestRemainingThread()
    {
        // CascadingAuthenticationState, as the app's Routes.razor gives the page: the sign-out
        // form's AuthorizeView and the page's own auth state both read it from there.
        var cut = _ctx.Render<CascadingAuthenticationState>(p => p.AddChildContent<Chat>());
        cut.WaitForAssertion(() => Assert.Contains("Trip plan", cut.Markup));

        // The trash asks in the page; nothing goes to the Host before the confirm.
        await cut.Find("#remove-thread").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("Remove this conversation?", cut.Markup));
        Assert.IsEmpty(_handler.Of(HttpMethod.Delete, "/agui/threads/main"), "nothing sent before the confirm");

        // Cancel keeps the conversation.
        await Button(cut, "Cancel").ClickAsync();
        cut.WaitForAssertion(() => Assert.DoesNotContain("Remove this conversation?", cut.Markup));
        Assert.IsEmpty(_handler.Of(HttpMethod.Delete, "/agui/threads/main"));

        // Asking again and confirming: the Host archives it, the page drops its transcript copy
        // from the browser's cache, reads the list again and opens the newest remaining thread.
        await cut.Find("#remove-thread").ClickAsync();

        await Button(cut, "Remove").ClickAsync();

        cut.WaitForAssertion(() => Assert.AreEqual(1, _handler.Of(HttpMethod.Delete, "/agui/threads/main").Count()));
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("other", cut.Find("#thread-picker").GetAttribute("value"), "the newest remaining thread opens");
            Assert.Contains("Hello from other.", cut.Markup, "its transcript is on screen");
            Assert.DoesNotContain("Remove this conversation?", cut.Markup);
        });
        // The removed conversation's entry left the transcript cache: the last write the page
        // made carries no main.
        var lastWrite = _ctx.JSInterop.Invocations.Last(i => i.Identifier == "chatHelpers.setTranscriptCache");
        Assert.DoesNotContain("\"threadId\":\"main\"", lastWrite.Arguments[1] as string ?? "");
    }

    [TestMethod]
    public void AStoredTranscriptCache_OverTheCircuitsMessageLimit_IsReadAsAStream()
    {
        // As a plain interop result, a stored cache over the circuit's message limit closed the
        // connection on every open: the page stayed on screen but never followed the feed.
        var text = new string('x', 2 * 1024 * 1024);
        _ctx.JSInterop.Setup<IJSStreamReference?>("chatHelpers.getTranscriptCache", _ => true).SetResult(new StoredText(
            $$"""[{"threadId":"elsewhere","messages":[{"role":"user","text":"{{text}}","at":"2026-12-20T00:00:00Z"}]}]"""));

        var cut = _ctx.Render<CascadingAuthenticationState>(p => p.AddChildContent<Chat>());

        // The page read it whole: remembering main's transcript keeps the other conversation's.
        cut.WaitForAssertion(() =>
        {
            var write = _ctx.JSInterop.Invocations.Last(i => i.Identifier == "chatHelpers.setTranscriptCache").Arguments[1] as string ?? "";
            Assert.Contains("\"threadId\":\"main\"", write);
            Assert.IsTrue(write.Contains(text, StringComparison.Ordinal), "the other conversation's cached text is kept");
        });
        cut.WaitForAssertion(() => Assert.IsNotEmpty(_handler.Of(HttpMethod.Get, "/agui/notify"), "the page follows the feed"));
    }

    /// <summary>What chat.js hands the page for a stored list: its UTF-8 bytes, read as a stream.</summary>
    private sealed class StoredText(string text) : IJSStreamReference
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(text);

        public long Length => _bytes.Length;

        public ValueTask<Stream> OpenReadStreamAsync(long maxAllowedSize = 512000, CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(Length, maxAllowedSize);
            return ValueTask.FromResult<Stream>(new MemoryStream(_bytes));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestMethod]
    public async Task Remove_TheLastThreadGoes_AndANewConversationOpens()
    {
        _handler.KeepOnlyMain = true; // after the removal the list carries no user thread
        // CascadingAuthenticationState, as the app's Routes.razor gives the page: the sign-out
        // form's AuthorizeView and the page's own auth state both read it from there.
        var cut = _ctx.Render<CascadingAuthenticationState>(p => p.AddChildContent<Chat>());
        cut.WaitForAssertion(() => Assert.Contains("Trip plan", cut.Markup));

        await cut.Find("#remove-thread").ClickAsync();
        await Button(cut, "Remove").ClickAsync();

        cut.WaitForAssertion(() => Assert.AreEqual(1, _handler.Of(HttpMethod.Delete, "/agui/threads/main").Count()));
        cut.WaitForAssertion(() =>
        {
            var value = cut.Find("#thread-picker").GetAttribute("value");
            StringAssert.StartsWith(value, "web-", "a new conversation's id takes the page");
        });
    }

    [TestMethod]
    public async Task Remove_ARefusal_ShowsTheHostsMessage()
    {
        _handler.DeleteResponder = _ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent("""{"detail":"This conversation is working. Stop it first."}""", Encoding.UTF8, "application/json"),
        };
        // CascadingAuthenticationState, as the app's Routes.razor gives the page: the sign-out
        // form's AuthorizeView and the page's own auth state both read it from there.
        var cut = _ctx.Render<CascadingAuthenticationState>(p => p.AddChildContent<Chat>());
        cut.WaitForAssertion(() => Assert.Contains("Trip plan", cut.Markup));

        await cut.Find("#remove-thread").ClickAsync();
        await Button(cut, "Remove").ClickAsync();

        cut.WaitForAssertion(() => Assert.Contains("This conversation is working. Stop it first.", cut.Markup));
        Assert.Contains("thread-picker", cut.Markup, "the conversation stays");
    }

    [TestMethod]
    public async Task TheMoreMenu_HoldsWhatANarrowHeaderHides()
    {
        // app.css hides header-wide where the header doesn't fit, so each of those options needs
        // an item in the More menu, or a phone can't reach it.
        var cut = _ctx.Render<CascadingAuthenticationState>(p => p.AddChildContent<Chat>());
        cut.WaitForAssertion(() => Assert.Contains("Trip plan", cut.Markup));
        CollectionAssert.AreEquivalent(
            new[] { "Rename conversation", "Remove conversation", "Refresh", "Simple view: show agent details",
                "Toggle dark/light mode", "Activity feed", "Operations" },
            cut.FindAll(".chat-header button.header-wide").Select(b => b.GetAttribute("title")).ToArray(),
            "an option added to the bar as header-wide needs a menu item, and a line here");

        await cut.Find("#more-button").ClickAsync();

        CollectionAssert.AreEqual(
            new[] { "Rename conversation", "Remove conversation", "Make this Main", "Activity", "Operations", "Files", "Schedules",
                "Saved", "Agent info", "Refresh", "Show agent details", "🌙 Dark mode" },
            cut.FindAll(".more-menu [role^=menuitem]").Select(b => b.TextContent.Trim()).ToArray());
        Assert.IsNotNull(cut.Find("#menu-model-picker"));
    }

    [TestMethod]
    public async Task TheMoreMenu_RenamesAndRemoves_AsTheHeaderButtonsDo()
    {
        var cut = _ctx.Render<CascadingAuthenticationState>(p => p.AddChildContent<Chat>());
        cut.WaitForAssertion(() => Assert.Contains("Trip plan", cut.Markup));

        await cut.Find("#more-button").ClickAsync();
        await MenuItem(cut, "Remove conversation").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("Remove this conversation?", cut.Markup));
        Assert.IsEmpty(cut.FindAll(".more-menu-list"), "the menu closes");
        await Button(cut, "Cancel").ClickAsync();

        await cut.Find("#more-button").ClickAsync();
        await MenuItem(cut, "Rename conversation").ClickAsync();
        cut.WaitForAssertion(() => Assert.AreEqual("Trip plan", cut.Find("#thread-rename").GetAttribute("value")));
        Assert.IsEmpty(cut.FindAll(".more-menu-list"), "the menu closes");
    }

    private static IElement MenuItem<T>(IRenderedComponent<T> cut, string text) where T : IComponent =>
        cut.FindAll(".more-menu [role^=menuitem]").Single(b => b.TextContent.Trim() == text);
    /// <summary>A button by its accessible title, however the markup wraps it.</summary>
    private static IElement Button<T>(IRenderedComponent<T> cut, string title) where T : IComponent =>
        cut.FindAll("button").Single(b => b.GetAttribute("title") == title || b.TextContent.Trim() == title);

    /// <summary>The Host as the tests see it: every request is recorded; the thread list, the
    /// rename and the removal are answered from the fake Host's own state — titles by thread id
    /// and the ids removed — so a rename or a removal shows in the list the page reads back.</summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<Recorded> Requests { get; } = new();

        /// <summary>The titles the fake Host carries, by thread id.</summary>
        public Dictionary<string, string?> Titles { get; } = new(StringComparer.Ordinal)
        {
            ["main"] = "Trip plan",
            ["other"] = null,
            ["schedule-1"] = null,
        };

        /// <summary>The ids the fake Host has removed (archived): they leave its list.</summary>
        public HashSet<string> Removed { get; } = new(StringComparer.Ordinal);

        /// <summary>The ids its list says are working.</summary>
        public HashSet<string> Running { get; } = new(StringComparer.Ordinal);

        /// <summary>When set, the list after a removal carries no other user thread: main is the only one.</summary>
        public bool KeepOnlyMain { get; set; }

        /// <summary>Decides the DELETE answer when set (the 409 refusals); otherwise the delete goes through.</summary>
        public Func<HttpRequestMessage, HttpResponseMessage>? DeleteResponder { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue(new Recorded(request.Method, path, body));

            if (request.Method == HttpMethod.Patch && path.StartsWith("/agui/threads/", StringComparison.Ordinal))
            {
                var id = path["/agui/threads/".Length..];
                var title = JsonNode.Parse(body ?? "{}")!["title"]?.GetValue<string>();
                Titles[id] = string.IsNullOrWhiteSpace(title) ? null : title!.Trim();
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Delete && path.StartsWith("/agui/threads/", StringComparison.Ordinal))
            {
                if (DeleteResponder is { } refuse)
                    return refuse(request);
                Removed.Add(path["/agui/threads/".Length..]);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Get && path == "/agui/threads")
                return ThreadList();
            if (request.Method == HttpMethod.Get && path.EndsWith("/messages", StringComparison.Ordinal))
                return History(path.Split('/')[3]);
            if (path is "/approvals" or "/operations" or "/mcp/signin")
                return Json("[]");
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        public IEnumerable<Recorded> Of(HttpMethod method, string path) =>
            Requests.Where(r => r.Method == method && r.Path == path);

        private HttpResponseMessage ThreadList()
        {
            var list = new JsonArray();
            var all = new[] { ("main", "user"), ("other", "user"), ("schedule-1", "schedule") };
            foreach (var (id, kind) in all)
            {
                if (Removed.Contains(id) || (KeepOnlyMain && Removed.Contains("main") && id != "main" && kind == "user"))
                    continue;
                list.Add(new JsonObject
                {
                    ["id"] = id,
                    ["kind"] = kind,
                    ["model"] = "strong",
                    ["created"] = "2026-12-01T00:00:00Z",
                    ["lastActivity"] = id == "main" ? "2026-12-20T00:00:00Z" : "2026-12-19T00:00:00Z",
                    ["running"] = Running.Contains(id),
                    ["title"] = Titles.TryGetValue(id, out var title) ? title : null,
                });
            }
            return Json(new JsonObject { ["defaultModel"] = "strong", ["models"] = new JsonArray("strong"), ["threads"] = list }.ToJsonString());
        }

        private static HttpResponseMessage History(string id) =>
            Json(new JsonArray(new JsonObject
            {
                ["seq"] = 1L,
                ["role"] = "user",
                ["text"] = $"Hello from {id}.",
                ["at"] = "2026-12-20T00:00:00Z",
            }).ToJsonString());
    }

    private sealed record Recorded(HttpMethod Method, string Path, string? Body);

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    /// <summary>The stream factory the HostClient asks for; the tests never stream.</summary>
    private sealed class StubFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

}
