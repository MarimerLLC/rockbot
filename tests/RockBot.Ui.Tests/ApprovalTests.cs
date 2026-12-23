using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Ui.Pages;
using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>
/// Approvals in the UI (UI.4a): HostClient's way to the Host's approval endpoints against a fake
/// Host (the ChatPageTests/FeedTests pattern), and the pure helpers behind the cards — the wording
/// and behaviour all as the plain client (src/RockBot.Host/ui/app.js at 3d02433, since retired) has them.
/// </summary>
[TestClass]
public sealed class ApprovalTests
{
    private const string Token = "ui-approval-test-token";

    // The Host answers exactly what the bridge sends: camelCase around the rule, the rule's own
    // object PascalCase (the bridge embeds it with the default options).
    private const string PendingJson = """
        [
          {"id":"apx_1","state":"pending","server":"github","tool":"create_issue","effect":"write","arguments":{"title":"Ship it","repo":"rdl/rockbot"},"session":"main","caller":"host","created":"2026-12-20T15:04:05Z","decided":null,"reason":null,"result":null,"originalArguments":null},
          {"id":"apx_2","state":"pending","server":"github","tool":"create_issue","effect":"write","arguments":{"title":"Other"},"session":"main","caller":"host","created":"2026-12-20T15:04:06Z","decided":null,"reason":null,"result":null,"originalArguments":null},
          {"id":"apx_3","state":"pending","server":"github","tool":"list_repos","effect":"read","arguments":{},"session":null,"caller":"sandbox","created":"2026-12-20T15:04:07Z","decided":null,"reason":null,"result":null,"originalArguments":null}
        ]
        """;

    private const string DecisionJson = """
        {"approval":{"id":"apx_1","state":"approved","server":"github","tool":"create_issue","effect":"write","arguments":{"title":"Ship it","repo":"rdl/rockbot"},"session":"main","caller":"host","created":"2026-12-20T15:04:05Z","decided":"2026-12-20T15:05:00Z","reason":null,"result":{"isError":false,"error":null,"content":[{"type":"text","text":"Created issue #1."}],"operation":null},"originalArguments":null},"proposal":null,"grant":null,"alsoApproved":[]}
        """;

    private const string ProposalsJson = """
        [{"key":"github-create_issue","server":"github","tool":"create_issue","approvals":5,"created":"2026-12-20T15:00:00Z","rule":{"Name":"github-create_issue","Server":"github","Tool":"create_issue","Arguments":{"repo":"rdl/rockbot"}}}]
        """;

    private const string RulesJson = """
        [
          {"id":null,"source":"config","rule":{"Name":null,"Server":"github","Tool":"list_repos","Arguments":{}},"created":null,"session":null,"expires":null},
          {"id":"rule_1","source":"accepted","rule":{"Name":null,"Server":"gitlab","Tool":"merge","Arguments":{"project":"rdl/app"}},"created":"2026-12-19T10:00:00Z","session":null,"expires":null},
          {"id":"grant_1","source":"grant","rule":{"Name":"github-create_issue for main","Server":"github","Tool":"create_issue","Arguments":{}},"created":null,"session":"main","expires":"2026-12-20T15:34:05Z"}
        ]
        """;

    private WebApplication _host = null!;
    private string _hostUrl = "";
    private WebApplicationFactory<Program> _ui = null!;
    private readonly ConcurrentQueue<string?> _queries = new();
    private readonly ConcurrentQueue<string> _approveBodies = new();
    private readonly ConcurrentQueue<string> _rejectBodies = new();
    private readonly ConcurrentQueue<string?> _proposalBodies = new();
    private readonly ConcurrentQueue<string?> _proposalPaths = new();
    private readonly ConcurrentQueue<string?> _deletedRules = new();
    private volatile string _proposalsJson = ProposalsJson;
    private volatile Task _approvedCall = Task.CompletedTask; // the approved call, while it runs
    private volatile string? _decisionJson;  // null: the default decision above
    private volatile int _refuseStatus;      // 0: answers as usual; else this status with _refuseBody
    private volatile string? _refuseBody;

