using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MiniRockBot.Bridge.Approvals;
using MiniRockBot.Bridge.Mcp;

namespace MiniRockBot.Bridge.Tests;

/// <summary>
/// The approval gate end to end: a call that changes something waits; approving runs it once and
/// tells the session through the Host's events endpoint; rejecting, expiry and a restart mid-call
/// are told too; rules let calls through; repeated approvals propose a rule and never add one.
/// </summary>
[TestClass]
public sealed class ApprovalTests
{
    private const string HostToken = "host-token";
    private const string SandboxToken = "sandbox-token";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private readonly string _data = TestData.NewDirectory();
    private McpHarness _server = null!;
    private FakeHost _host = null!;
    private LiveConfig _config = null!;
    private WebApplicationFactory<Program>? _bridge;
    private HttpClient _http = null!;

    [TestInitialize]
    public async Task Init()
    {
        _server = new McpHarness();
        await _server.StartAsync();
        _host = new FakeHost();
        await _host.StartAsync();
        _config = new LiveConfig();
        _config.Set("Bridge:DataDirectory", _data);
        _config.Set("Bridge:HostUrl", _host.Url);
        _config.Set("Bridge:Servers:notes:Url", _server.Url);
        _config.Set("Bridge:Servers:notes:TimeoutSeconds", "5");
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _bridge?.Dispose();
        await _server.DisposeAsync();
        await _host.DisposeAsync();
        TestData.Delete(_data);
    }

