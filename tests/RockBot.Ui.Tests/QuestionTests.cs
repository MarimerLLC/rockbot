using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>
/// Questions, operations and MCP sign-in in the UI (UI.4b): HostClient's way to the Host's
/// operation and sign-in endpoints against a fake Host (the ApprovalTests pattern), and the pure
/// helpers behind the cards — the wording and behaviour all as the plain client
/// (src/RockBot.Host/ui/app.js at 3d02433, since retired) has them.
/// </summary>
[TestClass]
public sealed class QuestionTests
{
    private const string Token = "ui-question-test-token";

    // The Host answers exactly what the bridge sends: the operations as camelCase OperationViews.
    // The running list holds what runs; "Show finished" adds the newest ended ones.
    private const string RunningOperationsJson = """
        [
          {"id":"op_1","kind":"question","status":"running","server":"github","tool":"create_issue","arguments":{"message":"Which repo?","requestedSchema":{"type":"object","properties":{"repo":{"type":"string","description":"The repository"},"tags":{"type":"array","items":{"enum":["bug","feature"]}}},"required":["repo"]}},"session":"main","caller":"host","created":"2026-12-20T15:04:05Z","deadline":"2026-12-20T16:04:05Z","ended":null,"reason":null},
          {"id":"op_2","kind":"question","status":"running","server":"","tool":"ask_user","arguments":{"message":"Say hello?","requestedSchema":{"type":"object","properties":{"answer":{"type":"string","description":"Your answer"}},"required":["answer"]}},"session":"main","caller":"host","created":"2026-12-20T15:04:06Z","deadline":"2026-12-20T16:04:06Z","ended":null,"reason":null},
          {"id":"op_3","kind":"watch","status":"running","server":"github","tool":"subscribe","arguments":{},"session":null,"caller":"host","created":"2026-12-20T15:04:07Z","deadline":"2026-12-21T15:04:07Z","ended":null,"reason":null}
        ]
        """;

    private const string AllOperationsJson = """
        [
          {"id":"op_4","kind":"mcp-task","status":"completed","server":"github","tool":"create_issue","arguments":{},"session":"main","caller":"host","created":"2026-12-20T14:00:00Z","deadline":"2026-12-20T15:00:00Z","ended":"2026-12-20T14:05:00Z","reason":null}
        ]
        """;

    private const string AnswerJson = """
        {"id":"op_1","kind":"question","status":"completed","server":"github","tool":"create_issue","arguments":{},"session":"main","caller":"host","created":"2026-12-20T15:04:05Z","deadline":"2026-12-20T16:04:05Z","ended":"2026-12-20T15:05:00Z","reason":"answered"}
        """;

    private const string SignInJson = """
        [
          {"name":"github","state":"sign-in-required","connected":false,"message":null},
          {"name":"gitlab","state":"signed-in","connected":true,"message":null},
          {"name":"gitea","state":"sign-in-required","connected":false,"message":"the token expired"}
        ]
        """;

    private const string SignInStartJson = """
        {"server":"github","signInId":"si_1","authorizationUrl":"https://github.com/login/oauth/authorize?state=x","expiresAt":"2026-12-20T15:34:05Z","error":null}
        """;

    private WebApplication _host = null!;
    private string _hostUrl = "";
    private WebApplicationFactory<Program> _ui = null!;
    private readonly ConcurrentQueue<string?> _operationQueries = new();
    private readonly ConcurrentQueue<string> _cancelPaths = new();
    private readonly ConcurrentQueue<string> _cancelBodies = new();
    private readonly ConcurrentQueue<string> _answerPaths = new();
    private readonly ConcurrentQueue<string> _answerBodies = new();
    private readonly ConcurrentQueue<string> _signInPaths = new();
    private readonly ConcurrentQueue<string> _signOutPaths = new();
    private volatile string? _answerJson;       // null: the default answer above
    private volatile string? _signInStartJson;  // null: the default start above
    private volatile int _refuseStatus;         // 0: answers as usual; else this status with _refuseBody
    private volatile string? _refuseBody;

