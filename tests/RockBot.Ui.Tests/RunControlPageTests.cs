using System.Collections.Concurrent;
using System.Net;
using System.Text;
using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Ui.Pages;
using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>
/// The chat page's side of the Operations panel's background runs, on a live renderer: what the
/// panel's own tests can't see, as the page keeps the list and the reasons.
/// </summary>
[TestClass]
public sealed class RunControlPageTests
{
    private const string Running = """
        [{"id":"run-1","parentId":"main","parentTitle":"Chat","model":"test","status":"running","created":"2026-01-02T03:04:05Z",
          "lastActivity":"2026-01-02T03:05:00Z","steps":3,"task":"Work on the report","latest":"Looking into it"}]
        """;

    /// <summary>A Host with one conversation and the runs a test gives it.</summary>
    private sealed class FakeHost : HttpMessageHandler, IHttpClientFactory
    {
        public volatile string Runs = Running;
        public Func<string, HttpResponseMessage>? OnPost { get; set; }
        public ConcurrentQueue<string> Posts { get; } = new();

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("http://host.test/") };

        public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post)
            {
                Posts.Enqueue(path);
                return OnPost?.Invoke(path) ?? Json("{}");
            }
            if (path == "/agui/notify")
                await Task.Delay(Timeout.Infinite, ct); // the feed stays quiet
            return path switch
            {
                "/runs" => Json(Runs),
                "/agui/threads" => Json("""
                    {"defaultModel":"test","models":["test"],"threads":[{"id":"main","kind":"user","model":"test",
                     "created":"2026-01-02T03:04:05Z","lastActivity":"2026-01-02T03:04:05Z","running":false}]}
                    """),
                _ => Json("[]"),
            };
        }
    }

    private BunitContext _ctx = null!;
    private FakeHost _host = null!;

    [TestInitialize]
    public void Init()
    {
        _ctx = new BunitContext();
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _ctx.AddAuthorization();
        _host = new FakeHost();
        _ctx.Services.AddSingleton<IHttpClientFactory>(_host);
        _ctx.Services.AddSingleton(new HostClient(_host.CreateClient(""), _host));
        _ctx.Services.AddScoped<FeedService>();
        _ctx.Services.AddSingleton(new UiOptions());
    }

    [TestCleanup]
    public async Task Cleanup() => await _ctx.DisposeAsync();

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static IElement Button(IRenderedComponent<Chat> cut, string text) =>
        cut.FindAll("#rb-operations-panel button").First(b => b.TextContent.Trim() == text);

    private IRenderedComponent<Chat> OpenOperations()
    {
        var cut = _ctx.Render<Chat>();
        Toggle(cut, "rb-operations-panel");
        cut.WaitForAssertion(() => Assert.Contains("Work on the report", cut.Find("#rb-operations-panel").TextContent), Patience);
        return cut;
    }

    private static void Toggle(IRenderedComponent<Chat> cut, string panel) => cut.Find($"button[aria-controls={panel}]").Click();

    [TestMethod]
    public void ARefusedStopsReason_OutlivesItsCard_ButNotThePanel_HoweverItIsClosed()
    {
        var cut = OpenOperations();
        _host.OnPost = _ =>
        {
            _host.Runs = "[]"; // it finished just before, so the next list hasn't got it
            return FakeHost.Json("""{"stopped":false}""");
        };
        Button(cut, "Stop").Click();
        Button(cut, "Yes").Click();
        cut.WaitForAssertion(() => Assert.Contains("This run is not running. (run-1)", cut.Find("#rb-operations-panel").TextContent), Patience);

        Toggle(cut, "rb-activity-panel"); // another panel takes this one's place
        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll("#rb-operations-panel")), Patience);
        Toggle(cut, "rb-operations-panel");
        cut.WaitForAssertion(() => Assert.Contains("No background runs.", cut.Find("#rb-operations-panel").TextContent), Patience);
        Assert.DoesNotContain("This run is not running.", cut.Markup);
    }

    [TestMethod]
    public void DismissingARefusedStopsReason_TakesItAway()
    {
        var cut = OpenOperations();
        _host.OnPost = _ =>
        {
            _host.Runs = "[]";
            return FakeHost.Json("""{"stopped":false}""");
        };
        Button(cut, "Stop").Click();
        Button(cut, "Yes").Click();
        cut.WaitForAssertion(() => Button(cut, "Dismiss"), Patience);

        Button(cut, "Dismiss").Click();
        cut.WaitForAssertion(() => Assert.DoesNotContain("This run is not running.", cut.Markup), Patience);
    }

    [TestMethod]
    public void AFinishedRun_ThatRunsAgainOnAMessage_ShowsSoAtOnce_AndIsFollowed()
    {
        _host.Runs = Running.Replace("\"running\"", "\"finished\"");
        var cut = OpenOperations();
        _host.OnPost = _ =>
        {
            _host.Runs = Running;
            return FakeHost.Json("""{"state":"restarted"}""");
        };
        Button(cut, "Message").Click();
        cut.Find("#rb-run-message").Input("one more thing");
        Button(cut, "Send").Click();
        cut.WaitForAssertion(() => Button(cut, "Stop"), TimeSpan.FromSeconds(3)); // sooner than the watch's first look
        Assert.Contains("/runs/run-1/messages", _host.Posts);
        Assert.Contains(RunText.Sent("restarted"), cut.Markup);

        _host.Runs = Running.Replace("Looking into it", "Second look");
        cut.WaitForAssertion(() => Assert.Contains("Second look", cut.Markup), Patience);
    }
}