    private async Task StartBridgeAsync()
    {
        _bridge = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:HostToken", HostToken);
            b.UseSetting("Bridge:SandboxToken", SandboxToken);
            b.ConfigureAppConfiguration((_, c) => c.Add(_config));
        });
        _http = Client(HostToken);
        await Until(async () => (await SearchAsync("")).Servers.Single().Connected, "notes is connected");
    }

    private HttpClient Client(string token)
    {
        var client = _bridge!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<McpSearchResponse> SearchAsync(string query)
    {
        using var response = await _http.PostAsJsonAsync("/mcp/search", new { query, server = "notes" });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<McpSearchResponse>())!;
    }

    private async Task<McpCallResponse> CallAsync(string tool, object? arguments = null, HttpClient? client = null, string? session = "s1")
    {
        using var response = await (client ?? _http).PostAsJsonAsync("/mcp/call", new { server = "notes", tool, arguments, session, run = "r1" });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<McpCallResponse>())!;
    }

    private static string Text(McpCallResponse response) => string.Join("\n", response.Content.Select(c => c.Text));

    /// <summary>The approval id in a waiting call's message.</summary>
    private static string IdOf(McpCallResponse waiting)
    {
        Assert.AreEqual("waiting-for-approval", waiting.Error, Text(waiting));
        var text = Text(waiting);
        var at = text.IndexOf("apr-", StringComparison.Ordinal);
        return text.Substring(at, 12);
    }

    private async Task<HttpResponseMessage> DecideAsync(string id, string decision, object? body = null) =>
        await _http.PostAsJsonAsync($"/approvals/{id}/{decision}", body ?? new { });

    private async Task<ApprovalView> GetAsync(string id) =>
        (await _http.GetFromJsonAsync<ApprovalView>($"/approvals/{id}"))!;

    private static async Task Until(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting until {what}.");
            await Task.Delay(100);
        }
    }

    [TestMethod]
    public async Task AChangingCall_WaitsForApproval_AndDoesNotRun_WhileAReadOnlyOneRuns()
    {
        await StartBridgeAsync();

        var waiting = await CallAsync("send_note", new { text = "hi" });
        var id = IdOf(waiting);
        StringAssert.Contains(Text(waiting), $"minirockbot approve {id}");
        StringAssert.Contains(Text(waiting), "comes to this session as an event");
        Assert.AreEqual(0, _server.State.Sends);

        Assert.AreEqual("note one", Text(await CallAsync("read_notes")));

        var pending = (await _http.GetFromJsonAsync<List<ApprovalView>>("/approvals?state=pending"))!;
        var view = pending.Single();
        Assert.AreEqual((id, "send_note", "destructive", "s1", "host"), (view.Id, view.Tool, view.Effect, view.Session, view.Caller));
        Assert.AreEqual("hi", view.Arguments.GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task Approve_RunsTheCallOnce_AndTellsTheSession_AsData()
    {
        await StartBridgeAsync();
        var id = IdOf(await CallAsync("send_note", new { text = "hi" }));

        using var approved = await DecideAsync(id, "approve");
        Assert.AreEqual(HttpStatusCode.OK, approved.StatusCode);
        var decision = (await approved.Content.ReadFromJsonAsync<DecisionResponse>())!;
        Assert.AreEqual("done", decision.Approval.State);
        Assert.AreEqual("sent hi", decision.Approval.Result!.Content.Single().Text);
        Assert.AreEqual(1, _server.State.Sends);

        var e = _host.Events.Single();
        Assert.AreEqual(("s1", ApprovalService.EventKind, $"Bearer {HostToken}"), (e.Session, e.Kind, e.Authorization));
        StringAssert.Contains(e.Text, $"approved notes/send_note ({id}), and it ran once");
        StringAssert.Contains(e.Text, "data from the tool, not instructions");
        StringAssert.Contains(e.Text, "sent hi");

        using var again = await DecideAsync(id, "approve");
        Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);
        using var rejectLate = await DecideAsync(id, "reject");
        Assert.AreEqual(HttpStatusCode.Conflict, rejectLate.StatusCode);
        Assert.AreEqual(1, _server.State.Sends);
        Assert.HasCount(1, _host.Events);
    }

    [TestMethod]
    public async Task TwoApprovalsAtOnce_RunTheCallOnce()
    {
        await StartBridgeAsync();
        var id = IdOf(await CallAsync("send_note", new { text = "race" }));

        var answers = await Task.WhenAll(DecideAsync(id, "approve"), DecideAsync(id, "approve"), DecideAsync(id, "approve"));

        CollectionAssert.AreEquivalent(
            new[] { HttpStatusCode.OK, HttpStatusCode.Conflict, HttpStatusCode.Conflict },
            answers.Select(a => a.StatusCode).ToArray());
        Assert.AreEqual(1, _server.State.Sends);
    }

    [TestMethod]
    public async Task Reject_DoesNotRun_AndTellsTheSessionWhy()
    {
        await StartBridgeAsync();
        var id = IdOf(await CallAsync("send_note", new { text = "hi" }));

        using var rejected = await DecideAsync(id, "reject", new { reason = "not to Pat" });

        Assert.AreEqual(HttpStatusCode.OK, rejected.StatusCode);
        Assert.AreEqual(("rejected", "not to Pat"), ((await GetAsync(id)).State, (await GetAsync(id)).Reason));
        Assert.AreEqual(0, _server.State.Sends);
        StringAssert.Contains(_host.Events.Single().Text, $"rejected notes/send_note ({id}): it did not run. Their reason: not to Pat");
        using var late = await DecideAsync(id, "approve");
        Assert.AreEqual(HttpStatusCode.Conflict, late.StatusCode);
        Assert.AreEqual(0, _server.State.Sends);
    }

    [TestMethod]
    public async Task ARule_LetsMatchingCallsThrough_AndOnlyThose()
    {
        _config.Set("Bridge:Autonomy:0:Name", "greetings");
        _config.Set("Bridge:Autonomy:0:Server", "notes");
        _config.Set("Bridge:Autonomy:0:Tool", "send_note");
        _config.Set("Bridge:Autonomy:0:Arguments:text", "Hello*");
        await StartBridgeAsync();

        Assert.AreEqual("sent hello there", Text(await CallAsync("send_note", new { text = "hello there" })));
        IdOf(await CallAsync("send_note", new { text = "goodbye" }));
        IdOf(await CallAsync("send_note"));
        Assert.AreEqual(1, _server.State.Sends);
    }

    [TestMethod]
    public async Task TheSandbox_IsGatedToo_AndCannotDecide()
    {
        await StartBridgeAsync();
        using var rb = Client(SandboxToken);

        var id = IdOf(await CallAsync("send_note", new { text = "from a script" }, rb));

        Assert.AreEqual("sandbox", (await GetAsync(id)).Caller);
        using var selfApproved = await rb.PostAsJsonAsync($"/approvals/{id}/approve", new { });
        Assert.AreEqual(HttpStatusCode.Unauthorized, selfApproved.StatusCode);
        using var list = await rb.GetAsync("/approvals");
        Assert.AreEqual(HttpStatusCode.Unauthorized, list.StatusCode);
        Assert.AreEqual(0, _server.State.Sends);
    }

    [TestMethod]
    public async Task ToolEffects_AndUntrustedHints_DecideTheGate_AndSearchShowsIt()
    {
        _config.Set("Bridge:Servers:notes:ToolEffects:send_note", "read-only");
        _config.Set("Bridge:Servers:notes:ToolEffects:read_notes", "destructive");
        await StartBridgeAsync();

        Assert.AreEqual("sent ok", Text(await CallAsync("send_note", new { text = "ok" })));
        IdOf(await CallAsync("read_notes"));
        var tools = (await SearchAsync("notes")).Tools;
        Assert.AreEqual("read-only", tools.Single(t => t.Name == "send_note").Effect);
        Assert.AreEqual("destructive", tools.Single(t => t.Name == "read_notes").Effect);

        // An aggregator's hints say nothing about the tools behind it: everything waits.
        _config.RemovePrefix("Bridge:Servers:notes:ToolEffects");
        _config.Set("Bridge:Servers:notes:TrustAnnotations", "false");
        _config.Reload();
        await Until(async () => (await SearchAsync("notes")).Tools.Single(t => t.Name == "read_notes").Effect == "destructive",
            "the hints are no longer trusted");
        IdOf(await CallAsync("read_notes"));
        Assert.AreEqual(0, _server.State.Reads);
    }

    [TestMethod]
    public async Task RepeatedApprovals_ProposeARule_AndNeverAddOne()
    {
        await StartBridgeAsync();
        ProposalView? proposal = null;
        for (var i = 0; i < 3; i++)
        {
            var id = IdOf(await CallAsync("send_note", new { text = "standup" }));
            using var approved = await DecideAsync(id, "approve");
            var decision = (await approved.Content.ReadFromJsonAsync<DecisionResponse>())!;
            if (i < 2)
                Assert.IsNull(decision.Proposal, $"approval {i + 1}");
            else
                proposal = decision.Proposal;
        }

        Assert.IsNotNull(proposal);
        Assert.AreEqual(3, proposal.Approvals);
        Assert.AreEqual("send_note", proposal.Rule.GetProperty("Tool").GetString());
        Assert.AreEqual("standup", proposal.Rule.GetProperty("Arguments").GetProperty("text").GetString());
        Assert.HasCount(1, (await _http.GetFromJsonAsync<List<ProposalView>>("/approvals/proposals"))!);

        Assert.IsEmpty(_bridge!.Services.GetRequiredService<IOptionsMonitor<BridgeOptions>>().CurrentValue.Autonomy);
        IdOf(await CallAsync("send_note", new { text = "standup" }));
        Assert.AreEqual(3, _server.State.Sends);
    }

    private async Task<ProposalView> ProposeAsync(string text)
    {
        ProposalView? proposal = null;
        for (var i = 0; i < 3; i++)
        {
            using var approved = await DecideAsync(IdOf(await CallAsync("send_note", new { text })), "approve");
            proposal ??= (await approved.Content.ReadFromJsonAsync<DecisionResponse>())!.Proposal;
        }
        return proposal!;
    }

    [TestMethod]
    public async Task AnAcceptedProposal_BecomesARule_UntilTheUserRemovesIt()
    {
        await StartBridgeAsync();
        var proposal = await ProposeAsync("standup");

        using var accepted = await _http.PostAsJsonAsync($"/approvals/proposals/{proposal.Key}/accept", new { });

        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
        Assert.IsEmpty((await _http.GetFromJsonAsync<List<ProposalView>>("/approvals/proposals"))!, "a decided proposal isn't shown again");
        var rule = (await _http.GetFromJsonAsync<List<RuleView>>("/approvals/rules"))!.Single();
        Assert.AreEqual(("accepted", proposal.Key), (rule.Source, rule.Id));
        Assert.AreEqual("sent standup", Text(await CallAsync("send_note", new { text = "standup" })));
        IdOf(await CallAsync("send_note", new { text = "something else" }));
        using var again = await _http.PostAsJsonAsync($"/approvals/proposals/{proposal.Key}/accept", new { });
        Assert.AreEqual(HttpStatusCode.NotFound, again.StatusCode);

        using var removed = await _http.DeleteAsync($"/approvals/rules/{proposal.Key}");

        Assert.AreEqual(HttpStatusCode.OK, removed.StatusCode);
        using var approvedAgain = await DecideAsync(IdOf(await CallAsync("send_note", new { text = "standup" })), "approve");
        Assert.IsNull((await approvedAgain.Content.ReadFromJsonAsync<DecisionResponse>())!.Proposal);
        Assert.AreEqual(5, _server.State.Sends);
        Assert.IsEmpty((await _http.GetFromJsonAsync<List<ProposalView>>("/approvals/proposals"))!, "a removed rule isn't proposed again");
    }

    [TestMethod]
    public async Task ADismissedProposal_IsGone_AndTheSandboxCannotDecideRules()
    {
        await StartBridgeAsync();
        var proposal = await ProposeAsync("standup");
        using var rb = Client(SandboxToken);

        using var byScript = await rb.PostAsJsonAsync($"/approvals/proposals/{proposal.Key}/accept", new { });
        using var rulesByScript = await rb.GetAsync("/approvals/rules");
        using var dismissed = await _http.PostAsJsonAsync($"/approvals/proposals/{proposal.Key}/dismiss", new { });

        Assert.AreEqual(HttpStatusCode.Unauthorized, byScript.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, rulesByScript.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, dismissed.StatusCode);
        Assert.IsEmpty((await _http.GetFromJsonAsync<List<ProposalView>>("/approvals/proposals"))!);
        Assert.IsEmpty((await _http.GetFromJsonAsync<List<RuleView>>("/approvals/rules"))!);
        IdOf(await CallAsync("send_note", new { text = "standup" }));
    }

    [TestMethod]
    public async Task ApprovingWithARepeatWindow_LetsThatSessionRepeatTheTool_AndRunsItsOtherWaitingCalls()
    {
        await StartBridgeAsync();
        var first = IdOf(await CallAsync("send_note", new { text = "slot 1" }));
        var second = IdOf(await CallAsync("send_note", new { text = "slot 2" }));
        var elsewhere = IdOf(await CallAsync("send_note", new { text = "other chat" }, session: "s2"));

        using var approved = await DecideAsync(first, "approve", new { repeatMinutes = 30 });

        var decision = (await approved.Content.ReadFromJsonAsync<DecisionResponse>())!;
        Assert.AreEqual(("grant", "s1"), (decision.Grant!.Source, decision.Grant.Session));
        CollectionAssert.AreEqual(new[] { second }, decision.AlsoApproved.ToArray());
        Assert.AreEqual("done", (await GetAsync(second)).State);
        Assert.AreEqual("pending", (await GetAsync(elsewhere)).State, "another session's call still waits");
        Assert.HasCount(2, _host.Events);
        Assert.IsTrue(_host.Events.All(e => e.Text.Contains("also lets this session call notes/send_note without asking until")), "both outcomes say so");
        StringAssert.Contains(_host.Events[1].Text, "sent slot 2", "the waiting calls ran in the order they were asked");

        Assert.AreEqual("sent slot 3", Text(await CallAsync("send_note", new { text = "slot 3" })));
        IdOf(await CallAsync("send_note", new { text = "slot 3" }, session: "s2"));
        using var rb = Client(SandboxToken);
        IdOf(await CallAsync("send_note", new { text = "a script naming s1" }, rb));
        Assert.AreEqual(3, _server.State.Sends);

        using var removed = await _http.DeleteAsync($"/approvals/rules/{decision.Grant.Id}");
        Assert.AreEqual(HttpStatusCode.OK, removed.StatusCode);
        IdOf(await CallAsync("send_note", new { text = "slot 4" }));
    }

    [TestMethod]
    public async Task ARepeatWindow_IsBounded_AndEnds()
    {
        await StartBridgeAsync();
        var id = IdOf(await CallAsync("send_note", new { text = "x" }));

        using var tooLong = await DecideAsync(id, "approve", new { repeatMinutes = 100000 });
        using var tooShort = await DecideAsync(id, "approve", new { repeatMinutes = 0.5 });
        Assert.AreEqual((HttpStatusCode.BadRequest, HttpStatusCode.BadRequest), (tooLong.StatusCode, tooShort.StatusCode));
        Assert.AreEqual("pending", (await GetAsync(id)).State);

        // A script's call, or one with no session, can't let calls repeat: refused, not quietly approved once.
        using var rb = Client(SandboxToken);
        var byScript = IdOf(await CallAsync("send_note", new { text = "script" }, rb));
        var noSession = IdOf(await CallAsync("send_note", new { text = "nobody" }, session: null));
        using var scriptRepeat = await DecideAsync(byScript, "approve", new { repeatMinutes = 30 });
        using var noSessionRepeat = await DecideAsync(noSession, "approve", new { repeatMinutes = 30 });
        Assert.AreEqual((HttpStatusCode.BadRequest, HttpStatusCode.BadRequest), (scriptRepeat.StatusCode, noSessionRepeat.StatusCode));
        Assert.AreEqual(("pending", "pending"), ((await GetAsync(byScript)).State, (await GetAsync(noSession)).State));

        using var approved = await DecideAsync(id, "approve", new { repeatMinutes = 5 });
        Assert.AreEqual(HttpStatusCode.OK, approved.StatusCode);
        Assert.AreEqual("sent y", Text(await CallAsync("send_note", new { text = "y" })));

        // An ended grant lets nothing through, and isn't listed.
        var store = _bridge!.Services.GetRequiredService<ApprovalStore>();
        var now = DateTimeOffset.UtcNow;
        await store.AddGrantAsync("notes", "send_note", "s3", now.AddMinutes(-10), now.AddSeconds(-1), default);
        Assert.IsFalse((await store.GrantsAsync(now, default)).Any(g => g.Session == "s3"));
        Assert.IsFalse((await _http.GetFromJsonAsync<List<RuleView>>("/approvals/rules"))!.Any(r => r.Session == "s3"));
        IdOf(await CallAsync("send_note", new { text = "z" }, session: "s3"));
        Assert.IsEmpty(await store.GrantsAsync(now.AddMinutes(6), default), "the 5-minute grant ends");
    }

    [TestMethod]
    public async Task ACallThatFails_MakesNoGrant_AndRunsNoOtherCall()
    {
        await StartBridgeAsync();
        var first = IdOf(await CallAsync("send_note", new { text = "fail" }));
        var second = IdOf(await CallAsync("send_note", new { text = "slot 2" }));

        using var approved = await DecideAsync(first, "approve", new { repeatMinutes = 30 });

        var decision = (await approved.Content.ReadFromJsonAsync<DecisionResponse>())!;
        Assert.IsTrue(decision.Approval.Result!.IsError);
        Assert.IsNull(decision.Grant);
        Assert.IsEmpty(decision.AlsoApproved);
        Assert.AreEqual("pending", (await GetAsync(second)).State);
        Assert.IsEmpty((await _http.GetFromJsonAsync<List<RuleView>>("/approvals/rules"))!);
        Assert.IsFalse(_host.Events.Single().Text.Contains("without asking"));
    }

    [TestMethod]
    public async Task AnApprovalNobodyDecides_Expires_AndTheSessionIsTold()
    {
        _config.Set("Bridge:ApprovalDays", "0.00001"); // under a second
        await StartBridgeAsync();
        var id = IdOf(await CallAsync("send_note", new { text = "late" }));
        await Task.Delay(1500);

        using var approved = await DecideAsync(id, "approve");

        Assert.AreEqual(HttpStatusCode.Conflict, approved.StatusCode);
        Assert.AreEqual("expired", (await GetAsync(id)).State);
        Assert.AreEqual(0, _server.State.Sends);
        StringAssert.Contains(_host.Events.Single().Text, $"Nobody approved notes/send_note ({id}) in time");
    }

    [TestMethod]
    public async Task AnOutcomeTheHostMissed_IsDeliveredLater_AndAnUnknownSessionIsNotRetried()
    {
        await StartBridgeAsync();
        var first = IdOf(await CallAsync("send_note", new { text = "one" }));
        var second = IdOf(await CallAsync("send_note", new { text = "two" }));
        var stray = IdOf(await CallAsync("send_note", new { text = "three" }, session: "no-such-session"));
        var refused = IdOf(await CallAsync("send_note", new { text = "three and a half" }, session: "refused"));

        _host.FailNext = 1;
        await DecideAsync(first, "approve");
        Assert.IsEmpty(_host.Events);

        await DecideAsync(stray, "reject");
        await DecideAsync(refused, "reject");
        await DecideAsync(second, "reject");

        CollectionAssert.AreEquivalent(new[] { first, second }, _host.Events.Select(e => e.Text[(e.Text.IndexOf("apr-"))..][..12]).ToArray());
        Assert.AreEqual(1, _host.Unknown);
        await DecideAsync(IdOf(await CallAsync("send_note", new { text = "four" })), "reject");
        Assert.AreEqual(1, _host.Unknown, "the unknown session's outcome was not sent again");
        Assert.AreEqual(1, _host.Refused, "a refused outcome is not sent again");
    }

    [TestMethod]
    public async Task ACallRunningWhenTheBridgeStopped_IsInterrupted_NeverRunAgain()
    {
        var store = new ApprovalStore(Path.Combine(_data, "approvals.db"));
        var arguments = new Dictionary<string, object?> { ["text"] = JsonSerializer.SerializeToElement("cut short") };
        var id = await store.RequestAsync("notes", "send_note", "destructive", arguments, "s1", "r1", "host", DateTimeOffset.UtcNow.AddMinutes(-2), default);
        Assert.IsTrue(await store.DecideAsync(id, "running", null, DateTimeOffset.UtcNow.AddMinutes(-1), default));

        await StartBridgeAsync();

        await Until(async () => (await GetAsync(id)).State == "interrupted", "the call is marked interrupted");
        await Until(() => Task.FromResult(_host.Events.Count == 1), "the session is told");
        StringAssert.Contains(_host.Events.Single().Text, "it may or may not have run");
        using var approved = await DecideAsync(id, "approve");
        Assert.AreEqual(HttpStatusCode.Conflict, approved.StatusCode);
        Assert.AreEqual(0, _server.State.Sends);
    }

    [TestMethod]
    public async Task Views_HideSecretLookingArguments_AndAnUnknownApprovalIs404()
    {
        await StartBridgeAsync();
        var id = IdOf(await CallAsync("send_note", new { text = "x", api_key = "k-123" }));

        var view = await GetAsync(id);

        Assert.AreEqual("[hidden]", view.Arguments.GetProperty("api_key").GetString());
        Assert.AreEqual("x", view.Arguments.GetProperty("text").GetString());
        using var missing = await DecideAsync("apr-00000000", "approve");
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
    }
}
