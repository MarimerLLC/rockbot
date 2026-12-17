using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using MiniRockBot.Bridge.Mcp;
using MiniRockBot.Bridge.Operations;

namespace MiniRockBot.Bridge.Tests;

/// <summary>
/// Questions for the user, end to end: a task's question and a plain call's, answered by the user
/// only; the checks that decline a question unseen; the agent's own <c>ask_user</c>; lapses and restarts.
/// </summary>
[TestClass]
public sealed class QuestionTests
{
    private const string HostToken = "host-token";
    private const string SandboxToken = "sandbox-token";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly string _data = TestData.NewDirectory();
    private McpHarness _server = null!;
    private FakeHost _host = null!;
    private LiveConfig _config = null!;
    private WebApplicationFactory<Program>? _bridge;
    private HttpClient _http = null!;

    public TestContext TestContext { get; set; } = null!;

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
        _config.Set("Bridge:TaskPollMinMs", "20");
        _config.Set("Bridge:TaskPollMaxMs", "200");
        _config.Set("Bridge:OperationSweepSeconds", "0.2");
        _config.Set("Bridge:Servers:notes:Url", _server.Url);
        _config.Set("Bridge:Servers:notes:TimeoutSeconds", "5");
        _config.Set("Bridge:Servers:notes:Tasks", "true");
        _config.Set("Bridge:Servers:notes:Elicitation", "ask-user");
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
        await Until(async () =>
        {
            using var response = await _http.PostAsJsonAsync("/mcp/search", new { query = "", server = "notes" });
            return (await response.Content.ReadFromJsonAsync<McpSearchResponse>())!.Servers.Single().Connected;
        }, "notes is connected");
    }

    private HttpClient Client(string token)
    {
        var client = _bridge!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<McpCallResponse> CallAsync(string tool, object? arguments = null, string? session = "s1")
    {
        using var response = await _http.PostAsJsonAsync("/mcp/call", new { server = "notes", tool, arguments, session, run = "r1" });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<McpCallResponse>())!;
    }

    private async Task<OperationView> GetAsync(string id) => (await _http.GetFromJsonAsync<OperationView>($"/operations/{id}"))!;

    private Task<HttpResponseMessage> AnswerAsync(string id, object answer, HttpClient? client = null) =>
        (client ?? _http).PostAsJsonAsync($"/operations/{id}/answer", answer);

    /// <summary>The first event of <paramref name="kind"/> mentioning <paramref name="text"/>.</summary>
    private async Task<FakeHost.Received> EventAsync(string kind, string text)
    {
        FakeHost.Received? found = null;
        await Until(() => Task.FromResult((found = _host.Events.FirstOrDefault(e => e.Kind == kind && e.Text.Contains(text, StringComparison.Ordinal))) is not null),
            $"a {kind} event about {text}");
        return found!;
    }

    /// <summary>The id of the question the session was told about.</summary>
    private async Task<string> QuestionAsync(string about)
    {
        var e = await EventAsync(TaskOperations.QuestionEventKind, about);
        var at = e.Text.IndexOf("question, op-", StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, at, e.Text);
        return e.Text.Substring(at + "question, ".Length, 11);
    }

    private static string Text(McpCallResponse response) => string.Join("\n", response.Content.Select(c => c.Text));

    private static async Task Until(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting until {what}.");
            await Task.Delay(50);
        }
    }

    [TestMethod]
    public async Task ATasksQuestion_GoesToTheUser_AndTheirAnswerResumesIt()
    {
        await StartBridgeAsync();

        var started = await CallAsync("survey", new { topic = "dogs" });
        Assert.IsNotNull(started.Operation, Text(started));

        var id = await QuestionAsync("Which year of dogs?");
        var told = _host.Events.Single(e => e.Kind == TaskOperations.QuestionEventKind);
        Assert.AreEqual("s1", told.Session);
        StringAssert.Contains(told.Text, $"operation {started.Operation}");
        StringAssert.Contains(told.Text, "year (integer, required)");
        StringAssert.Contains(told.Text, "Only the user can answer it");
        var question = await GetAsync(id);
        Assert.AreEqual("question", question.Kind);
        Assert.AreEqual("running", question.Status);

        // Checked against the schema, nothing coerced: the question stays open.
        using (var wrong = await AnswerAsync(id, new { action = "accept", content = new { year = "2001" } }))
            Assert.AreEqual(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.AreEqual("running", (await GetAsync(id)).Status);

        using (var right = await AnswerAsync(id, new { action = "accept", content = new { year = 2001 } }))
            Assert.AreEqual(HttpStatusCode.OK, right.StatusCode, await right.Content.ReadAsStringAsync());
        var result = await EventAsync(TaskOperations.EventKind, started.Operation);
        StringAssert.Contains(result.Text, "surveyed dogs for 2001");
        Assert.AreEqual("completed", (await GetAsync(id)).Status);
        Assert.IsNull((await GetAsync(id)).Result, "a server's answer isn't kept");

        using (var again = await AnswerAsync(id, new { action = "accept", content = new { year = 1 } }))
            Assert.AreEqual(HttpStatusCode.Conflict, again.StatusCode);
    }

    [TestMethod]
    public async Task AQuestionWithNoFields_IsAConfirmation_AcceptedWithNothingInIt()
    {
        await StartBridgeAsync();
        var started = await CallAsync("confirm");
        var id = await QuestionAsync("Go ahead?");

        using (var answer = await AnswerAsync(id, new { action = "accept" }))
            Assert.AreEqual(HttpStatusCode.OK, answer.StatusCode, await answer.Content.ReadAsStringAsync());
        StringAssert.Contains((await EventAsync(TaskOperations.EventKind, started.Operation!)).Text, "confirmation: accept");
    }

    [TestMethod]
    public async Task TheResultSays_WhatTheUserWasAsked()
    {
        await StartBridgeAsync();
        var started = await CallAsync("survey", new { topic = "frogs" });
        var id = await QuestionAsync("Which year of frogs?");
        using (var answer = await AnswerAsync(id, new { action = "accept", content = new { year = 1971 } }))
            Assert.AreEqual(HttpStatusCode.OK, answer.StatusCode);

        StringAssert.Contains((await EventAsync(TaskOperations.EventKind, started.Operation!)).Text, $"it asked the user: {id} answered");
    }

    [TestMethod]
    public async Task ATasksQuestion_OutlivesABridgeRestart()
    {
        await StartBridgeAsync();
        var started = await CallAsync("survey", new { topic = "cats" });
        var id = await QuestionAsync("Which year of cats?");
        // Events are at least once: restarting before "delivered" is recorded would tell it again.
        await Until(async () => (await GetAsync(id)).Delivered, "the question is marked told");

        _bridge!.Dispose();
        await StartBridgeAsync();

        using (var answer = await AnswerAsync(id, new { action = "accept", content = new { year = 1990 } }))
            Assert.AreEqual(HttpStatusCode.OK, answer.StatusCode, await answer.Content.ReadAsStringAsync());
        StringAssert.Contains((await EventAsync(TaskOperations.EventKind, started.Operation!)).Text, "surveyed cats for 1990");
        Assert.HasCount(1, _host.Events.Where(e => e.Kind == TaskOperations.QuestionEventKind), "the question is told once");
    }

    [TestMethod]
    public async Task APlainCallsQuestion_ParksTheCall_WhichFinishesInTheBackground_PastItsTimeout()
    {
        // Long enough for the question to be recorded on a busy machine (it stops the timeout).
        _config.Set("Bridge:Servers:notes:TimeoutSeconds", "3");
        await StartBridgeAsync();

        var parked = await CallAsync("survey_now", new { topic = "owls" });
        Assert.IsFalse(parked.IsError, Text(parked));
        Assert.IsNotNull(parked.Operation);
        StringAssert.Contains(Text(parked), "asked the user a question");
        var id = await QuestionAsync("Which year of owls?");

        // Longer than the call's timeout: the wait for the user doesn't count.
        await Task.Delay(TimeSpan.FromSeconds(3.5), TestContext.CancellationToken);
        using (var answer = await AnswerAsync(id, new { action = "accept", content = new { year = 1999 } }))
            Assert.AreEqual(HttpStatusCode.OK, answer.StatusCode, await answer.Content.ReadAsStringAsync());

        var result = await EventAsync(TaskOperations.EventKind, parked.Operation);
        StringAssert.Contains(result.Text, "surveyed owls for 1999 (asked)");
        Assert.AreEqual("completed", (await GetAsync(parked.Operation)).Status);
    }

    [TestMethod]
    public async Task APlainCallWithoutAQuestion_AnswersAsUsual()
    {
        await StartBridgeAsync();
        var read = await CallAsync("read_notes");
        Assert.IsNull(read.Operation);
        Assert.AreEqual("note one", Text(read));
    }

    [TestMethod]
    public async Task OnlyTheUserAnswers_AndScriptsDontSeeWhatIsAsked()
    {
        await StartBridgeAsync();
        await CallAsync("survey", new { topic = "bats" });
        var id = await QuestionAsync("Which year of bats?");
        var sandbox = Client(SandboxToken);

        using (var answer = await AnswerAsync(id, new { action = "accept", content = new { year = 2000 } }, sandbox))
            Assert.IsTrue(answer.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, answer.StatusCode.ToString());
        using (var cancel = await sandbox.PostAsync($"/operations/{id}/cancel?session=s1", null))
            Assert.AreEqual(HttpStatusCode.Forbidden, cancel.StatusCode);
        var listed = await sandbox.GetFromJsonAsync<List<OperationView>>("/operations?session=s1");
        var seen = listed!.Single(o => o.Id == id);
        Assert.IsFalse(seen.Arguments.EnumerateObject().Any(), seen.Arguments.GetRawText());
        Assert.AreEqual("running", (await GetAsync(id)).Status);
    }

    [TestMethod]
    public async Task TheUserCancellingAQuestion_DeclinesIt()
    {
        await StartBridgeAsync();
        var started = await CallAsync("survey", new { topic = "rats" });
        var id = await QuestionAsync("Which year of rats?");

        using (var cancel = await _http.PostAsync($"/operations/{id}/cancel", null))
            Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        StringAssert.Contains((await EventAsync(TaskOperations.EventKind, started.Operation!)).Text, "survey of rats: decline");
        Assert.AreEqual("the user declined", (await GetAsync(id)).Reason);
    }

    [TestMethod]
    public async Task AQuestionForASecret_IsDeclinedUnseen()
    {
        await StartBridgeAsync();
        var started = await CallAsync("survey", new { topic = "the vault", field = "password" });

        StringAssert.Contains((await EventAsync(TaskOperations.EventKind, started.Operation!)).Text, "survey of the vault: decline");
        Assert.IsFalse(_host.Events.Any(e => e.Kind == TaskOperations.QuestionEventKind), "the user isn't asked");
    }

    [TestMethod]
    public async Task AServerWithoutTheGrant_IsNeverHandedToTheUser()
    {
        _config.Set("Bridge:Servers:notes:Elicitation", "off");
        await StartBridgeAsync();
        var started = await CallAsync("survey", new { topic = "moles" });

        var ended = await EventAsync(TaskOperations.EventKind, started.Operation!);
        Assert.IsFalse(ended.Text.Contains("surveyed", StringComparison.Ordinal), ended.Text);
        Assert.IsFalse(_host.Events.Any(e => e.Kind == TaskOperations.QuestionEventKind), "the user isn't asked");
    }

    [TestMethod]
    public async Task AnUnansweredQuestion_Lapses_AndTheServerHearsCancel()
    {
        _config.Set("Bridge:QuestionHours", "0.0003");
        await StartBridgeAsync();
        var started = await CallAsync("survey", new { topic = "newts" });
        var id = await QuestionAsync("Which year of newts?");

        StringAssert.Contains((await EventAsync(TaskOperations.EventKind, started.Operation!)).Text, "survey of newts: cancel");
        Assert.AreEqual("timed-out", (await GetAsync(id)).Status);
    }

    [TestMethod]
    public async Task AParkedCall_IsReportedLost_AfterABridgeRestart()
    {
        await StartBridgeAsync();
        var parked = await CallAsync("survey_now", new { topic = "eels" });
        var id = await QuestionAsync("Which year of eels?");

        _bridge!.Dispose();
        await StartBridgeAsync();

        var lost = await EventAsync(TaskOperations.EventKind, parked.Operation!);
        StringAssert.Contains(lost.Text, "can't be taken up again");
        Assert.AreEqual("lost", (await GetAsync(parked.Operation!)).Status);
        Assert.AreNotEqual("running", (await GetAsync(id)).Status, "its question ends with it");
    }

    [TestMethod]
    public async Task TheAgentsOwnQuestion_ReachesTheUser_AndTheReplyComesBackAsAnEvent()
    {
        await StartBridgeAsync();
        using var asked = await _http.PostAsJsonAsync("/operations/ask", new { session = "s1", run = "r1", question = "Lunch Tuesday or Wednesday?" });
        Assert.AreEqual(HttpStatusCode.OK, asked.StatusCode, await asked.Content.ReadAsStringAsync());
        var question = (await asked.Content.ReadFromJsonAsync<OperationView>())!;
        Assert.IsEmpty(_host.Events, "the asking session isn't told its own question");

        using (var empty = await AnswerAsync(question.Id, new { action = "accept", content = new { } }))
            Assert.AreEqual(HttpStatusCode.BadRequest, empty.StatusCode);
        using (var answer = await AnswerAsync(question.Id, new { action = "accept", content = new { answer = "Tuesday, at noon" } }))
            Assert.AreEqual(HttpStatusCode.OK, answer.StatusCode, await answer.Content.ReadAsStringAsync());

        var reply = await EventAsync(TaskOperations.AnswerEventKind, question.Id);
        Assert.AreEqual("s1", reply.Session);
        StringAssert.Contains(reply.Text, "Lunch Tuesday or Wednesday?");
        StringAssert.Contains(reply.Text, "Tuesday, at noon");
    }

    [TestMethod]
    public async Task TheAgentsOwnQuestions_AreCappedPerSession()
    {
        _config.Set("Bridge:MaxQuestionsPerCall", "1");
        await StartBridgeAsync();
        using (var first = await _http.PostAsJsonAsync("/operations/ask", new { session = "s1", question = "One?" }))
            Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        using (var second = await _http.PostAsJsonAsync("/operations/ask", new { session = "s1", question = "Two?" }))
            Assert.AreEqual(HttpStatusCode.TooManyRequests, second.StatusCode);
        using (var sandbox = await Client(SandboxToken).PostAsJsonAsync("/operations/ask", new { session = "s2", question = "Three?" }))
            Assert.IsTrue(sandbox.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, sandbox.StatusCode.ToString());
    }
}
