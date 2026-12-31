using System.Net;
using Bunit;
using Microsoft.AspNetCore.Components;
using RockBot.Ui.Components;
using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>
/// Letting the chat control the background runs it started and the user see and stop them, in the
/// UI: HostClient's way to the Host's run endpoints, the Operations panel's Background runs wording
/// (RunText, beside ScheduleText and QuestionText), and the panel's run cards — a card per running,
/// queued or finished run with its Stop confirm, as the operations' cancel confirm is.
/// </summary>
[TestClass]
public sealed class RunControlUiTests
{
    // ── HostClient: the run endpoints ─────────────────────────────────────

    private sealed class RunHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path)> Requests { get; } = [];
        public string ListJson { get; set; } = """
            [{"id":"run-1","parentId":"s1","parentTitle":"Chat","model":"test","status":"running",
              "created":"2026-01-02T03:04:05Z","lastActivity":"2026-01-02T03:05:00Z","steps":3,
              "task":"Work on the report","latest":"Looking into it"}]
            """;
        public string StopJson { get; set; } = """{"stopped":true}""";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery));
            var path = request.RequestUri!.AbsolutePath;
            var json = request.Method == HttpMethod.Get ? ListJson : StopJson;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            });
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

    // ── The wording helpers ───────────────────────────────────────────────

    [TestMethod]
    public void RunText_TheCardsNameMetaAndConfirms()
    {
        var run = new BackgroundRun("run-1", "s1", "Chat", "test", "running",
            new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), DateTimeOffset.UtcNow, 3, "Work on the report", "Looking into it");

        Assert.AreEqual("Work on the report", RunText.TaskOf(run), "the task is the card's name");
        Assert.AreEqual("running · model test · started at once · step 3", RunText.Meta(run, _ => "at once"));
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