    [TestInitialize]
    public async Task Init()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _host = builder.Build();
        _host.MapGet("/operations", async (HttpContext context) =>
        {
            var query = context.Request.QueryString.Value;
            _operationQueries.Enqueue(query);
            var all = query is { Length: > 0 } text && text.Contains("all=true", StringComparison.Ordinal);
            return await AnswerAsync(all ? AllOperationsJson : RunningOperationsJson, context);
        });
        _host.MapPost("/operations/{id}/cancel", async (string id, HttpContext context) =>
        {
            _cancelPaths.Enqueue(id);
            _cancelBodies.Enqueue(await new StreamReader(context.Request.Body).ReadToEndAsync());
            return await AnswerAsync("{}", context);
        });
        _host.MapPost("/operations/{id}/answer", async (string id, HttpContext context) =>
        {
            _answerPaths.Enqueue(id);
            _answerBodies.Enqueue(await new StreamReader(context.Request.Body).ReadToEndAsync());
            return await AnswerAsync(_answerJson ?? AnswerJson, context);
        });
        _host.MapGet("/mcp/signin", () => Results.Content(SignInJson, "application/json"));
        _host.MapPost("/mcp/signin/{server}", async (string server, HttpContext context) =>
        {
            _signInPaths.Enqueue(server);
            return await AnswerAsync(_signInStartJson ?? SignInStartJson, context);
        });
        _host.MapPost("/mcp/signout/{server}", async (string server, HttpContext context) =>
        {
            _signOutPaths.Enqueue(server);
            return await AnswerAsync("{}", context);
        });
        _host.MapGet("/approvals", () => Results.Content("[]", "application/json"));
        _host.MapGet("/agui/threads", () => Results.Json(new
        {
            defaultModel = "strong",
            models = new[] { "strong" },
            threads = new[] { new { id = "main", kind = "user", model = "strong", created = DateTimeOffset.UtcNow, lastActivity = DateTimeOffset.UtcNow, running = false } },
        }));
        _host.MapGet("/agui/threads/{id}/messages", (string id) => id == "main"
            ? Results.Json(new[] { new { seq = 1L, role = "user", text = "Ship UI.4b.", at = DateTimeOffset.UtcNow } })
            : Results.NotFound());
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

    // ── HostClient: the operation endpoints ────────────────────────────

    [TestMethod]
    public async Task ListOperations_RunningAndAll()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        var running = await host.ListOperationsAsync();

