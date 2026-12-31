using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Ui.Pages;
using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>The one Main chat: which conversation opens, the feed items between its messages, the older
/// pages, and what another device does in the open conversation.</summary>
[TestClass]
public sealed class MainChatTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);
    private FakeHost _host = null!;
    private BunitContext _ctx = null!;
    private FeedService _feed = null!;

    [TestInitialize]
    public void Init()
    {
        BunitContext.DefaultWaitTimeout = TimeSpan.FromSeconds(10); // a busy build machine
        _host = new FakeHost();
        var http = new HttpClient(_host) { BaseAddress = new Uri("http://host.test/") };
        _ctx = new BunitContext();
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var client = new HostClient(http, new StubFactory(http));
        _feed = new FeedService(client, NullLogger<FeedService>.Instance);
        _ctx.Services.AddSingleton(client);
        _ctx.Services.AddSingleton(_feed);
        _ctx.Services.AddSingleton(new UiOptions());
        _ctx.AddAuthorization().SetNotAuthorized();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _ctx.Dispose();
        _feed.Dispose();
    }

    private IRenderedComponent<CascadingAuthenticationState> Open() =>
        _ctx.Render<CascadingAuthenticationState>(p => p.AddChildContent<Chat>());

    /// <summary>Opens the page and waits for the look it takes once the feed has connected.</summary>
    private async Task<IRenderedComponent<CascadingAuthenticationState>> OpenSettledAsync(string thread = "main")
    {
        var cut = Open();
        cut.WaitForAssertion(() => Assert.IsGreaterThanOrEqualTo(2, _host.Of($"/agui/threads/{thread}/messages").Count()));
        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), $"{thread} 1"));
        await cut.InvokeAsync(() => { }); // the page has taken it in
        return cut;
    }

    private static string[] Entries(IRenderedComponent<CascadingAuthenticationState> cut) =>
        [.. cut.FindAll(".chat-messages .message-content").Select(e => e.TextContent.Trim())];

    // ── Which conversation opens ───────────────────────────────────────────

    [TestMethod]
    public void AFreshBrowser_OpensMain_ThoughATopicIsNewer()
    {
        var cut = Open();

        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "main 1"));
        CollectionAssert.AreEqual(new[] { "Main", "Chats", "Schedules" },
            cut.FindAll("#thread-picker optgroup").Select(g => g.GetAttribute("label")).ToArray());
        Assert.IsEmpty(cut.FindAll("#back-to-main"));
        Assert.IsTrue(cut.Find("#remove-thread").HasAttribute("disabled"), "Main can't be removed");
    }

    [TestMethod]
    public async Task AReload_StaysInTheTabsSideTopic_AndBackToMainOpensMain()
    {
        _ctx.JSInterop.Setup<string?>("chatHelpers.getTabThread", _ => true).SetResult("topic");
        var cut = Open();

        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "topic 1"));
        Assert.IsEmpty(cut.FindAll(".feed-card"), "the feed is Main's");
        await cut.Find("#back-to-main").ClickAsync();

        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "main 1"));
        Assert.IsEmpty(cut.FindAll("#back-to-main"));
        var last = _ctx.JSInterop.Invocations["chatHelpers.setOpenThread"].Last();
        Assert.AreEqual("main", last.Arguments[1]);
        Assert.IsTrue((bool)last.Arguments[2]!, "a tab on Main follows Main, whichever conversation that becomes");
    }

    [TestMethod]
    public void Choose_TheTabsThread_ThenMain_ThenTheRemembered()
    {
        ThreadInfo[] threads = [User("a"), User("b"), User("main"), new("s", "schedule", "m", T0, T0, false)];

        Assert.AreEqual("a", ThreadChoice.Choose(threads, "b", "main", "a"));
        Assert.AreEqual("main", ThreadChoice.Choose(threads, "b", "main", "gone"));
        Assert.AreEqual("main", ThreadChoice.Choose(threads, "b", "main", "s"), "a schedule's session isn't reopened");
        Assert.AreEqual("b", ThreadChoice.Choose(threads, "b", null, ""));
    }

    [TestMethod]
    public async Task MakeThisMain_AsksTheHost_AndTheFeedAppears()
    {
        _host.Main = null;
        _host.Feed.Add(Note(1, "sched", T0.AddMinutes(5), "Morning briefing"));
        _ctx.JSInterop.Setup<string?>("chatHelpers.getOpenThread", _ => true).SetResult("main");
        var cut = Open();
        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "main 1"));
        Assert.IsEmpty(cut.FindAll(".feed-card"));

        await cut.Find("#more-button").ClickAsync();
        await cut.Find("#set-main").ClickAsync();

        cut.WaitForAssertion(() => Assert.HasCount(1, cut.FindAll(".feed-card")));
        Assert.AreEqual("main", _host.Main);

        await cut.Find("#more-button").ClickAsync();
        Assert.Contains("Stop using as Main", cut.Find("#set-main").TextContent);
        await cut.Find("#set-main").ClickAsync();

        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll(".feed-card")));
        Assert.IsNull(_host.Main);
        CollectionAssert.Contains(Entries(cut), "main 1", "the conversation itself is as it was");
    }

    [TestMethod]
    public async Task MakeThisMain_Refused_SaysWhy()
    {
        _host.Main = null;
        _host.RefuseMain = true;
        var cut = Open();
        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "topic 1"));

        await cut.Find("#more-button").ClickAsync();
        await cut.Find("#set-main").ClickAsync();

        cut.WaitForAssertion(() => Assert.Contains("It is archived.", cut.Markup));
    }

    // ── The feed in Main ───────────────────────────────────────────────────

    [TestMethod]
    public async Task FeedItems_StandBetweenTheMessages_ByTime_WithTheirSource()
    {
        _host.Messages["main"] = [Message(1, "user", "question", T0), Message(2, "assistant", "answer", T0.AddMinutes(10))];
        _host.Feed.Add(Note(1, "sched", T0.AddMinutes(-60), "before Main was made"));
        _host.Feed.Add(Note(2, "sched", T0.AddMinutes(5), "in between"));
        _host.Feed.Add(Note(3, "main", T0.AddMinutes(10), "answer"));
        _host.Feed.Add(Note(4, "sched", T0.AddMinutes(20), "# Briefing\n" + new string('x', 2000)));

        var cut = Open();

        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll(".feed-card")));
        var entries = Entries(cut);
        CollectionAssert.AreEqual(new[] { "question", "in between", "answer" }, entries[..3]);
        Assert.HasCount(1, cut.FindAll(".user-bubble"), "a feed item never looks like the user's words");
        var card = cut.FindAll(".feed-card")[0];
        Assert.Contains("From Morning news", card.TextContent);
        var folded = cut.FindAll(".feed-card details").Single();
        Assert.AreEqual("Briefing", folded.QuerySelector(".feed-card-first")!.TextContent);
        Assert.IsFalse(folded.HasAttribute("open"), "a long item is folded");

        await card.QuerySelector(".activity-link")!.ClickAsync();
        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "sched 1"));
        Assert.IsNotNull(cut.Find("#back-to-main"));
    }

    [TestMethod]
    public async Task ANewFeedItem_AppearsInMain_AndWaitsForARunToEnd()
    {
        var cut = await OpenSettledAsync();
        var loads = _host.Of("/agui/threads/main/messages").Count();

        await _host.NotifyAsync(Note(1, "sched", DateTimeOffset.UtcNow, "first item"));
        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "first item"));
        Assert.HasCount(loads, _host.Of("/agui/threads/main/messages"), "a feed item needs no reload");

        cut.Find(".composer textarea").Input("hello");
        var send = cut.Find(".composer form").SubmitAsync();
        await _host.RunAsync("""{"type":"RUN_STARTED","threadId":"main","runId":"r1"}""",
            """{"type":"TEXT_MESSAGE_START","messageId":"m1"}""", """{"type":"TEXT_MESSAGE_CONTENT","messageId":"m1","delta":"a reply"}""");
        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "a reply"));
        await _host.NotifyAsync(Note(2, "sched", DateTimeOffset.UtcNow, "second item"));
        cut.WaitForAssertion(() => Assert.HasCount(2, _feed.Notifications));
        await Task.Delay(500);
        CollectionAssert.DoesNotContain(Entries(cut), "second item", "it must not split the reply being written");

        await _host.RunAsync("""{"type":"TEXT_MESSAGE_END","messageId":"m1"}""", """{"type":"RUN_FINISHED","threadId":"main","runId":"r1"}""");
        await _host.EndRunAsync();
        await send;
        cut.WaitForAssertion(() => CollectionAssert.IsSubsetOf(new[] { "hello", "a reply", "second item" }, Entries(cut)));
        Assert.HasCount(1, _host.Of("/agui"), "a feed item sends the agent nothing");
    }

    // ── Older messages ─────────────────────────────────────────────────────

    [TestMethod]
    public async Task OlderMessages_ComeOnDemand_WithTheirFeedItems()
    {
        _host.Messages["main"] = [.. Enumerable.Range(1, 150).Select(i => Message(i, "user", $"m{i}", T0.AddMinutes(i)))];
        _host.Feed.Add(Note(1, "sched", T0.AddMinutes(20.5), "early item"));
        _host.Feed.Add(Note(2, "sched", T0.AddMinutes(120.5), "late item"));

        var cut = Open();

        cut.WaitForAssertion(() => Assert.HasCount(101, Entries(cut)));
        Assert.AreEqual("m51", Entries(cut)[0]);
        CollectionAssert.DoesNotContain(Entries(cut), "early item");

        await cut.Find("#show-older").ClickAsync();

        cut.WaitForAssertion(() => Assert.HasCount(152, Entries(cut)));
        var entries = Entries(cut);
        Assert.AreEqual("m1", entries[0]);
        Assert.AreEqual("early item", entries[20]);
        Assert.AreEqual("m51", entries[51]);
        Assert.IsEmpty(cut.FindAll("#show-older"), "nothing older is left");
    }

    [TestMethod]
    public void AHostFromBeforeMain_StillWorks()
    {
        _host.Old = true;
        _host.Messages["topic"] = [.. Enumerable.Range(1, 150).Select(i => Message(i, "user", $"m{i}", T0.AddMinutes(i)))];

        var cut = Open();

        cut.WaitForAssertion(() => Assert.HasCount(150, Entries(cut)));
        Assert.IsEmpty(cut.FindAll("#show-older"));
        Assert.IsEmpty(cut.FindAll("#back-to-main"));
    }

    // ── Another device ─────────────────────────────────────────────────────

    [TestMethod]
    public async Task WhatAnotherDeviceSends_Shows_ButThePagesOwnRunIsNotReloaded()
    {
        _ctx.JSInterop.Setup<string>("chatHelpers.getDetailLevel").SetResult("detailed");
        var cut = await OpenSettledAsync();

        _host.Messages["main"].Add(Message(2, "user", "from the phone", T0.AddMinutes(1)));
        await _host.NewsAsync("main", "other", "input");
        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "from the phone"));

        cut.Find(".composer textarea").Input("from here");
        var send = cut.Find(".composer form").SubmitAsync();
        await _host.RunAsync("""{"type":"RUN_STARTED","threadId":"main","runId":"mine"}""", """{"type":"TOOL_CALL_START","toolCallId":"t","toolCallName":"shell"}""",
            """{"type":"RUN_FINISHED","threadId":"main","runId":"mine"}""");
        await _host.EndRunAsync();
        await send;
        var loads = _host.Of("/agui/threads/main/messages").Count();
        await _host.NewsAsync("main", "mine", "input");
        await _host.NewsAsync("main", "mine", "end");
        await Task.Delay(800);
        Assert.HasCount(loads, _host.Of("/agui/threads/main/messages"));
        Assert.HasCount(1, cut.FindAll(".tool-call-card"), "the run's tool cards stay");

        // A second message in the same run came from another device.
        _host.Messages["main"].Add(Message(3, "assistant", "to both", T0.AddMinutes(2)));
        await _host.NewsAsync("main", "mine", "input");
        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "to both"));
    }

    [TestMethod]
    public async Task AnotherDeviceChoosingMain_ShowsHereWithTheNextList()
    {
        _host.Main = null;
        _host.Feed.Add(Note(1, "sched", T0.AddMinutes(5), "Morning briefing"));
        var cut = Open();
        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "topic 1"));

        _host.Main = "topic";
        await _host.NewsAsync("elsewhere", "r", "end");

        cut.WaitForAssertion(() => Assert.HasCount(1, cut.FindAll(".feed-card")));
    }

    [TestMethod]
    public void WhatWasSentWhileTheFeedConnected_ShowsOnceItHas()
    {
        _host.HoldFeed = new TaskCompletionSource();
        var cut = Open();
        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "main 1"));

        _host.Messages["main"].Add(Message(2, "user", "from the phone", T0.AddMinutes(1)));
        _host.HoldFeed.SetResult();

        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "from the phone"));
    }

    [TestMethod]
    public async Task AFailureOutsideAnyRun_KeepsItsNoteOnScreen()
    {
        var cut = await OpenSettledAsync();
        cut.Find(".composer textarea").Input("hello");
        var send = cut.Find(".composer form").SubmitAsync();
        await _host.RunAsync("""{"type":"RUN_ERROR","message":"The session could not run: broken"}""");
        await _host.EndRunAsync();
        await send;

        await _host.NewsAsync("main", "", "end");
        await Task.Delay(800);

        Assert.Contains("The session could not run: broken", cut.Markup);
    }

    // ── What the reader does while something loads ─────────────────────────

    [TestMethod]
    public async Task LeavingMain_WhileOlderMessagesCome_KeepsThemOutOfTheTopic()
    {
        _host.Messages["main"] = [.. Enumerable.Range(1, 150).Select(i => Message(i, "user", $"m{i}", T0.AddMinutes(i)))];
        _host.Messages["topic"] = [Message(200, "user", "topic 1", T0)]; // no number in common, so a mix-up would show
        var keepPlace = _ctx.JSInterop.SetupVoid("chatHelpers.keepPlace", _ => true);
        var cut = Open();
        cut.WaitForAssertion(() => Assert.HasCount(100, Entries(cut)));

        var older = cut.Find("#show-older").ClickAsync();
        cut.WaitForAssertion(() => Assert.HasCount(1, keepPlace.Invocations));
        await cut.Find("#thread-picker").ChangeAsync("topic");
        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "topic 1"));
        keepPlace.SetVoidResult();
        await older;
        await cut.InvokeAsync(() => { });

        CollectionAssert.AreEqual(new[] { "topic 1" }, Entries(cut));
    }

    [TestMethod]
    public async Task SendingBeforeTheHistoryArrives_ShowsItAfterTheRun()
    {
        var cut = await OpenSettledAsync();
        _host.HoldMessages = new TaskCompletionSource();
        var select = cut.Find("#thread-picker").ChangeAsync("topic");
        cut.WaitForAssertion(() => Assert.HasCount(1, _host.Of("/agui/threads/topic/messages")));
        cut.Find(".composer textarea").Input("hello");
        var send = cut.Find(".composer form").SubmitAsync();
        await _host.RunAsync("""{"type":"RUN_STARTED","threadId":"topic","runId":"r1"}""");
        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "hello"));
        _host.HoldMessages.SetResult();
        await select;
        CollectionAssert.DoesNotContain(Entries(cut), "topic 1", "the reply is being written");

        _host.Messages["topic"].Add(Message(2, "user", "hello", T0.AddMinutes(1)));
        await _host.RunAsync("""{"type":"RUN_FINISHED","threadId":"topic","runId":"r1"}""");
        await _host.EndRunAsync();
        await send;

        cut.WaitForAssertion(() => CollectionAssert.AreEqual(new[] { "topic 1", "hello" }, Entries(cut)));
    }

    [TestMethod]
    public async Task WritingInTheConversationOpenedOffline_StaysThere()
    {
        _ctx.JSInterop.Setup<string?>("chatHelpers.getOpenThread", _ => true).SetResult("topic");
        _host.Down = true;
        _host.HoldFeed = new TaskCompletionSource(); // connecting would settle on Main before the message is sent
        var cut = Open();
        cut.WaitForAssertion(() => Assert.Contains("reach RockBot", cut.Markup));

        _host.Down = false;
        cut.Find(".composer textarea").Input("hello");
        var send = cut.Find(".composer form").SubmitAsync();
        await _host.RunAsync("""{"type":"RUN_STARTED","threadId":"topic","runId":"r1"}""", """{"type":"RUN_FINISHED","threadId":"topic","runId":"r1"}""");
        await _host.EndRunAsync();
        await send;
        await cut.Find("[title=Refresh]").ClickAsync();

        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "topic 1"));
        Assert.IsNotNull(cut.Find("#back-to-main"), "it did not jump to Main");
    }

    [TestMethod]
    public void AHostBackBeforeTheCacheRetry_OpensMain_WithoutTheError()
    {
        _ctx.JSInterop.Setup<string?>("chatHelpers.getOpenThread", _ => true).SetResult("topic");
        _host.Down = true;
        var cut = Open();
        cut.WaitForAssertion(() => Assert.Contains("reach RockBot", cut.Markup));

        _host.Down = false; // the feed connects at its next try, 5 seconds after the first

        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "main 1"), TimeSpan.FromSeconds(20));
        Assert.DoesNotContain("reach RockBot", cut.Markup);
        Assert.IsEmpty(cut.FindAll("#back-to-main"));
    }

    [TestMethod]
    public async Task AReloadDuringAnUpload_KeepsTheMessageAndItsReply()
    {
        var cut = await OpenSettledAsync();
        _host.HoldUpload = new TaskCompletionSource();
        cut.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>().UploadFiles(InputFileContent.CreateFromText("text", "a.txt"));
        cut.WaitForAssertion(() => Assert.Contains("a.txt", cut.Markup));
        cut.Find(".composer textarea").Input("with a file");
        var send = cut.Find(".composer form").SubmitAsync();
        cut.WaitForAssertion(() => Assert.HasCount(1, _host.Of("/workspace/uploads")));

        _host.Messages["main"].Add(Message(2, "user", "from the phone", T0.AddMinutes(1)));
        await _host.NewsAsync("main", "other", "input");
        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "from the phone"));
        _host.HoldUpload.SetResult();
        await _host.RunAsync("""{"type":"RUN_STARTED","threadId":"main","runId":"r1"}""", """{"type":"RUN_FINISHED","threadId":"main","runId":"r1"}""");
        await _host.EndRunAsync();
        await send;

        Assert.Contains("with a file", cut.Find(".chat-messages").TextContent);
    }

    // ── What counts as read ────────────────────────────────────────────────

    [TestMethod]
    public async Task Main_ReadsOnlyTheFeedItemsItShows()
    {
        _host.Messages["main"] = [.. Enumerable.Range(1, 150).Select(i => Message(i, "user", $"m{i}", T0.AddMinutes(i)))];
        Notification before = Note(1, "sched", T0.AddMinutes(-60), "before Main was made"),
            behind = Note(2, "sched", T0.AddMinutes(20.5), "behind Show older"), shown = Note(3, "sched", T0.AddMinutes(120.5), "shown");
        _host.Feed.AddRange([before, behind, shown]);
        _ctx.JSInterop.Setup<bool>("chatHelpers.isVisible").SetResult(true);
        var cut = Open();
        cut.WaitForAssertion(() => CollectionAssert.Contains(Entries(cut), "shown"));

        foreach (var note in new[] { before, behind, shown })
            await _host.NotifyAsync(note);
        cut.WaitForAssertion(() => Assert.HasCount(3, _feed.Notifications));
        cut.WaitForAssertion(() => Assert.AreEqual(2, _feed.UnreadCount));

        await cut.Find("#show-older").ClickAsync();
        cut.WaitForAssertion(() => Assert.AreEqual(1, _feed.UnreadCount));
    }

    // ── Timeline ───────────────────────────────────────────────────────────

    [TestMethod]
    public void AReload_KeepsTheOlderPages_AndTheSameEntries_UnlessItWouldLeaveAGap()
    {
        var timeline = new Timeline();
        var first = timeline.Show(Page(older: true, 101, 200));
        timeline.ShowOlder(Page(older: false, 1, 100));

        var reloaded = timeline.Show(Page(older: true, 111, 210));
        Assert.HasCount(210, reloaded);
        Assert.AreSame(first[0], reloaded[100]);
        Assert.IsFalse(timeline.HasOlder);

        Assert.HasCount(100, timeline.Show(Page(older: true, 400, 499)), "messages 211 to 399 are missing: start over");
        Assert.IsTrue(timeline.HasOlder);
    }

    [TestMethod]
    public async Task AStretchWithTooManyFeedItems_IsCut_AndGoesOnWithTheNextPage()
    {
        _host.Messages["main"] = [Message(1, "user", "old", T0), Message(2, "user", "new", T0.AddMinutes(1000))];
        for (var i = 1; i <= 250; i++)
            _host.Feed.Add(Note(i, "sched", T0.AddMinutes(i), $"item {i}"));
        var client = _ctx.Services.GetRequiredService<HostClient>();
        var timeline = new Timeline();

        var items = timeline.Show(await timeline.FetchAsync(client, "main", T0));
        Assert.HasCount(201, items);
        Assert.IsTrue(timeline.HasOlder);
        Assert.AreEqual("item 51", items[0].Text.ToString());

        var older = timeline.ShowOlder(await timeline.FetchAsync(client, "main", T0, older: true));
        Assert.HasCount(51, older);
        Assert.AreEqual("old", older[0].Text.ToString());
        Assert.IsFalse(timeline.HasOlder);
    }

    private static TimelinePage Page(bool older, int from, int to) => new("t", false,
        [.. Enumerable.Range(from, to - from + 1).Select(i => Message(i, "user", $"m{i}", T0.AddMinutes(i)))], [],
        older ? T0.AddMinutes(from) : DateTimeOffset.MinValue, older);

    private static ThreadInfo User(string id) => new(id, "user", "m", T0, T0, false);
    private static HistoryMessage Message(long seq, string role, string text, DateTimeOffset at) => new(seq, role, text, at);
    private static Notification Note(long id, string session, DateTimeOffset at, string text) => new(id, session, "r", "schedule", text, at);

    private sealed class StubFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    /// <summary>A Host with Main, a newer side topic and a schedule's session; the feed's stream and
    /// the run's stay open for the test to write to.</summary>
    private sealed class FakeHost : HttpMessageHandler
    {
        private readonly Pipe _notify = new();
        private readonly Pipe _run = new();
        private readonly ConcurrentQueue<string> _requests = new();

        public string? Main { get; set; } = "main";
        public bool Old { get; set; }
        public bool RefuseMain { get; set; }
        public bool Down { get; set; }
        public TaskCompletionSource? HoldFeed { get; set; }
        public TaskCompletionSource? HoldMessages { get; set; }
        public TaskCompletionSource? HoldUpload { get; set; }
        public List<Notification> Feed { get; } = [];
        public Dictionary<string, List<HistoryMessage>> Messages { get; } = new()
        {
            ["main"] = [Message(1, "user", "main 1", T0)],
            ["topic"] = [Message(1, "user", "topic 1", T0)],
            ["sched"] = [Message(1, "assistant", "sched 1", T0)],
        };

        public IEnumerable<string> Of(string path) => _requests.Where(r => r == path);

        public Task NotifyAsync(Notification n) => WriteAsync(_notify, JsonSerializer.Serialize(
            new { type = "CUSTOM", name = "rockbot.notification", value = n }, JsonSerializerOptions.Web));
        public Task NewsAsync(string threadId, string runId, string kind) => WriteAsync(_notify, JsonSerializer.Serialize(
            new { type = "CUSTOM", name = "rockbot.thread", value = new { threadId, runId, kind } }));
        public async Task RunAsync(params string[] events)
        {
            foreach (var e in events)
                await WriteAsync(_run, e);
        }
        public Task EndRunAsync() => _run.Writer.CompleteAsync().AsTask();

        private static async Task WriteAsync(Pipe pipe, string data) =>
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes($"data: {data}\n\n"));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Down)
                throw new HttpRequestException("down");
            var answer = Answer(request);
            var path = request.RequestUri!.AbsolutePath;
            if ((path == "/agui/notify" ? HoldFeed : path == "/workspace/uploads" ? HoldUpload
                : path.EndsWith("/messages", StringComparison.Ordinal) ? HoldMessages : null) is { } hold)
                await hold.Task.WaitAsync(ct);
            return answer;
        }

        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
            _requests.Enqueue(path);
            if (path == "/agui/notify")
                return Stream(_notify);
            if (path == "/agui")
                return Stream(_run);
            if (path == "/agui/threads")
            {
                ThreadInfo[] threads = [
                    new("topic", "user", "strong", T0, T0.AddHours(2), false), new("main", "user", "strong", T0, T0.AddHours(1), false),
                    new("sched", "schedule", "strong", T0, T0, false, "Morning news")];
                return Json(Old
                    ? new { defaultModel = "strong", models = new[] { "strong" }, threads }
                    : new { defaultModel = "strong", models = new[] { "strong" }, threads, main = Main });
            }
            if (path.EndsWith("/main", StringComparison.Ordinal))
            {
                if (RefuseMain)
                    return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("""{"error":"It is archived."}""") };
                Main = request.Method == HttpMethod.Put ? path.Split('/')[3] : null;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (path.EndsWith("/messages", StringComparison.Ordinal))
            {
                IEnumerable<HistoryMessage> messages = Messages[path.Split('/')[3]];
                if (!Old && query["before"] is { } before)
                    messages = messages.Where(m => m.Seq < long.Parse(before));
                return Json(Old ? messages : messages.TakeLast(int.Parse(query["limit"]!)));
            }
            if (path == "/agui/notifications")
                return Old ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(Feed
                    .Where(n => n.At >= DateTimeOffset.Parse(query["from"]!) && (query["to"] is not { } to || n.At < DateTimeOffset.Parse(to)))
                    .TakeLast(int.Parse(query["limit"]!)));
            if (path == "/workspace/uploads")
                return Json(new { files = new[] { new { path = "uploads/a.txt", bytes = 4 } } });
            return Json(Array.Empty<object>());
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value, JsonSerializerOptions.Web), Encoding.UTF8, "application/json"),
        };

        private static HttpResponseMessage Stream(Pipe pipe) => new(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) };
    }
}
