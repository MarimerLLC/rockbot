using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Bunit;
using Microsoft.AspNetCore.Components;
using RockBot.Ui.Components;
using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>
/// Letting the chat control the background runs it started and the user see, stop them and message
/// them, in the UI: HostClient's way to the Host's run endpoints, the Operations panel's Background
/// runs wording (RunText, beside ScheduleText and QuestionText), and the panel's run cards — a card
/// per running, queued or finished run with its Stop confirm and its Message box, as the operations'
/// cancel confirm is.
/// </summary>
[TestClass]
public sealed class RunControlUiTests
{
    // ── HostClient: the run endpoints ─────────────────────────────────────

    private sealed class RunHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = [];
        public string ListJson { get; set; } = """
            [{"id":"run-1","parentId":"s1","parentTitle":"Chat","model":"test","status":"running",
              "created":"2026-01-02T03:04:05Z","lastActivity":"2026-01-02T03:05:00Z","steps":3,
              "task":"Work on the report","latest":"Looking into it"}]
            """;
        public string StopJson { get; set; } = """{"stopped":true}""";

        /// <summary>What a message to a run is answered with, and with what status when it is refused.</summary>
        public string MessageJson { get; set; } = """{"state":"working"}""";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery, body));
            var path = request.RequestUri!.AbsolutePath;
            var json = path.EndsWith("/messages", StringComparison.Ordinal)
                ? Status == HttpStatusCode.OK ? MessageJson : """{"error":"run-1 is still stopping. Try again in a moment."}"""
                : request.Method == HttpMethod.Get ? ListJson : StopJson;
            return new HttpResponseMessage(Status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }
    }

    private static HostClient Client(RunHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://host.test/") }, new StubFactory());

    private sealed class StubFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { BaseAddress = new Uri("http://host.test/") };
    }

    [TestMethod]
    public async Task ListRuns_ReadsTheHostsRuns_AndAllWhenAsked()
    {
        var handler = new RunHandler();
        var client = Client(handler);

        var runs = await client.ListRunsAsync();
        Assert.AreEqual("/runs", handler.Requests.Single().Path);
        Assert.HasCount(1, runs);
        var run = runs.Single();
        Assert.AreEqual(("run-1", "s1", "Chat", "test", "running", 3L, "Work on the report", "Looking into it"),
            (run.Id, run.ParentId, run.ParentTitle, run.Model, run.Status, run.Steps, run.Task, run.Latest));

        handler.Requests.Clear();
        await client.ListRunsAsync(all: true);
        Assert.AreEqual("/runs?all=true", handler.Requests.Single().Path, "all takes the finished ones too");
    }

    [TestMethod]
    public async Task StopBackgroundRun_PostsTheStop_AndRefusesWhenNothingStopped()
    {
        var handler = new RunHandler();
        var client = Client(handler);

        await client.StopBackgroundRunAsync("run-1");
        Assert.AreEqual(("/runs/run-1/stop", HttpMethod.Post), (handler.Requests.Single().Path, handler.Requests.Single().Method));

        handler.StopJson = """{"stopped":false}""";
        var refused = await Assert.ThrowsExactlyAsync<HostRefusedException>(() => client.StopBackgroundRunAsync("run-1"));
        Assert.AreEqual("This run is not running.", refused.Message);
    }

    [TestMethod]
    public async Task MessageBackgroundRun_PostsTheMessage_AndAnswersWhatTheRunDoesNext()
    {
        var handler = new RunHandler();
        var client = Client(handler);

        Assert.AreEqual("working", await client.MessageBackgroundRunAsync("run-1", "more instructions"));
        var (method, path, body) = handler.Requests.Single();
        Assert.AreEqual((HttpMethod.Post, "/runs/run-1/messages"), (method, path));
        Assert.AreEqual("more instructions", (string?)JsonNode.Parse(body)!["message"], "the message goes in the body");

        handler.MessageJson = """{"state":"restarted"}""";
        Assert.AreEqual("restarted", await client.MessageBackgroundRunAsync("run-1", "again"), "what the run does next is the answer");
    }

    [TestMethod]
    public async Task MessageBackgroundRun_TakesTheHostsReasonWhenItRefuses()
    {
        var handler = new RunHandler { Status = HttpStatusCode.Conflict };
        var refused = await Assert.ThrowsExactlyAsync<HostRefusedException>(
            () => Client(handler).MessageBackgroundRunAsync("run-1", "one more thing"));

        Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.AreEqual("run-1 is still stopping. Try again in a moment.", refused.Message);
    }

    // ── The wording helpers ───────────────────────────────────────────────

    [TestMethod]
    public void RunText_TheCardsNameMetaAndConfirms()
    {
        var run = new BackgroundRun("run-1", "s1", "Chat", "test", "running",
            new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), DateTimeOffset.UtcNow, 3, "Work on the report", "Looking into it");

        Assert.AreEqual("Work on the report", RunText.TaskOf(run), "the task is the card's name");
        Assert.AreEqual("running · model test · started at once · step 3", RunText.Meta(run, _ => "at once"));
    }

    [TestMethod]
    public void RunText_SaysWhatEachStateOfTheRunDoesNext()
    {
        var wordings = new[] { RunText.Sent("working"), RunText.Sent("queued"), RunText.Sent("restarted") };
        StringAssert.Contains(wordings[0], "next model step");
        StringAssert.Contains(wordings[1], "when it starts");
        StringAssert.Contains(wordings[2], "runs again");
        Assert.AreEqual(3, wordings.Distinct().Count(), "each of the three has its own words");
    }

    // ── The panel's run cards ─────────────────────────────────────────────

    private static BackgroundRun Run(string id, string status, string task, string? latest, string parentId = "s1") =>
        new(id, parentId, "Chat", "test", status, new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            DateTimeOffset.UtcNow, 3, task, latest);

    private BunitContext _ctx = null!;

    [TestInitialize]
    public void Init()
    {
        _ctx = new BunitContext();
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [TestCleanup]
    public void Cleanup() => _ctx.Dispose();

    private IRenderedComponent<OperationsPanel> PanelWithStopErrors(
        IReadOnlyList<BackgroundRun> runs, IReadOnlyDictionary<string, string> errors, Action<string>? onDismiss = null) =>
        _ctx.Render<OperationsPanel>(p => p
            .Add(o => o.Operations, Array.Empty<Operation>())
            .Add(o => o.Runs, runs)
            .Add(o => o.RunErrors, errors)
            .Add(o => o.OnDismissRun, onDismiss is null ? default : EventCallback.Factory.Create<string>(this, onDismiss)));

    private IRenderedComponent<OperationsPanel> Panel(IReadOnlyList<BackgroundRun> runs, Action<string>? onStop = null) =>
        _ctx.Render<OperationsPanel>(p => p
            .Add(o => o.Operations, Array.Empty<Operation>())
            .Add(o => o.Runs, runs)
            .Add(o => o.OnStopRun, onStop is null ? default : EventCallback.Factory.Create<string>(this, onStop)));

    [TestMethod]
    public void Runs_RenderACardEach_StopOnlyOnTheActiveOnes()
    {
        var cut = Panel([Run("run-1", "running", "Work on the report", "Looking into it"),
            Run("run-2", "queued", "Queued task", null), Run("run-3", "finished", "Done task", "All done")]);

        Assert.Contains("Work on the report", cut.Markup);
        Assert.Contains("Queued task", cut.Markup);
        Assert.Contains("Done task", cut.Markup);
        Assert.Contains("model test", cut.Markup);
        Assert.Contains("step 3", cut.Markup);
        Assert.Contains("Looking into it", cut.Markup);
        Assert.HasCount(2, cut.FindAll("button.btn-outline-danger"), "only the running and queued runs get a Stop");
    }

    [TestMethod]
    public void NoRuns_ShowsTheEmptyLine() =>
        Assert.Contains("No background runs.", Panel([]).Markup);

    [TestMethod]
    public async Task Stop_AsksWithAnInlineConfirm_ThenTellsThePage()
    {
        var stopped = new List<string>();
        var cut = Panel([Run("run-1", "running", "Work on the report", null)], stopped.Add);

        await cut.Find("button.btn-outline-danger").ClickAsync(); // Stop
        cut.WaitForAssertion(() => Assert.Contains("Stop it? Its session is told.", cut.Markup));
        Assert.IsEmpty(stopped, "the confirm has not stopped anything yet");

        await cut.Find("button.btn-outline-danger").ClickAsync(); // Yes
        cut.WaitForAssertion(() => { Assert.HasCount(1, stopped); Assert.AreEqual("run-1", stopped[0]); });
    }

    [TestMethod]
    public async Task Stop_NoDismissesTheConfirm()
    {
        var stopped = new List<string>();
        var cut = Panel([Run("run-1", "running", "Work on the report", null)], stopped.Add);

        await cut.Find("button.btn-outline-danger").ClickAsync(); // Stop
        await cut.Find("button.btn-link").ClickAsync();           // No
        cut.WaitForAssertion(() => Assert.DoesNotContain(RunText.StopConfirm, cut.Markup));
        Assert.IsEmpty(stopped, "No stops nothing");
    }

    // ── The message box on the cards ──────────────────────────────────────

    private IRenderedComponent<OperationsPanel> PanelWith(
        IReadOnlyList<BackgroundRun> runs, Func<RunMessageRequest, Task<string?>>? onMessage = null,
        IReadOnlyDictionary<string, string>? errors = null) =>
        _ctx.Render<OperationsPanel>(p => p
            .Add(o => o.Operations, Array.Empty<Operation>())
            .Add(o => o.Runs, runs)
            .Add(o => o.OnMessage, onMessage)
            .Add(o => o.RunErrors, errors ?? new Dictionary<string, string>()));

    private static Task ClickMessageButton(IRenderedComponent<OperationsPanel> cut, int which = 0) =>
        cut.FindAll("button").Where(b => b.TextContent == RunText.MessageLabel).ToList()[which].ClickAsync();

    private static bool SendDisabled(IRenderedComponent<OperationsPanel> cut) =>
        cut.Find("button.btn-primary").HasAttribute("disabled");

    /// <summary>What is in the message box.</summary>
    private static string Typed(IRenderedComponent<OperationsPanel> cut) => cut.Find("#rb-run-message").GetAttribute("value") ?? "";

    [TestMethod]
    public void EveryRunCard_GetsAMessageButton_FinishedRunsIncluded()
    {
        var cut = PanelWith([Run("run-1", "running", "Work on the report", null), Run("run-2", "queued", "Queued task", null),
            Run("run-3", "finished", "Done task", "All done")]);

        Assert.HasCount(3, cut.FindAll("button").Where(b => b.TextContent == RunText.MessageLabel),
            "the running, the queued and the finished runs all get one");
        Assert.IsEmpty(cut.FindAll("#rb-run-message"), "and none of them is open to start with");
    }

    [TestMethod]
    public async Task Message_OpensTheBox_WithSendAndCancel_OneCardAtATime()
    {
        var cut = PanelWith([Run("run-1", "running", "Work on the report", null), Run("run-2", "queued", "Queued task", null)]);

        await ClickMessageButton(cut);
        cut.WaitForAssertion(() => Assert.Contains(RunText.MessagePlaceholder, cut.Find("#rb-run-message").GetAttribute("placeholder") ?? ""));
        Assert.Contains(">Send<", cut.Markup);
        Assert.Contains(">Cancel<", cut.Markup);

        await ClickMessageButton(cut, 1); // the other card's
        cut.WaitForAssertion(() => Assert.HasCount(1, cut.FindAll("textarea"), "one card's box is open at a time"));
    }

    [TestMethod]
    public async Task Message_TheTypingAndTheOpenBox_SurviveARefreshOfTheRuns()
    {
        var runs = new[] { Run("run-1", "running", "Work on the report", null) };
        var cut = PanelWith(runs);
        await ClickMessageButton(cut);
        await cut.Find("#rb-run-message").InputAsync("more instructions");

        cut.Render(p => p.Add(o => o.Operations, Array.Empty<Operation>()).Add(o => o.Runs,
            new[] { Run("run-1", "running", "Work on the report", "Looking into it") })); // the panel's 5 s refresh

        cut.WaitForAssertion(() => Assert.AreEqual("more instructions", Typed(cut), "what was typed stays in the box the refresh left open"));
    }

    [TestMethod]
    public async Task Message_SendIsDisabledWhileTheTextIsBlank()
    {
        var cut = PanelWith([Run("run-1", "running", "Work on the report", null)]);
        await ClickMessageButton(cut);
        Assert.IsTrue(SendDisabled(cut), "nothing to send");

        await cut.Find("#rb-run-message").InputAsync("   ");
        Assert.IsTrue(SendDisabled(cut), "blank is nothing to send");

        await cut.Find("#rb-run-message").InputAsync("more instructions");
        Assert.IsFalse(SendDisabled(cut));
    }

    [TestMethod]
    public async Task Message_ClosesTheBox_AndTheCardSaysWhatHappensNext()
    {
        RunMessageRequest? sent = null;
        var cut = PanelWith([Run("run-1", "finished", "Done task", "All done")], request =>
        {
            sent = request;
            return Task.FromResult<string?>("restarted");
        });
        await ClickMessageButton(cut);
        await cut.Find("#rb-run-message").InputAsync("one more thing");
        await cut.Find("button.btn-primary").ClickAsync();

        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll("#rb-run-message"), "the box closed"));
        Assert.AreEqual(("run-1", "one more thing"), (sent!.RunId, sent.Message));
        Assert.Contains(RunText.Sent("restarted"), cut.Markup, "the card says the run starts again on its history");
    }

    [TestMethod]
    public async Task Message_WhileOneIsSent_ItsBoxIsHeld_AndAnotherCardsBoxStaysOpenAfter()
    {
        var answer = new TaskCompletionSource<string?>();
        var cut = PanelWith([Run("run-1", "running", "Work on the report", null), Run("run-2", "running", "Other task", null)], _ => answer.Task);
        await ClickMessageButton(cut);
        await cut.Find("#rb-run-message").InputAsync("first");
        var sending = cut.Find("button.btn-primary").ClickAsync();
        cut.WaitForAssertion(() => Assert.IsTrue(SendDisabled(cut), "a second click sends nothing"));
        Assert.IsTrue(cut.Find("#rb-run-message").HasAttribute("disabled"), "what is being sent can't be changed");

        await ClickMessageButton(cut, 1);
        await cut.Find("#rb-run-message").InputAsync("second");
        answer.SetResult("working");
        await sending;

        cut.WaitForAssertion(() => Assert.Contains(RunText.Sent("working"), cut.Markup));
        Assert.AreEqual("second", Typed(cut), "the other card's box is open with its text");
        await ClickMessageButton(cut);
        Assert.AreEqual("", Typed(cut), "what was sent is not offered again");
        await ClickMessageButton(cut, 1);
        Assert.AreEqual("second", Typed(cut), "and switching cards keeps what was typed");
    }

    [TestMethod]
    [DataRow("working", "running", "finished")]
    [DataRow("restarted", "queued", "finished")]
    [DataRow("queued", "queued", "running")]
    [DataRow("working", "running", null)] // it left the list, and may come back
    public async Task Message_WhatHappensNext_GoesOnceItHasHappened(string state, string before, string? after)
    {
        var cut = PanelWith([Run("run-1", before, "Work on the report", null)], _ => Task.FromResult<string?>(state));
        await ClickMessageButton(cut);
        await cut.Find("#rb-run-message").InputAsync("more");
        await cut.Find("button.btn-primary").ClickAsync();

        cut.Render(p => p.Add(o => o.Runs, new[] { Run("run-1", before, "Work on the report", null) }));
        Assert.Contains(RunText.Sent(state), cut.Markup, "a refresh that changes nothing keeps it");
        cut.Render(p => p.Add(o => o.Runs, after is null ? [] : new[] { Run("run-1", after, "Work on the report", null) }));
        cut.Render(p => p.Add(o => o.Runs, new[] { Run("run-1", after ?? before, "Work on the report", null) }));
        Assert.DoesNotContain(RunText.Sent(state), cut.Markup);
    }

    [TestMethod]
    public async Task Message_Cancel_ClosesTheBox_AndDropsItsRefusal_ButNotAStops()
    {
        string? dismissed = null;
        var cut = _ctx.Render<OperationsPanel>(p => p
            .Add(o => o.Operations, Array.Empty<Operation>())
            .Add(o => o.Runs, new[] { Run("run-1", "running", "Work on the report", null) })
            .Add(o => o.OnMessage, _ => Task.FromResult<string?>(null))
            .Add(o => o.OnDismissRun, id => dismissed = id));
        await ClickMessageButton(cut);
        await cut.FindAll("button").Single(b => b.TextContent == RunText.CancelLabel).ClickAsync();
        Assert.IsNull(dismissed, "nothing was refused here, so an error on the card is a stop's");

        await ClickMessageButton(cut);
        await cut.Find("#rb-run-message").InputAsync("more");
        await cut.Find("button.btn-primary").ClickAsync();
        await cut.FindAll("button").Single(b => b.TextContent == RunText.CancelLabel).ClickAsync();

        Assert.IsEmpty(cut.FindAll("#rb-run-message"));
        Assert.AreEqual("run-1", dismissed);
    }

    [TestMethod]
    public async Task Message_ARefusal_LeavesTheBoxOpenWithItsText_AndTheReasonShowsOnTheCard()
    {
        var cut = PanelWith([Run("run-1", "running", "Work on the report", null)], _ => Task.FromResult<string?>(null));
        await ClickMessageButton(cut);
        await cut.Find("#rb-run-message").InputAsync("one more thing");
        await cut.Find("button.btn-primary").ClickAsync();

        cut.WaitForAssertion(() => Assert.AreEqual("one more thing", Typed(cut), "the text is still there"));
        Assert.IsFalse(SendDisabled(cut), "and it can be sent again");

        var refused = new Dictionary<string, string> { ["run-1"] = "run-1 is still stopping. Try again in a moment." };
        cut.Render(p => p.Add(o => o.Operations, Array.Empty<Operation>())
            .Add(o => o.Runs, new[] { Run("run-1", "running", "Work on the report", null) })
            .Add(o => o.RunErrors, refused));

        Assert.Contains("is still stopping", cut.Markup);
        Assert.Contains("role=\"alert\"", cut.Markup);
        Assert.AreEqual("one more thing", Typed(cut), "the box is still open with its text");
    }

    [TestMethod]
    public void AStopErrorOnARunTheListHasLost_ShowsAtTheTop_WithItsId()
    {
        var cut = PanelWithStopErrors([], new Dictionary<string, string> { ["run-9"] = "This run is not running." });

        StringAssert.Contains(cut.Markup, "This run is not running. (run-9)");
        Assert.HasCount(1, cut.FindAll("[role=alert]"), "one alert, for the run whose card is gone");
        Assert.IsLessThan(cut.Markup.IndexOf("No background runs.", StringComparison.Ordinal),
            cut.Markup.IndexOf("(run-9)", StringComparison.Ordinal), "the reason is above the empty line");
    }

    [TestMethod]
    public void AStopErrorOnAListedRun_StaysOnItsCard_Alone()
    {
        var cut = PanelWithStopErrors([Run("run-1", "running", "Work on the report", null)],
            new Dictionary<string, string> { ["run-1"] = "This run is not running." });

        Assert.Contains("This run is not running.", cut.Markup);
        Assert.HasCount(1, cut.FindAll("[role=alert]"), "on the card, and not at the top as well");
    }

    [TestMethod]
    public void TwoStopErrors_EachShowsOnce_WhereItsRunIs()
    {
        var cut = PanelWithStopErrors([Run("run-1", "running", "Work on the report", null)],
            new Dictionary<string, string> { ["run-1"] = "On its card.", ["run-9"] = "This run is not running." });

        var alerts = cut.FindAll("[role=alert]");
        Assert.HasCount(2, alerts, "the listed run's on its card, the one that left the list at the top");
        StringAssert.StartsWith(alerts[0].TextContent.Trim(), "This run is not running. (run-9)");
        Assert.AreEqual("On its card.", alerts[1].TextContent.Trim());
        Assert.DoesNotContain("Dismiss", alerts[1].OuterHtml, "only a reason at the top has a Dismiss");
    }

    [TestMethod]
    public async Task AStopErrorAtTheTop_HasADismiss_ThatTellsThePage_AndTheReasonGoes()
    {
        var dismissed = new List<string>();
        var errors = new Dictionary<string, string> { ["run-9"] = "This run is not running." };
        var cut = PanelWithStopErrors([], errors, dismissed.Add);

        var dismiss = cut.Find("[role=alert] button");
        Assert.AreEqual("Dismiss", dismiss.TextContent.Trim());
        await dismiss.ClickAsync();
        Assert.HasCount(1, dismissed);
        Assert.AreEqual("run-9", dismissed[0], "the page drops that run's reason");

        errors.Remove("run-9");
        cut.Render(p => p.Add(o => o.RunErrors, errors));
        Assert.DoesNotContain("This run is not running.", cut.Markup);
        Assert.Contains("No background runs.", cut.Markup);
    }

    [TestMethod]
    public void AStopError_ShowsOnTheCardsLikeACancelError()
    {
        var cut = _ctx.Render<OperationsPanel>(p => p
            .Add(o => o.Operations, Array.Empty<Operation>())
            .Add(o => o.Runs, [Run("run-1", "running", "Work on the report", null)])
            .Add(o => o.RunErrors, new Dictionary<string, string> { ["run-1"] = "This run is not running." }));

        Assert.Contains("This run is not running.", cut.Markup);
        Assert.Contains("role=\"alert\"", cut.Markup);
    }
}