        Assert.HasCount(3, running);
        Assert.AreEqual("op_1", running[0].Id);
        Assert.AreEqual("question", running[0].Kind);
        Assert.AreEqual("github", running[0].Server);
        Assert.AreEqual("create_issue", running[0].Tool);
        Assert.AreEqual("Which repo?", running[0].Arguments.GetProperty("message").GetString());
        Assert.AreEqual(new DateTimeOffset(2026, 12, 20, 15, 4, 5, TimeSpan.Zero), running[0].Created);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 20, 16, 4, 5, TimeSpan.Zero), running[0].Deadline);
        Assert.AreEqual("main", running[0].Session);
        Assert.AreEqual("host", running[0].Caller);
        Assert.IsNull(running[0].Ended);
        Assert.IsNull(running[0].Reason);
        Assert.IsNull(running[2].Session, "a watch needn't have a session");
        Assert.IsTrue(_operationQueries.TryDequeue(out var query));
        Assert.IsTrue(string.IsNullOrEmpty(query), $"the running list is asked for without a query (got '{query}')");

        var all = await host.ListOperationsAsync(all: true);
        Assert.HasCount(1, all);
        Assert.AreEqual("completed", all[0].Status);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 20, 14, 5, 0, TimeSpan.Zero), all[0].Ended);
        Assert.IsTrue(_operationQueries.TryDequeue(out var allQuery));
        StringAssert.Contains(allQuery ?? "", "all=true");
        StringAssert.Contains(allQuery ?? "", "limit=50");
    }

    [TestMethod]
    public async Task Cancel_SendsTheEmptyBody()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        await host.CancelOperationAsync("op_3");

        Assert.AreEqual("op_3", _cancelPaths.Single());
        Assert.AreEqual("{}", _cancelBodies.Single(), "the Host ignores the body; app.js sends an empty one");
    }

    [TestMethod]
    public async Task Answer_AcceptSendsTheContent_TheReasonComesBack()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        var content = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["repo"] = JsonSerializer.SerializeToElement("rdl/rockbot"),
            ["tags"] = JsonSerializer.SerializeToElement(new[] { "bug" }),
        };
        var answer = await host.AnswerOperationAsync("op_1", "accept", content);

        Assert.AreEqual("op_1", _answerPaths.Single());
        using var sent = JsonDocument.Parse(_answerBodies.Single());
        Assert.AreEqual("accept", sent.RootElement.GetProperty("action").GetString());
        Assert.AreEqual("rdl/rockbot", sent.RootElement.GetProperty("content").GetProperty("repo").GetString());
        Assert.AreEqual("answered", answer.Reason);
    }

    [TestMethod]
    public async Task Answer_DeclineSendsNoContent()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        _answerJson = """{"id":"op_1","kind":"question","status":"cancelled","server":"github","tool":"create_issue","arguments":{},"session":"main","caller":"host","created":"2026-12-20T15:04:05Z","deadline":"2026-12-20T16:04:05Z","ended":"2026-12-20T15:05:00Z","reason":"the user declined"}""";
        var answer = await host.AnswerOperationAsync("op_1", "decline", null);

        using var sent = JsonDocument.Parse(_answerBodies.Single());
        Assert.AreEqual("decline", sent.RootElement.GetProperty("action").GetString());
        Assert.AreEqual(JsonValueKind.Null, sent.RootElement.GetProperty("content").ValueKind);
        Assert.AreEqual("the user declined", answer.Reason);
    }

    // ── HostClient: the sign-in endpoints ──────────────────────────────

    [TestMethod]
    public async Task SignIn_ListsStartsAndSignsOut()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        var servers = await host.ListSignInServersAsync();

        Assert.HasCount(3, servers);
        Assert.AreEqual("github", servers[0].Name);
        Assert.AreEqual("sign-in-required", servers[0].State);
        Assert.IsFalse(servers[0].Connected);
        Assert.IsNull(servers[0].Message);
        Assert.AreEqual("signed-in", servers[1].State);
        Assert.IsTrue(servers[1].Connected);
        Assert.IsNull(servers[1].Message);
        Assert.AreEqual("the token expired", servers[2].Message, "the last attempt's outcome, when there was one");

        var start = await host.StartSignInAsync("github");
        Assert.AreEqual("github", _signInPaths.Single());
        Assert.AreEqual("https://github.com/login/oauth/authorize?state=x", start.AuthorizationUrl);
        Assert.IsNull(start.Error);

        await host.SignOutAsync("gitlab");
        Assert.AreEqual("gitlab", _signOutPaths.Single());
    }

    [TestMethod]
    public async Task SignInStart_TheBridgeAnswersEvenWhenItRefusesOrThereIsNoLink()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();

        // A refused start comes back as an answer carrying the error, not a failure.
        _signInStartJson = """{"server":"github","signInId":null,"authorizationUrl":null,"expiresAt":null,"error":"There is no MCP server 'github'."}""";
        var refused = await host.StartSignInAsync("github");
        Assert.IsNull(refused.AuthorizationUrl);
        Assert.AreEqual("There is no MCP server 'github'.", refused.Error);

        // The server let the bridge in without a sign-in: no link and no error.
        _signInStartJson = """{"server":"github","signInId":"si_2","authorizationUrl":null,"expiresAt":null,"error":null}""";
        var without = await host.StartSignInAsync("github");
        Assert.IsNull(without.AuthorizationUrl);
        Assert.IsNull(without.Error);
    }

    [TestMethod]
    public async Task Refused_TheHostsErrorTextSurfaces()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();

        // The bridge's refusals come through the Host as problems carrying the reason in "detail".
        _refuseStatus = 409;
        _refuseBody = """{"detail":"op_1 is not waiting any more (completed)."}""";
        var refused = await Assert.ThrowsExactlyAsync<HostRefusedException>(
            () => host.AnswerOperationAsync("op_1", "accept", null));
        Assert.AreEqual("op_1 is not waiting any more (completed).", refused.Message);
        Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode);

        // The cancel's refusal says why in "detail" too.
        _refuseBody = """{"detail":"the operation has ended already."}""";
        refused = await Assert.ThrowsExactlyAsync<HostRefusedException>(() => host.CancelOperationAsync("op_3"));
        Assert.AreEqual("the operation has ended already.", refused.Message);

        // The Host's own refusals say why in "error": a sign-out of a server there is none of.
        _refuseStatus = 400;
        _refuseBody = """{"error":"There is no MCP server 'nope' that uses OAuth sign-in."}""";
        refused = await Assert.ThrowsExactlyAsync<HostRefusedException>(() => host.SignOutAsync("nope"));
        Assert.AreEqual("There is no MCP server 'nope' that uses OAuth sign-in.", refused.Message);
    }

    // ── The page, rendered ─────────────────────────────────────────────

    [TestMethod]
    public async Task ThePage_ShowsTheOpenThreadsQuestions_TheBanner_AndTheHeaderCount()
    {
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, html);

        // The header's button: the badge of every waiting question whatever session asked it,
        // and the accessible count (app.js's refreshCounts).
        StringAssert.Contains(html, "2 questions waiting");

        // The sign-in banner: the server that needs one, plainly; the one whose last attempt
        // didn't finish, with its message; the signed-in one not at all.
        StringAssert.Contains(html, "github needs you to sign in");
        StringAssert.Contains(html, "Its tools are unavailable until you do.");
        StringAssert.Contains(html, "Sign-in to gitea didn&#x27;t finish.");
        StringAssert.Contains(html, "the token expired");
        Assert.AreEqual(-1, html.IndexOf("gitlab needs", StringComparison.Ordinal),
            "the signed-in server is not in the banner");
        // The cards' state goes as expressions, never as literal text (the UI.4a lesson).
        Assert.AreEqual(-1, html.IndexOf("state?.", StringComparison.Ordinal));

        // The open thread's two questions, under its messages: the server's with its note and its
        // required field's label, the agent's own with a textarea for its answer.
        StringAssert.Contains(html, "What follows is the server&#x27;s text:");
        StringAssert.Contains(html, "Which repo?");
        StringAssert.Contains(html, "repo (The repository)");
        StringAssert.Contains(html, "tags (optional)");
        StringAssert.Contains(html, "Say hello?");
        StringAssert.Contains(html, "answer (Your answer)");
        StringAssert.Contains(html, "<textarea");
        StringAssert.Contains(html, "the agent");
        Assert.HasCount(2, System.Text.RegularExpressions.Regex.Matches(html, ">Answer<"),
            "both questions offer Answer");
        Assert.HasCount(2, System.Text.RegularExpressions.Regex.Matches(html, ">Decline<"));
    }

    [TestMethod]
    public async Task TheAnswerButtonSitsInsideTheQuestionForm()
    {
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        // The review's finding: the submit button sat outside the form, so a click never ran
        // SubmitAsync — Answer did nothing. The Answer button submits the question's form: it
        // sits inside it, and so does the busy line the form shows while the answer goes.
        var forms = System.Text.RegularExpressions.Regex.Matches(html, "<form[^>]*mcp-question-form.*?</form>",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.HasCount(2, forms, "the open thread's two questions");
        foreach (System.Text.RegularExpressions.Match form in forms)
        {
            StringAssert.Contains(form.Value, "type=\"submit\"");
            StringAssert.Contains(form.Value, ">Answer<");
            StringAssert.Contains(form.Value, ">Decline<");
        }
    }

    // ── The form model (app.js's questionForm) ─────────────────────────

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    [TestMethod]
    public void FormModel_BuildsTheFieldsAsQuestionFormDoes()
    {
        var model = new QuestionFormModel(Parse("""
            {"message":"Tell me","requestedSchema":{"type":"object","properties":{
              "repo":{"type":"string","description":"The repository"},
              "title":{"type":"string","title":"The title"},
              "plain":{"type":"string"},
              "secret":{"type":"string","format":"password"},
              "level":{"type":"string","enum":["low","high"]},
              "mode":{"oneOf":[{"const":"a"},{"const":"b"}]},
              "tags":{"type":"array","items":{"enum":["bug","feature"]}},
              "count":{"type":"integer"},
              "ratio":{"type":"number"},
              "yes":{"type":"boolean"}},
              "required":["repo","level"]}}
            """));

        Assert.AreEqual("Tell me", model.Message);
        Assert.IsFalse(model.IsUrlMode);
        Assert.HasCount(10, model.Fields);

        // The label: "name (title or description)", else the name; required is the schema's.
        Assert.AreEqual("repo (The repository)", model.Fields[0].Label);
        Assert.IsTrue(model.Fields[0].Required);
        Assert.AreEqual(QuestionFieldKind.Text, model.Fields[0].Kind);
        Assert.AreEqual("title (The title)", model.Fields[1].Label);
        Assert.IsFalse(model.Fields[1].Required);
        Assert.AreEqual("plain", model.Fields[2].Label);
        Assert.IsTrue(model.Fields[3].IsPassword, "format: password");
        Assert.IsFalse(model.Fields[0].IsPassword);

        // The schema's choices are a select; an array of enums is checkboxes.
        Assert.AreEqual(QuestionFieldKind.Choices, model.Fields[4].Kind);
        Assert.IsTrue(model.Fields[4].Required);
        CollectionAssert.AreEqual(new[] { "low", "high" }, model.Fields[4].Options!.ToArray());
        Assert.AreEqual(QuestionFieldKind.Choices, model.Fields[5].Kind);
        CollectionAssert.AreEqual(new[] { "a", "b" }, model.Fields[5].Options!.ToArray());
        Assert.AreEqual(QuestionFieldKind.MultiChoice, model.Fields[6].Kind);
        CollectionAssert.AreEqual(new[] { "bug", "feature" }, model.Fields[6].Options!.ToArray());

        // Numbers and the boolean take their own controls.
        Assert.AreEqual(QuestionFieldKind.Integer, model.Fields[7].Kind);
        Assert.AreEqual(QuestionFieldKind.Number, model.Fields[8].Kind);
        Assert.AreEqual(QuestionFieldKind.Boolean, model.Fields[9].Kind);
    }

    [TestMethod]
    public void FormModel_TheUrlModeIsTheLinkQuestion()
    {
        // app.js: the link card is the mode "url" with a link.
        var model = new QuestionFormModel(Parse("""{"message":"Sign in","mode":"url","url":"https://example.com/start"}"""));
        Assert.IsTrue(model.IsUrlMode);
        Assert.AreEqual("https://example.com/start", model.Url);

        // The mode without a link has nothing to open, and a link without the mode is no link
        // question: both fall to the form.
        Assert.IsFalse(new QuestionFormModel(Parse("""{"mode":"url"}""")).IsUrlMode);
        Assert.IsFalse(new QuestionFormModel(Parse("""{"url":"https://example.com"}""")).IsUrlMode);
        Assert.IsNull(new QuestionFormModel(Parse("""{"mode":"url"}""")).Url);
    }

    [TestMethod]
    public void Content_ReadsTheValuesAsQuestionFormDoes()
    {
        var model = new QuestionFormModel(Parse("""
            {"requestedSchema":{"type":"object","properties":{
              "name":{"type":"string"},
              "note":{"type":"string"},
              "count":{"type":"integer"},
              "ratio":{"type":"number"},
              "yes":{"type":"boolean"},
              "tags":{"type":"array","items":{"enum":["a","b"]}},
              "level":{"type":"string","enum":["x","y"]}},
              "required":["name"]}}
            """));

        // A required field left empty: the error, and nothing sent.
        var (content, error) = model.BuildContent();
        Assert.IsNull(content);
        Assert.AreEqual("name is required.", error);

        model.SetText("name", "rockbot");
        model.SetText("count", "3");
        model.SetText("ratio", "1.5");
        model.SetFlag("yes", true);
        model.SetChosen("tags", "b", true);
        model.SetChosen("tags", "a", true);
        model.SetText("level", "y");

        (content, error) = model.BuildContent();
        Assert.IsNull(error);
        Assert.IsNotNull(content);
        Assert.AreEqual("rockbot", content!["name"].GetString());
        Assert.IsFalse(content.ContainsKey("note"), "an empty optional field is left out");
        Assert.IsTrue(content.ContainsKey("level"), "the chosen option is sent");
        Assert.AreEqual(3, content["count"].GetInt32());
        Assert.AreEqual("3", content["count"].GetRawText(), "a whole number stays whole");
        Assert.AreEqual(1.5, content["ratio"].GetDouble());
        Assert.IsTrue(content["yes"].GetBoolean());
        CollectionAssert.AreEqual(new[] { "a", "b" }, content["tags"].EnumerateArray().Select(v => v.GetString()).ToArray());
        Assert.AreEqual("y", content["level"].GetString());
    }

    [TestMethod]
    public void Content_AnUntouchedCheckboxIsOffAndSent_ASelectedChoiceIsEmptyOptional()
    {
        // app.js reads the checkbox as it stands: an untouched one is off, and sent as false.
        var model = new QuestionFormModel(Parse("""
            {"requestedSchema":{"type":"object","properties":{"yes":{"type":"boolean"}}}}
            """));
        var (content, error) = model.BuildContent();
        Assert.IsNull(error);
        Assert.IsNotNull(content);
        Assert.IsFalse(content!["yes"].GetBoolean());

        // An empty selection is sent as the empty array, as app.js's filter sends it.
        model = new QuestionFormModel(Parse("""
            {"requestedSchema":{"type":"object","properties":{"tags":{"type":"array","items":{"enum":["a"]}}}}}
            """));
        (content, error) = model.BuildContent();
        Assert.IsNull(error);
        Assert.IsNotNull(content);
        Assert.AreEqual(JsonValueKind.Array, content!["tags"].ValueKind);
        Assert.AreEqual(0, content["tags"].EnumerateArray().Count());
    }

    [TestMethod]
    public void Content_NonStringChoicesGoAsTheSchemaWroteThem()
    {
        var model = new QuestionFormModel(Parse("""
            {"requestedSchema":{"type":"object","properties":{
              "level":{"type":"integer","enum":[1,2]},
              "ratio":{"type":"number","enum":[0.5,2.5]},
              "flag":{"type":"boolean","enum":[true,false]},
              "shape":{"oneOf":[{"const":"circle"},{"const":4}]},
              "tags":{"type":"array","items":{"enum":[1,5]}}}}}
            """));

        // The options show app.js's reading of the values as their text…
        Assert.AreEqual("2", model.Fields.First(f => f.Name == "level").Options![1]);

        // …but the answer sends the values themselves: a number or boolean enum (and const) goes
        // as a JSON number or boolean, for single choice and multi choice alike.
        model.SetText("level", "2");
        model.SetText("ratio", "0.5");
        model.SetText("flag", "false");
        model.SetText("shape", "4");
        model.SetChosen("tags", "1", true);
        model.SetChosen("tags", "5", true);

        var (content, error) = model.BuildContent();
        Assert.IsNull(error);
        Assert.IsNotNull(content);

        Assert.AreEqual(JsonValueKind.Number, content!["level"].ValueKind);
        Assert.AreEqual(2, content["level"].GetInt32());
        Assert.AreEqual(JsonValueKind.Number, content["ratio"].ValueKind);
        Assert.AreEqual(0.5, content["ratio"].GetDouble());
        Assert.AreEqual(JsonValueKind.False, content["flag"].ValueKind);
        Assert.IsFalse(content["flag"].GetBoolean());
        Assert.AreEqual(JsonValueKind.Number, content["shape"].ValueKind);
        Assert.AreEqual(4, content["shape"].GetInt32());
        Assert.AreEqual(JsonValueKind.Array, content["tags"].ValueKind);
        CollectionAssert.AreEqual(new[] { JsonValueKind.Number, JsonValueKind.Number },
            content["tags"].EnumerateArray().Select(v => v.ValueKind).ToArray());
        CollectionAssert.AreEqual(new[] { 1, 5 },
            content["tags"].EnumerateArray().Select(v => v.GetInt32()).ToArray());

        // A string enum still sends its strings, as it always did.
        var strings = new QuestionFormModel(Parse("""
            {"requestedSchema":{"type":"object","properties":{"level":{"type":"string","enum":["x","y"]}}}}
            """));
        strings.SetText("level", "y");
        (content, error) = strings.BuildContent();
        Assert.IsNull(error);
        Assert.AreEqual(JsonValueKind.String, content!["level"].ValueKind);
        Assert.AreEqual("y", content["level"].GetString());
    }

    [TestMethod]
    public void Content_ARequiredChoiceLeftEmptyIsStillAnError()
    {
        var model = new QuestionFormModel(Parse("""
            {"requestedSchema":{"type":"object","properties":{"level":{"type":"integer","enum":[1]}},
             "required":["level"]}}
            """));
        var (content, error) = model.BuildContent();
        Assert.IsNull(content);
        Assert.AreEqual("level is required.", error);
    }

    // ── The text helpers (app.js's loadOperations, signIn, signOut) ────

    private static readonly DateTimeOffset Then = new(2026, 12, 20, 15, 4, 5, TimeSpan.Zero);
    private static readonly DateTimeOffset Deadline = new(2026, 12, 20, 16, 4, 5, TimeSpan.Zero);

    private static Operation Op(string id, string kind, string status = "running", string server = "github",
        string tool = "", string? session = "main", DateTimeOffset? deadline = null, string? reason = null) =>
        new(id, kind, status, server, tool, JsonDocument.Parse("{}").RootElement, session, "host", Then,
            deadline, null, reason);

    [TestMethod]
    public void Describe_SaysWhatTheOperationIs()
    {
        Assert.AreEqual("Question from github/create_issue",
            QuestionText.Describe(Op("op_1", "question", server: "github", tool: "create_issue")));
        Assert.AreEqual("Question from the agent",
            QuestionText.Describe(Op("op_2", "question", server: "", tool: "ask_user")));
        Assert.AreEqual("Watch on github subscribe",
            QuestionText.Describe(Op("op_3", "watch", server: "github", tool: "subscribe")));
        Assert.AreEqual("Message to agent peer",
            QuestionText.Describe(Op("op_4", "a2a", server: "peer", tool: "")));
        Assert.AreEqual("github/create_issue",
            QuestionText.Describe(Op("op_5", "mcp-task", server: "github", tool: "create_issue")));

        Assert.AreEqual("Stop watching", QuestionText.CancelLabel(Op("op_3", "watch")));
        Assert.AreEqual("Cancel", QuestionText.CancelLabel(Op("op_5", "mcp-task")));
    }

    [TestMethod]
    public void Meta_SaysTheStatusStartedDeadlineReasonSessionAndId()
    {
        Func<DateTimeOffset, string> when = at => at.ToString("O", CultureInfo.InvariantCulture);

        // Running: the deadline joins; the session and the id close the line.
        Assert.AreEqual("running · started 2026-12-20T15:04:05.0000000+00:00 · deadline 2026-12-20T16:04:05.0000000+00:00 · session main · op_1",
            QuestionText.Meta(Op("op_1", "question", deadline: Deadline), when));

        // Ended: no deadline, the reason joins, and a session-less operation leaves the session
        // out (app.js would print "null" for it).
        var ended = Op("op_2", "question", status: "completed", session: null, reason: "the user declined");
        Assert.AreEqual("completed · started 2026-12-20T15:04:05.0000000+00:00 · the user declined · op_2",
            QuestionText.Meta(ended, when));
    }

    [TestMethod]
    public void IsWebLink_OnlyHttpAndHttpsLinks()
    {
        // app.js's /^https?:\/\//i test: anything else is shown as text, never as a link.
        Assert.IsTrue(QuestionText.IsWebLink("https://example.com"));
        Assert.IsTrue(QuestionText.IsWebLink("http://example.com"));
        Assert.IsTrue(QuestionText.IsWebLink("HTTPS://EXAMPLE.COM"), "the test is case-insensitive");
        Assert.IsFalse(QuestionText.IsWebLink("javascript:alert(1)"));
        Assert.IsFalse(QuestionText.IsWebLink("ftp://example.com"));
        Assert.IsFalse(QuestionText.IsWebLink("example.com"));
        Assert.IsFalse(QuestionText.IsWebLink(""));
        Assert.IsFalse(QuestionText.IsWebLink(null));
    }

    [TestMethod]
    public void SignInTexts_AreThePlainClients()
    {
        Assert.AreEqual("sign-in-required",
            QuestionText.SignInStateLine(new McpSignInServer("github", "sign-in-required", false, null)));
        Assert.AreEqual("signed-in, connected",
            QuestionText.SignInStateLine(new McpSignInServer("gitlab", "signed-in", true, null)));
        Assert.AreEqual("pending — the token expired",
            QuestionText.SignInStateLine(new McpSignInServer("github", "pending", false, "the token expired")));

        Assert.AreEqual("Delete the bridge's tokens for github? You'll have to sign in again to use it.",
            QuestionText.SignOutConfirm("github"));

        // The banner names the servers that need a sign-in or are being signed in to; a
        // signed-in server needs nothing.
        var servers = new[]
        {
            new McpSignInServer("github", "sign-in-required", false, null),
            new McpSignInServer("gitlab", "signed-in", true, null),
            new McpSignInServer("gitea", "pending", false, null),
        };
        CollectionAssert.AreEqual(new[] { "github", "gitea" },
            QuestionText.NeedingSignIn(servers).Select(s => s.Name).ToArray());
    }
}