    [TestInitialize]
    public async Task Init()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _host = builder.Build();
        _host.MapGet("/approvals", async (HttpContext context) =>
        {
            _queries.Enqueue(context.Request.QueryString.Value);
            return await AnswerAsync(PendingJson, context);
        });
        _host.MapGet("/agui/threads", () => Results.Json(new
        {
            defaultModel = "strong",
            models = new[] { "strong" },
            threads = new[] { new { id = "main", kind = "user", model = "strong", created = DateTimeOffset.UtcNow, lastActivity = DateTimeOffset.UtcNow, running = false } },
        }));
        _host.MapGet("/agui/threads/{id}/messages", (string id) => id == "main"
            ? Results.Json(new[] { new { seq = 1L, role = "user", text = "Ship UI.4a.", at = DateTimeOffset.UtcNow } })
            : Results.NotFound());
        _host.MapPost("/approvals/{id}/approve", async (string id, HttpContext context) =>
        {
            _approveBodies.Enqueue(await new StreamReader(context.Request.Body).ReadToEndAsync());
            await _approvedCall;
            return await AnswerAsync(_decisionJson ?? DecisionJson, context);
        });
        _host.MapPost("/approvals/{id}/reject", async (string id, HttpContext context) =>
        {
            _rejectBodies.Enqueue(await new StreamReader(context.Request.Body).ReadToEndAsync());
            return await AnswerAsync(_decisionJson ?? DecisionJson, context);
        });
        _host.MapGet("/approvals/proposals", () => Results.Content(_proposalsJson, "application/json"));
        _host.MapPost("/approvals/proposals/{key}/{decision}", async (string key, string decision, HttpContext context) =>
        {
            _proposalPaths.Enqueue($"{key}/{decision}");
            _proposalBodies.Enqueue(await new StreamReader(context.Request.Body).ReadToEndAsync());
            return Results.Ok();
        });
        _host.MapGet("/approvals/rules", () => Results.Content(RulesJson, "application/json"));
        _host.MapDelete("/approvals/rules/{id}", (string id) =>
        {
            _deletedRules.Enqueue(id);
            return Results.Ok();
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

    private async Task<IResult> AnswerAsync(string json, HttpContext context)
    {
        if (_refuseStatus != 0)
        {
            context.Response.StatusCode = _refuseStatus;
            context.Response.ContentType = "application/problem+json";
            await context.Response.WriteAsync(_refuseBody ?? "{}");
            return Results.Empty;
        }
        return Results.Content(json, "application/json");
    }

    // ── HostClient: the approval endpoints ─────────────────────────────

    [TestMethod]
    public async Task ListPending_AskForThePendingState_AndParseTheHostsList()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        var approvals = await host.ListPendingApprovalsAsync();

        Assert.HasCount(3, approvals);
        Assert.AreEqual("apx_1", approvals[0].Id);
        Assert.AreEqual("github", approvals[0].Server);
        Assert.AreEqual("create_issue", approvals[0].Tool);
        Assert.AreEqual("write", approvals[0].Effect);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 20, 15, 4, 5, TimeSpan.Zero), approvals[0].Created);
        Assert.AreEqual("host", approvals[0].Caller);
        Assert.AreEqual("main", approvals[0].Session);
        Assert.AreEqual("Ship it", approvals[0].Arguments.GetProperty("title").GetString());
        Assert.IsNull(approvals[2].Session, "a session-less call binds");
        Assert.IsTrue(_queries.TryDequeue(out var query));
        StringAssert.Contains(query, "state=pending");
    }

    [TestMethod]
    public async Task Approve_SendsRepeatMinutesAndOnlyTheChangedArguments()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        var decision = await host.ApproveAsync("apx_1", 30, Parse("""{"title":"Ship UI.4a"}"""));

        Assert.IsTrue(_approveBodies.TryDequeue(out var body));
        using var sent = JsonDocument.Parse(body);
        Assert.AreEqual(30, sent.RootElement.GetProperty("repeatMinutes").GetInt32());
        var arguments = sent.RootElement.GetProperty("arguments");
        Assert.AreEqual("Ship UI.4a", arguments.GetProperty("title").GetString());
        Assert.IsFalse(arguments.TryGetProperty("repo", out _), "the unchanged argument isn't sent");

        Assert.AreEqual("create_issue", decision.Approval.Tool);
        Assert.IsFalse(decision.Approval.Result!.IsError);
        Assert.AreEqual("Created issue #1.", decision.Approval.Result.Content![0].Text);
        Assert.IsNull(decision.Grant);
        Assert.IsNull(decision.Proposal);
    }

    [TestMethod]
    public async Task Approve_WithoutAGrantOrEdit_SendsAnEmptyBody()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        await host.ApproveAsync("apx_1", null, null);

        Assert.IsTrue(_approveBodies.TryDequeue(out var body));
        using var sent = JsonDocument.Parse(body);
        Assert.AreEqual(JsonValueKind.Object, sent.RootElement.ValueKind);
        Assert.AreEqual(0, sent.RootElement.EnumerateObject().Count(), "nothing asked for: nothing sent");
    }

    [TestMethod]
    public async Task Approve_TheGrantRunsTheSiblingsAndMayProposeARule()
    {
        _decisionJson = """
            {"approval":{"id":"apx_1","state":"approved","server":"github","tool":"create_issue","effect":"write","arguments":{},"session":"main","caller":"host","created":"2026-12-20T15:04:05Z","decided":"2026-12-20T15:05:00Z","reason":null,"result":{"isError":false,"error":null,"content":[]},"originalArguments":null},"proposal":{"key":"github-create_issue","server":"github","tool":"create_issue","approvals":5,"created":"2026-12-20T15:00:00Z","rule":{"Name":null,"Server":"github","Tool":"create_issue","Arguments":{}}},"grant":{"id":"grant_1","source":"grant","rule":{"Name":"github-create_issue for main","Server":"github","Tool":"create_issue","Arguments":{}},"created":null,"session":"main","expires":"2026-12-20T15:34:05Z"},"alsoApproved":["apx_2"]}
            """;
        var host = _ui.Services.GetRequiredService<HostClient>();
        var decision = await host.ApproveAsync("apx_1", 30, null);

        Assert.IsNotNull(decision.Grant);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 20, 15, 34, 5, TimeSpan.Zero), decision.Grant.Expires);
        Assert.HasCount(1, decision.AlsoApproved!);
        Assert.AreEqual("apx_2", decision.AlsoApproved![0]);
        Assert.IsNotNull(decision.Proposal);
        Assert.AreEqual("github-create_issue", decision.Proposal.Key);
    }

    [TestMethod]
    public async Task Reject_SendsTheReason()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        await host.RejectAsync("apx_1", "Not today");

        Assert.IsTrue(_rejectBodies.TryDequeue(out var body));
        using var sent = JsonDocument.Parse(body);
        Assert.AreEqual("Not today", sent.RootElement.GetProperty("reason").GetString());

        await host.RejectAsync("apx_1", null);
        Assert.IsTrue(_rejectBodies.TryDequeue(out body));
        using var without = JsonDocument.Parse(body);
        Assert.AreEqual(JsonValueKind.Null, without.RootElement.GetProperty("reason").ValueKind);
    }

    [TestMethod]
    public async Task Proposals_ListAcceptAndDismiss()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        var proposals = await host.ListProposalsAsync();

        Assert.HasCount(1, proposals);
        Assert.AreEqual("github-create_issue", proposals[0].Key);
        Assert.AreEqual("github", proposals[0].Server);
        Assert.AreEqual("create_issue", proposals[0].Tool);
        Assert.AreEqual(5, proposals[0].Approvals);
        Assert.AreEqual("github", proposals[0].Rule.Server);
        Assert.AreEqual("rdl/rockbot", proposals[0].Rule.Arguments!["repo"]);

        await host.AcceptProposalAsync("github-create_issue");
        await host.DismissProposalAsync("github-create_issue");

        CollectionAssert.AreEqual(new[] { "github-create_issue/accept", "github-create_issue/dismiss" },
            _proposalPaths.ToArray());
        foreach (var body in _proposalBodies)
            Assert.AreEqual("{}", body, "the Host ignores the body; app.js sends an empty one");
    }

    [TestMethod]
    public async Task Rules_ListAndDelete()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        var rules = await host.ListRulesAsync();

        Assert.HasCount(3, rules);
        Assert.IsNull(rules[0].Id, "the config's rule has no id");
        Assert.AreEqual("config", rules[0].Source);
        Assert.AreEqual("accepted", rules[1].Source);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero), rules[1].Created);
        Assert.AreEqual("grant", rules[2].Source);
        Assert.AreEqual("main", rules[2].Session);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 20, 15, 34, 5, TimeSpan.Zero), rules[2].Expires);
        Assert.AreEqual("merge", rules[1].Rule.Tool);
        Assert.AreEqual("rdl/app", rules[1].Rule.Arguments!["project"]);

        await host.RemoveRuleAsync("rule_1");
        Assert.AreEqual("rule_1", _deletedRules.Single());
    }

    [TestMethod]
    public async Task Refused_TheHostsErrorTextSurfaces()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();

        // The bridge's refusals come through the Host as problems carrying the reason in "detail".
        _refuseStatus = 409;
        _refuseBody = """{"type":"https://rockbot.dev/problems/approval","title":"Conflict","detail":"The approval is no longer waiting."}""";
        var refused = await Assert.ThrowsExactlyAsync<HostRefusedException>(() => host.ApproveAsync("apx_1", null, null));
        Assert.AreEqual("The approval is no longer waiting.", refused.Message);
        Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode);

        // The Host's own refusals say why in "error".
        _refuseStatus = 400;
        _refuseBody = """{"error":"That thread is busy."}""";
        refused = await Assert.ThrowsExactlyAsync<HostRefusedException>(() => host.RejectAsync("apx_1", null));
        Assert.AreEqual("That thread is busy.", refused.Message);

        // Nothing readable: the status says it.
        _refuseBody = "not json";
        refused = await Assert.ThrowsExactlyAsync<HostRefusedException>(() => host.ListPendingApprovalsAsync());
        Assert.AreEqual("The Host answered 400.", refused.Message);
    }

    // ── The page, rendered ─────────────────────────────────────────────

    [TestMethod]
    public async Task ThePage_ShowsTheOpenThreadsWaitingCalls_AndTheHeaderCount()
    {
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, html);

        // The header's button: the shield icon, the badge of every waiting call whatever
        // session it came from, and the accessible count.
        StringAssert.Contains(html, "M20 13c0 5-3.5"); // the shield-check glyph
        StringAssert.Contains(html, "3 waiting for approval, 1 suggested rule");
        StringAssert.Contains(html, "rb-approvals-panel");

        // The open thread's two waiting calls, under its messages, as question cards: the
        // tool, the effect and the arguments; the session-less call is not this thread's.
        StringAssert.Contains(html, "create_issue");
        StringAssert.Contains(html, "Approve (runs once)");
        StringAssert.Contains(html, "Edit arguments");
        StringAssert.Contains(html, "Ship it");
        StringAssert.Contains(html, "rdl/rockbot");
        Assert.HasCount(2, System.Text.RegularExpressions.Regex.Matches(html, "Approve \\(runs once\\)"),
            "the two waiting calls of the open thread; the sandbox's list_repos call is another session's");
    }

    // ── The page, clicked: a decided call's card goes ──────────────────

    private const string FailedDecisionJson = """
        {"approval":{"id":"apx_1","state":"approved","server":"github","tool":"create_issue","effect":"write","arguments":{"title":"Ship it"},"session":"main","caller":"host","created":"2026-12-20T15:04:05Z","decided":"2026-12-20T15:05:00Z","reason":null,"result":{"isError":true,"error":"repo not found","content":[],"operation":null},"originalArguments":null},"proposal":null,"grant":null,"alsoApproved":[]}
        """;

    /// <summary>The Chat page against the fake Host, with its two waiting calls on screen. The
    /// fake keeps listing both as pending, as a refresh in flight during a decision would.</summary>
    private async Task WithThePageAsync(Func<IRenderedComponent<CascadingAuthenticationState>, Task> test)
    {
        using var http = new HttpClient { BaseAddress = new Uri(_hostUrl) };
        var host = new HostClient(http, new OneClientFactory(http));
        using var feed = new FeedService(host, NullLogger<FeedService>.Instance);
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(host);
        ctx.Services.AddSingleton(feed);
        ctx.Services.AddSingleton(new UiOptions());
        ctx.AddAuthorization().SetNotAuthorized();
        var cut = ctx.Render<CascadingAuthenticationState>(p => p.AddChildContent<Chat>());
        cut.WaitForAssertion(() => Assert.HasCount(2, cut.FindAll(".thread-approvals .approval-card")), Wait);
        await test(cut);
    }

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static Task ClickAsync(IRenderedComponent<CascadingAuthenticationState> cut, string text) =>
        // Found and clicked on the renderer's thread: a refresh can't re-render the page in between.
        cut.InvokeAsync(() => cut.FindAll(".thread-approvals button").First(b => b.TextContent.Trim() == text).ClickAsync());

    [TestMethod]
    public Task Approving_TakesTheCardAway_AndLeavesTheOthers() => WithThePageAsync(async cut =>
    {
        await ClickAsync(cut, "Approve (runs once)");

        cut.WaitForAssertion(() => Assert.HasCount(1, cut.FindAll(".thread-approvals .approval-card")), Wait);
        Assert.HasCount(1, _approveBodies);
        Assert.DoesNotContain("Ship it", cut.Find(".thread-approvals").TextContent, "the approved call's card is gone");
        Assert.Contains("Other", cut.Find(".thread-approvals").TextContent, "the call still waiting stays");
        Assert.Contains("2 waiting for approval", cut.Markup);

        // A refresh that still lists the call does not bring its card back.
        var listed = _queries.Count;
        await cut.InvokeAsync(() => cut.Find("[aria-controls=rb-approvals-panel]").ClickAsync());
        cut.WaitForAssertion(() => Assert.IsGreaterThan(listed, _queries.Count), Wait);
        Assert.HasCount(1, cut.FindAll(".thread-approvals .approval-card"));
    });

    [TestMethod]
    public Task Approving_StopsCountingTheCall_WhileItStillRuns() => WithThePageAsync(async cut =>
    {
        var call = new TaskCompletionSource();
        _approvedCall = call.Task;
        _refuseBody = """{"detail":"The bridge is not reachable."}""";
        var click = ClickAsync(cut, "Approve (runs once)");

        cut.WaitForAssertion(() => Assert.Contains("Approved; running the call", cut.Markup), Wait);
        Assert.Contains("2 waiting for approval", cut.Markup);

        // The decision didn't go through after all: the call waits again.
        _refuseStatus = 502;
        call.SetResult();
        await click;
        cut.WaitForAssertion(() => Assert.Contains("3 waiting for approval", cut.Markup), Wait);
    });

    [TestMethod]
    public Task Rejecting_TakesTheCardAway() => WithThePageAsync(async cut =>
    {
        await ClickAsync(cut, "Reject");
        await ClickAsync(cut, "Confirm reject");

        cut.WaitForAssertion(() => Assert.HasCount(1, cut.FindAll(".thread-approvals .approval-card")), Wait);
        Assert.HasCount(1, _rejectBodies);
        Assert.DoesNotContain("Ship it", cut.Find(".thread-approvals").TextContent);
    });

    [TestMethod]
    public Task AnApprovedCallThatFailed_SaysWhy_UntilDismissed() => WithThePageAsync(async cut =>
    {
        _decisionJson = FailedDecisionJson;
        await ClickAsync(cut, "Approve (runs once)");

        cut.WaitForAssertion(() => Assert.Contains("It ran and failed: repo not found", cut.Markup), Wait);
        Assert.HasCount(2, cut.FindAll(".thread-approvals .approval-card"));
        Assert.Contains("2 waiting for approval", cut.Markup, "a failed call no longer waits");

        await ClickAsync(cut, "Dismiss");

        cut.WaitForAssertion(() => Assert.HasCount(1, cut.FindAll(".thread-approvals .approval-card")), Wait);
        Assert.DoesNotContain("It ran and failed", cut.Markup);
    });

    [TestMethod]
    public Task ADecisionTheHostRefused_KeepsTheCard_WithItsButtons() => WithThePageAsync(async cut =>
    {
        _refuseBody = """{"detail":"The bridge is not reachable."}""";
        _refuseStatus = 502;
        await ClickAsync(cut, "Approve (runs once)");

        cut.WaitForAssertion(() => Assert.Contains("The bridge is not reachable.", cut.Markup), Wait);
        Assert.HasCount(2, cut.FindAll(".thread-approvals .approval-card"));
        Assert.HasCount(2, cut.FindAll(".thread-approvals button").Where(b => b.TextContent.Trim() == "Approve (runs once)").ToList());
    });

    private const string TwoProposalsJson = """
        [{"key":"github-create_issue","server":"github","tool":"create_issue","approvals":5,"created":"2026-12-20T15:00:00Z","rule":{"Name":null,"Server":"github","Tool":"create_issue","Arguments":{}}},
         {"key":"mail-send","server":"mail","tool":"send","approvals":3,"created":"2026-12-20T15:05:00Z","rule":{"Name":null,"Server":"mail","Tool":"send","Arguments":{}}}]
        """;

    private static Task ClickNoticeAsync(IRenderedComponent<CascadingAuthenticationState> cut, string text) =>
        cut.InvokeAsync(() => cut.FindAll(".rule-notice button").First(b => b.TextContent.Trim() == text).ClickAsync());

    [TestMethod]
    public Task ARuleSuggestedByADecision_IsCountedAndAnnounced_UntilReviewed() => WithThePageAsync(async cut =>
    {
        cut.WaitForAssertion(() => Assert.Contains("3 waiting for approval, 1 suggested rule", cut.Markup), Wait);
        Assert.AreEqual("4", cut.Find("[aria-controls=rb-approvals-panel] .activity-badge").TextContent);
        Assert.IsEmpty(cut.FindAll(".rule-notice"), "a rule suggested before the page opened is counted, not announced");

        _proposalsJson = TwoProposalsJson;
        await ClickAsync(cut, "Approve (runs once)");

        cut.WaitForAssertion(() => Assert.Contains("You keep approving mail/send.", cut.Find(".rule-notice").TextContent), Wait);
        Assert.Contains("2 waiting for approval, 2 suggested rules", cut.Markup);

        await ClickNoticeAsync(cut, "Review");

        cut.WaitForAssertion(() => Assert.Contains("mail/send, approved 3 times", cut.Find("#rb-approvals-panel").TextContent), Wait);
        Assert.IsEmpty(cut.FindAll(".rule-notice"));
    });

    [TestMethod]
    public Task AClosedNotice_StaysClosed_AndTheRuleStaysCounted() => WithThePageAsync(async cut =>
    {
        cut.WaitForAssertion(() => Assert.Contains("1 suggested rule", cut.Markup), Wait);
        _proposalsJson = TwoProposalsJson;
        await ClickAsync(cut, "Approve (runs once)");
        cut.WaitForAssertion(() => Assert.HasCount(1, cut.FindAll(".rule-notice")), Wait);

        await ClickNoticeAsync(cut, "Close");
        await ClickAsync(cut, "Approve (runs once)"); // loads the suggested rules again

        cut.WaitForAssertion(() => Assert.Contains("1 waiting for approval, 2 suggested rules", cut.Markup), Wait);
        Assert.IsEmpty(cut.FindAll(".rule-notice"));
    });

    [TestMethod]
    public Task ARuleDecidedElsewhere_TakesItsNoticeAway() => WithThePageAsync(async cut =>
    {
        cut.WaitForAssertion(() => Assert.Contains("1 suggested rule", cut.Markup), Wait);
        _proposalsJson = TwoProposalsJson;
        await ClickAsync(cut, "Approve (runs once)");
        cut.WaitForAssertion(() => Assert.HasCount(1, cut.FindAll(".rule-notice")), Wait);

        _proposalsJson = "[]";
        await ClickAsync(cut, "Approve (runs once)");

        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll(".rule-notice")), Wait);
        Assert.DoesNotContain("suggested rule", cut.Markup);
    });

    private sealed class OneClientFactory(HttpClient http) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => http;
    }

    // ── Changed arguments (app.js's changedArguments) ──────────────────

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    [TestMethod]
    public void ChangedArguments_PicksTheChangedKeys()
    {
        var original = Parse("""{"a":1,"b":"x","c":true}""");

        var (changes, error) = ApprovalText.ChangedArguments(original, """{"a":2,"b":"x","c":false}""");

        Assert.IsNull(error);
        Assert.IsNotNull(changes);
        var changed = Parse(changes.Value.GetRawText());
        Assert.AreEqual(2, changed.EnumerateObject().Count());
        Assert.AreEqual(2, changed.GetProperty("a").GetInt32());
        Assert.IsFalse(changed.GetProperty("c").GetBoolean());
        Assert.IsFalse(changed.TryGetProperty("b", out _), "the unchanged key isn't sent");
    }

    [TestMethod]
    public void ChangedArguments_AddedKeysGo_NullRemovesAndNullSets()
    {
        var original = Parse("""{"a":1,"b":"x"}""");

        var (changes, error) = ApprovalText.ChangedArguments(original, """{"a":1,"b":null,"c":3}""");

        Assert.IsNull(error);
        Assert.IsNotNull(changes);
        var changed = Parse(changes.Value.GetRawText());
        Assert.IsFalse(changed.TryGetProperty("a", out _), "the unchanged key isn't sent");
        Assert.AreEqual(JsonValueKind.Null, changed.GetProperty("b").ValueKind, "a null the user set is a change");
        Assert.AreEqual(3, changed.GetProperty("c").GetInt32());

        // A key missing from the edit is removed: the bridge drops it.
        (changes, error) = ApprovalText.ChangedArguments(original, """{"a":1}""");
        Assert.IsNull(error);
        Assert.IsNotNull(changes);
        changed = Parse(changes.Value.GetRawText());
        Assert.AreEqual(JsonValueKind.Null, changed.GetProperty("b").ValueKind);
    }

    [TestMethod]
    public void ChangedArguments_KeysLeftAsTheyWereArentSent()
    {
        var original = Parse("""{"a":1,"b":{"deep":[1,2]}}""");

        var (changes, error) = ApprovalText.ChangedArguments(original, """{"a":1,"b":{"deep":[1,2]}}""");

        Assert.IsNull(error);
        Assert.IsNull(changes, "nothing changed: nothing is sent, so the bridge keeps hidden values");
    }

    [TestMethod]
    public void ChangedArguments_RejectsInvalidJsonAndNonObjects()
    {
        var original = Parse("""{"a":1}""");

        var (changes, error) = ApprovalText.ChangedArguments(original, "{not json");
        Assert.IsNull(changes);
        Assert.AreEqual("The arguments aren't valid JSON.", error);

        (changes, error) = ApprovalText.ChangedArguments(original, "42");
        Assert.IsNull(changes);
        Assert.AreEqual("The arguments must be a JSON object.", error);

        (changes, error) = ApprovalText.ChangedArguments(original, "[1,2]");
        Assert.IsNull(changes);
        Assert.AreEqual("The arguments must be a JSON object.", error, "an array isn't an object");

        (changes, error) = ApprovalText.ChangedArguments(original, "");
        Assert.IsNull(changes);
        Assert.AreEqual("The arguments aren't valid JSON.", error);
    }

    [TestMethod]
    public void ChangedArguments_SendsChangedNestedValuesAsTheyAre()
    {
        var original = Parse("""{"list":[1,2],"obj":{"k":"v"}}""");

        var (changes, _) = ApprovalText.ChangedArguments(original, """{"list":[1,3],"obj":{"k":"w"}}""");

        Assert.IsNotNull(changes);
        var changed = Parse(changes.Value.GetRawText());
        Assert.AreEqual(JsonValueKind.Array, changed.GetProperty("list").ValueKind);
        Assert.AreEqual(3, changed.GetProperty("list")[1].GetInt32());
        Assert.AreEqual("w", changed.GetProperty("obj").GetProperty("k").GetString());
    }

    // ── Siblings (app.js's siblingsOf) ─────────────────────────────────

    [TestMethod]
    public void Siblings_CountTheWaitingCallsSharingTheSlot()
    {
        var approvals = new[]
        {
            Approval("a", session: "s1", server: "github", tool: "create_issue", caller: "host"),
            Approval("b", session: "s1", server: "github", tool: "create_issue", caller: "host"),
            Approval("c", session: "s1", server: "github", tool: "list_repos", caller: "host"),
            Approval("d", session: "s2", server: "github", tool: "create_issue", caller: "host"),
            Approval("e", session: "s1", server: "github", tool: "create_issue", caller: "sandbox"),
            Approval("f", session: null, server: "github", tool: "create_issue", caller: "host"),
        };

        Assert.AreEqual(2, ApprovalText.SiblingsOf(approvals[0], approvals), "a and b share the slot");
        Assert.AreEqual(1, ApprovalText.SiblingsOf(approvals[2], approvals), "another tool isn't a sibling");
        Assert.AreEqual(1, ApprovalText.SiblingsOf(approvals[3], approvals), "another session isn't a sibling");
        Assert.AreEqual(1, ApprovalText.SiblingsOf(approvals[4], approvals), "another caller isn't a sibling");
        Assert.AreEqual(0, ApprovalText.SiblingsOf(approvals[5], approvals), "a session-less call matches none, as app.js's filter requires b.session");
    }

    // ── Rule text (app.js's ruleText and what) ─────────────────────────

    [TestMethod]
    public void RuleText_SaysWhatRunsWithoutAsking()
    {
        Assert.AreEqual("create_issue on github runs without asking when repo is rdl/rockbot.",
            ApprovalText.RuleText(new RuleDefinition(Server: "github", Tool: "create_issue",
                Arguments: new Dictionary<string, string> { ["repo"] = "rdl/rockbot" })));

        Assert.AreEqual("Any tool on github runs without asking when repo is rdl/rockbot.",
            ApprovalText.RuleText(new RuleDefinition(Server: "github", Tool: "*",
                Arguments: new Dictionary<string, string> { ["repo"] = "rdl/rockbot" })));

        Assert.AreEqual("create_issue on github runs without asking, whatever its arguments.",
            ApprovalText.RuleText(new RuleDefinition(Server: "github", Tool: "create_issue")));

        Assert.AreEqual("Any tool on github runs without asking, whatever its arguments.",
            ApprovalText.RuleText(new RuleDefinition(Server: "github", Tool: "*")));
    }

    [TestMethod]
    public void RuleText_JoinsSeveralArgumentPatterns()
    {
        var text = ApprovalText.RuleText(new RuleDefinition(Server: "github", Tool: "create_issue",
            Arguments: new Dictionary<string, string> { ["repo"] = "rdl/*", ["state"] = "open" }));
        Assert.AreEqual("create_issue on github runs without asking when repo is rdl/* and state is open.", text);
    }

    [TestMethod]
    public void RuleSource_SaysWhereTheRuleComesFrom()
    {
        Func<DateTimeOffset, string> when = at => at.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        Assert.AreEqual("for session main, until 2026-12-20T15:34:05.0000000+00:00",
            ApprovalText.RuleSource(new RuleInForce("g1", "grant", new RuleDefinition(Server: "github", Tool: "create_issue"),
                Session: "main", Expires: new DateTimeOffset(2026, 12, 20, 15, 34, 5, TimeSpan.Zero)), when));

        Assert.AreEqual("from the bridge's config",
            ApprovalText.RuleSource(new RuleInForce(null, "config", new RuleDefinition(Server: "github", Tool: "list_repos")), when));

        Assert.AreEqual("accepted 2026-12-19T10:00:00.0000000+00:00",
            ApprovalText.RuleSource(new RuleInForce("r1", "accepted", new RuleDefinition(Server: "gitlab", Tool: "merge"),
                Created: new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero)), when));
    }

    [TestMethod]
    public void RuleSource_WithoutATime_LeavesItOut()
    {
        Func<DateTimeOffset, string> when = at => at.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

        // A grant without a time, and an accepted rule without its time: the time is left out,
        // not shown as the DateTimeOffset.MinValue fallback used to be.
        Assert.AreEqual("for session main",
            ApprovalText.RuleSource(new RuleInForce("g1", "grant", new RuleDefinition(Server: "github", Tool: "create_issue"),
                Session: "main", Expires: null), when));

        Assert.AreEqual("accepted",
            ApprovalText.RuleSource(new RuleInForce("r1", "accepted", new RuleDefinition(Server: "gitlab", Tool: "merge"),
                Created: null), when));
    }

    // ── Outcomes (app.js's decide) ─────────────────────────────────────

    private static readonly DateTimeOffset Then = new(2026, 12, 20, 15, 4, 5, TimeSpan.Zero);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("UTC");

    [TestMethod]
    public void Outcome_ApprovedSaysItRanOnce()
    {
        var outcome = ApprovalText.OutcomeFrom(new ApprovalDecisionResult(
            new DecidedApproval("create_issue", new ApprovalCallResult(false, null, [new ApprovalContentItem("text", "Done.")])),
            null, null, null), Zone);

        Assert.IsFalse(outcome.IsError);
        Assert.AreEqual("Approved: it ran once. The agent has been told and goes on.", outcome.Headline);
        Assert.IsNull(outcome.GrantLine);
        Assert.AreEqual("Done.", outcome.ResultText);
    }

    [TestMethod]
    public void Outcome_FailedShowsTheError()
    {
        var outcome = ApprovalText.OutcomeFrom(new ApprovalDecisionResult(
            new DecidedApproval("create_issue", new ApprovalCallResult(true, "repo not found")), null, null, null), Zone);

        Assert.IsTrue(outcome.IsError);
        Assert.AreEqual("It ran and failed: repo not found The agent has been told and goes on.", outcome.Headline);
    }

    [TestMethod]
    public void Outcome_ChangedArgumentsShow()
    {
        var outcome = ApprovalText.OutcomeFrom(new ApprovalDecisionResult(
            new DecidedApproval("create_issue", new ApprovalCallResult(false), Parse("""{"title":"x"}""")), null, null, null), Zone);

        Assert.AreEqual("Approved: it ran once. It ran with your changed arguments. The agent has been told and goes on.",
            outcome.Headline);
    }

    [TestMethod]
    public void Outcome_GrantSaysHowLongAndHowManyRan()
    {
        var outcome = ApprovalText.OutcomeFrom(new ApprovalDecisionResult(
            new DecidedApproval("create_issue"), new ApprovalGrant(new DateTimeOffset(2026, 12, 20, 15, 34, 5, TimeSpan.Zero)),
            ["a", "b"], null), Zone);

        Assert.AreEqual("This chat may call create_issue without asking until Dec 20, 3:34 PM; 2 more waiting call(s) ran too.",
            outcome.GrantLine);

        outcome = ApprovalText.OutcomeFrom(new ApprovalDecisionResult(
            new DecidedApproval("create_issue"), new ApprovalGrant(new DateTimeOffset(2026, 12, 20, 15, 34, 5, TimeSpan.Zero)),
            null, null), Zone);
        Assert.AreEqual("This chat may call create_issue without asking until Dec 20, 3:34 PM.", outcome.GrantLine);
    }

    [TestMethod]
    public void ButtonLabel_CountsTheSuggestedRules()
    {
        Assert.AreEqual("0 waiting for approval", ApprovalText.ButtonLabel(0, 0));
        Assert.AreEqual("2 waiting for approval, 1 suggested rule", ApprovalText.ButtonLabel(2, 1));
        Assert.AreEqual("0 waiting for approval, 2 suggested rules", ApprovalText.ButtonLabel(0, 2));
    }

    [TestMethod]
    public void Outcome_ResultTextJoinsThePiecesAndShowsBinaryOnesByType()
    {
        var outcome = ApprovalText.OutcomeFrom(new ApprovalDecisionResult(
            new DecidedApproval("create_issue", new ApprovalCallResult(false, null,
            [new ApprovalContentItem("text", "Line one."), new ApprovalContentItem("image"), new ApprovalContentItem("text", "Line two.")])),
            null, null, null), Zone);

        Assert.AreEqual("Line one.\n[image]\nLine two.", outcome.ResultText);
    }

    [TestMethod]
    public void BusyText_IsThePlainClients()
    {
        // What the card says while the decision goes.
        Assert.AreEqual("Approved; running the call…", ApprovalText.BusyText(true));
        Assert.AreEqual("Rejecting…", ApprovalText.BusyText(false));
    }

    // ── Formatting helpers ─────────────────────────────────────────────

    [TestMethod]
    public void When_ShowsTheTimeInTheGivenZone()
    {
        Assert.AreEqual("Dec 20, 3:04 PM", ApprovalText.When(Then, TimeZoneInfo.Utc));
    }

    [TestMethod]
    public void When_TheSentinelTimes_AreShownAsTheyCome()
    {
        // MinValue and MaxValue can't be shifted into every zone — the shift can leave
        // DateTimeOffset's range — so they're shown as they come, in any zone.
        var behind = TimeZoneInfo.CreateCustomTimeZone("behind", TimeSpan.FromHours(-5), "behind", "behind");
        var ahead = TimeZoneInfo.CreateCustomTimeZone("ahead", TimeSpan.FromHours(5.5), "ahead", "ahead");

        Assert.AreEqual("Jan 1, 12:00 AM", ApprovalText.When(DateTimeOffset.MinValue, behind));
        Assert.AreEqual("Jan 1, 12:00 AM", ApprovalText.When(DateTimeOffset.MinValue, TimeZoneInfo.Utc));
        Assert.AreEqual("Dec 31, 11:59 PM", ApprovalText.When(DateTimeOffset.MaxValue, ahead));
        Assert.AreEqual("Dec 31, 11:59 PM", ApprovalText.When(DateTimeOffset.MaxValue, TimeZoneInfo.Utc));
    }

    [TestMethod]
    public void Short_CutsLongTextWithAnEllipsis()
    {
        Assert.AreEqual("abc…", ApprovalText.Short("abcdefg", 3));
        Assert.AreEqual("abc", ApprovalText.Short("abc", 3));
    }

    [TestMethod]
    public void PrettyArguments_IndentTheJson()
    {
        var text = ApprovalText.PrettyArguments(Parse("""{"a":1}"""));
        StringAssert.Contains(text, "\n  \"a\": 1");
    }

    // ── Fakes ──────────────────────────────────────────────────────────

    private static PendingApproval Approval(string id, string? session = "s1", string server = "github",
        string tool = "create_issue", string caller = "host") =>
        new(id, server, tool, "write", DateTimeOffset.UtcNow, caller, session, JsonDocument.Parse("{}").RootElement);
}