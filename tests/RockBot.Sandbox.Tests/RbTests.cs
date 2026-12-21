using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RockBot.Sandbox.Tests;

/// <summary><c>rb</c>, the sandbox's MCP client, against a fake bridge. Needs python3.</summary>
[TestClass]
public sealed class RbTests
{
    private const string Token = "rb-token";

    private WebApplication _bridge = null!;
    private string _url = null!;
    private string _workspace = null!;
    private readonly List<(string Path, string? Authorization, JsonObject Body)> _requests = [];

    /// <summary>What the fake bridge answers to <c>/mcp/call</c>.</summary>
    private JsonObject _callReply = new() { ["isError"] = false, ["content"] = new JsonArray() };

    /// <summary>What the fake bridge answers to <c>/decide</c>; null answers 503.</summary>
    private JsonObject? _decideReply;

    [TestInitialize]
    public async Task Init()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "rockbot-rb-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspace);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = ["--urls=http://127.0.0.1:0"] });
        builder.Logging.ClearProviders();
        _bridge = builder.Build();
        _bridge.MapPost("/mcp/{action}", async (string action, HttpContext context) =>
        {
            var body = (await JsonNode.ParseAsync(context.Request.Body))!.AsObject();
            lock (_requests)
                _requests.Add((action, context.Request.Headers.Authorization.ToString(), body));
            return action == "search"
                ? Results.Json(JsonNode.Parse("""
                    {"servers":[{"name":"mail","connected":true,"toolCount":2},{"name":"cal","connected":false,"toolCount":0,"error":"the server could not be reached"}],
                     "tools":[{"server":"mail","name":"read_inbox","effect":"read-only","description":"Read the inbox.","inputSchema":{"type":"object"}}]}
                    """))
                : Results.Json(_callReply);
        });
        _bridge.MapPost("/decide", async (HttpContext context) =>
        {
            var body = (await JsonNode.ParseAsync(context.Request.Body))!.AsObject();
            lock (_requests)
                _requests.Add(("decide", context.Request.Headers.Authorization.ToString(), body));
            return _decideReply is null ? Results.StatusCode(503) : Results.Json(_decideReply);
        });
        _bridge.MapGet("/operations", (HttpContext context) =>
        {
            lock (_requests)
                _requests.Add(($"GET operations{context.Request.QueryString}", context.Request.Headers.Authorization.ToString(), []));
            return Results.Json(JsonNode.Parse("""
                [{"id":"op-1","status":"running","server":"mail","tool":"research","created":"2026-12-12T08:00:00Z"}]
                """));
        });
        _bridge.MapPost("/operations/{id}/cancel", (string id, HttpContext context) =>
        {
            lock (_requests)
                _requests.Add(($"POST {id}/cancel{context.Request.QueryString}", context.Request.Headers.Authorization.ToString(), []));
            return id == "op-1"
                ? Results.Json(JsonNode.Parse("""{"id":"op-1","status":"cancelled","server":"mail","tool":"research"}"""))
                : Results.Problem("There is no operation op-9 in this session.", statusCode: 404);
        });
        await _bridge.StartAsync();
        _url = _bridge.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _bridge.DisposeAsync();
        try { Directory.Delete(_workspace, recursive: true); } catch (IOException) { }
    }

    [TestMethod]
    public async Task Search_PrintsTheServersAndTools()
    {
        var (exit, stdout, _) = await RbAsync(["mcp", "search", "read", "mail", "--server", "mail"]);

        Assert.AreEqual(0, exit);
        StringAssert.Contains(stdout, "server mail: connected, 2 tools");
        StringAssert.Contains(stdout, "server cal: not connected (the server could not be reached)");
        StringAssert.Contains(stdout, "mail read_inbox [read-only] Read the inbox.");
        var sent = _requests.Single();
        Assert.AreEqual("read mail", (string?)sent.Body["query"]);
        Assert.AreEqual("mail", (string?)sent.Body["server"]);
        Assert.AreEqual($"Bearer {Token}", sent.Authorization);
    }

    [TestMethod]
    public async Task Call_SaysWhoCalls_PrintsTheText_AndSavesFilesInTheInbox()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
        _callReply = new JsonObject
        {
            ["isError"] = false,
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = "two messages" },
                new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String(png) }),
        };

        var (exit, stdout, _) = await RbAsync(["mcp", "call", "mail", "get_logo", """{"size":1}"""]);

        Assert.AreEqual(0, exit);
        StringAssert.StartsWith(stdout, "two messages\n");
        var saved = stdout.Split('\n').Single(l => l.StartsWith("saved ", StringComparison.Ordinal))["saved ".Length..];
        StringAssert.StartsWith(saved, "inbox/mail-get-logo-");
        StringAssert.EndsWith(saved, ".png");
        CollectionAssert.AreEqual(png, await File.ReadAllBytesAsync(Path.Combine(_workspace, saved)));
        var body = _requests.Single().Body;
        Assert.AreEqual("mail", (string?)body["server"]);
        Assert.AreEqual("get_logo", (string?)body["tool"]);
        Assert.AreEqual(1, (int)body["arguments"]!["size"]!);
        Assert.AreEqual("s1", (string?)body["session"]);
        Assert.AreEqual("r1", (string?)body["run"]);
    }

    [TestMethod]
    public async Task Read_And_Prompt_SendTheirTargets_AndPrintTheText()
    {
        _callReply = new JsonObject
        {
            ["isError"] = false,
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "bluesky-rocky" }),
        };

        var (read, readOut, _) = await RbAsync(["mcp", "read", "foragent", "foragent://credentials"]);
        var (prompt, promptOut, _) = await RbAsync(["mcp", "prompt", "coder", "review", """{"language":"C#"}"""]);

        Assert.AreEqual((0, 0), (read, prompt));
        StringAssert.Contains(readOut, "bluesky-rocky");
        StringAssert.Contains(promptOut, "bluesky-rocky");
        var sent = _requests.ToList();
        Assert.AreEqual("read", sent[0].Path);
        Assert.AreEqual("foragent://credentials", (string?)sent[0].Body["uri"]);
        Assert.AreEqual("prompt", sent[1].Path);
        Assert.AreEqual("review", (string?)sent[1].Body["name"]);
        Assert.AreEqual("C#", (string?)sent[1].Body["arguments"]!["language"]);
    }

    [TestMethod]
    public async Task Call_StartedInTheBackground_PrintsTheOperation_AndExits5()
    {
        _callReply = new JsonObject
        {
            ["isError"] = false,
            ["operation"] = "op-1",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "mail/research runs in the background as operation op-1." }),
        };

        var (exit, stdout, _) = await RbAsync(["mcp", "call", "mail", "research", """{"topic":"x"}"""]);

        Assert.AreEqual(5, exit);
        StringAssert.Contains(stdout, "operation op-1");
    }

    [TestMethod]
    public async Task Ops_ListsAndCancels_ThisSessionsOperations()
    {
        var (listed, stdout, _) = await RbAsync(["ops", "list"]);
        var (cancelled, cancelOut, _) = await RbAsync(["ops", "cancel", "op-1"]);
        var (missing, _, stderr) = await RbAsync(["ops", "cancel", "op-9"]);

        Assert.AreEqual(0, listed);
        StringAssert.Contains(stdout, "op-1 running mail/research");
        Assert.AreEqual(0, cancelled);
        StringAssert.Contains(cancelOut, "op-1 (mail/research) is cancelled.");
        Assert.AreEqual(1, missing);
        StringAssert.Contains(stderr, "There is no operation op-9 in this session.");
        CollectionAssert.AreEqual(
            new[] { "GET operations?session=s1&all=false", "POST op-1/cancel?session=s1", "POST op-9/cancel?session=s1" },
            _requests.Select(r => r.Path).ToArray());
    }

    [TestMethod]
    public async Task Call_ReadsTheArgumentsFromStdin()
    {
        var (exit, _, _) = await RbAsync(["mcp", "call", "mail", "read_inbox", "-"], stdin: """{"limit": 5}""");

        Assert.AreEqual(0, exit);
        Assert.AreEqual(5, (int)_requests.Single().Body["arguments"]!["limit"]!);
    }

    [TestMethod]
    [DataRow("tool-error", 1)]
    [DataRow("waiting-for-approval", 3)]
    public async Task AFailedCall_ExitsWithItsCode(string error, int expected)
    {
        _callReply = new JsonObject
        {
            ["isError"] = true,
            ["error"] = error,
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "what happened" }),
        };

        var (exit, stdout, _) = await RbAsync(["mcp", "call", "mail", "send_email"]);

        Assert.AreEqual(expected, exit);
        StringAssert.Contains(stdout, "what happened");
    }

    [TestMethod]
    [DataRow("not json")]
    [DataRow("[1,2]")]
    public async Task ArgumentsThatAreNotAnObject_AreRefusedBeforeTheBridge(string arguments)
    {
        var (exit, _, stderr) = await RbAsync(["mcp", "call", "mail", "read_inbox", arguments]);

        Assert.AreEqual(2, exit);
        StringAssert.Contains(stderr, "rb:");
        Assert.IsEmpty(_requests);
    }

    [TestMethod]
    public async Task AnAnswerRbDoesNotUnderstand_Exits4_WithoutATraceback()
    {
        await _bridge.StopAsync();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [$"--urls={_url}"] });
        builder.Logging.ClearProviders();
        await using var proxy = builder.Build();
        proxy.MapPost("/mcp/{action}", () => Results.Content("<html>gateway</html>", "text/html"));
        await proxy.StartAsync();

        var (exit, _, stderr) = await RbAsync(["mcp", "search", "mail"]);

        Assert.AreEqual(4, exit);
        StringAssert.Contains(stderr, "not understood");
        Assert.DoesNotContain("Traceback", stderr);
    }

    [TestMethod]
    public async Task ABridgeThatIsDown_Exits4()
    {
        await _bridge.StopAsync();

        var (exit, _, stderr) = await RbAsync(["mcp", "search", "mail"]);

        Assert.AreEqual(4, exit);
        StringAssert.Contains(stderr, "could not be reached");
    }

    [TestMethod]
    public async Task Decide_SendsTheQuestionLabelsAndState_AndPrintsTheAnswer()
    {
        _decideReply = new JsonObject { ["label"] = "yes", ["confidence"] = 0.97 };

        var (exit, stdout, _) = await RbAsync(["decide", "Does a person need a reply?", "yes", "no"], "From: Ana\nCan we meet?");

        Assert.AreEqual(0, exit);
        Assert.AreEqual("yes 0.97\n", stdout);
        var body = _requests.Single().Body;
        Assert.AreEqual("Does a person need a reply?", (string?)body["question"]);
        CollectionAssert.AreEqual(new[] { "yes", "no" }, body["labels"]!.AsArray().Select(l => (string?)l).ToArray());
        Assert.AreEqual("From: Ana\nCan we meet?", (string?)body["state"]);
        Assert.AreEqual("s1", (string?)body["session"]);
        Assert.AreEqual("r1", (string?)body["run"]);
    }

    [TestMethod]
    public async Task Decide_ExitsTen_OnlyOnASureSecondLabel()
    {
        _decideReply = new JsonObject { ["label"] = "no", ["confidence"] = 0.95 };
        var (sure, _, _) = await RbAsync(["decide", "Anything new?", "yes", "no"], "nothing");
        _decideReply = new JsonObject { ["label"] = "no", ["confidence"] = 0.8 };
        var (unsureNo, _, _) = await RbAsync(["decide", "Anything new?", "yes", "no"], "nothing");
        var (lowerBar, _, _) = await RbAsync(["decide", "Anything new?", "yes", "no", "--min-confidence", "0.7"], "nothing");
        _decideReply = new JsonObject { ["label"] = "billing", ["confidence"] = 0.99 };
        var (choice, choiceOut, _) = await RbAsync(["decide", "Which team?", "support", "billing", "sales"], "invoice 42");

        Assert.AreEqual((10, 0, 10, 0), (sure, unsureNo, lowerBar, choice));
        Assert.AreEqual("billing 0.99\n", choiceOut);
    }

    [TestMethod]
    public async Task Decide_IsUnsureNotFailing_WhenTheModelOrTheBridgeCantAnswer()
    {
        _decideReply = new JsonObject { ["label"] = null, ["confidence"] = 0, ["reason"] = "no decision model is configured" };
        var (noModel, noModelOut, noModelErr) = await RbAsync(["decide", "Anything new?", "yes", "no"], "x");
        _decideReply = null;
        var (noBridge, noBridgeOut, _) = await RbAsync(["decide", "Anything new?", "yes", "no", "--json"], "x");

        Assert.AreEqual((0, 0), (noModel, noBridge));
        Assert.AreEqual("unsure 0\n", noModelOut);
        StringAssert.Contains(noModelErr, "no decision model is configured");
        Assert.AreEqual(0d, (double)JsonNode.Parse(noBridgeOut)!["confidence"]!);
    }

    [TestMethod]
    public async Task Decide_RefusesBadUsage_WithoutAskingTheBridge()
    {
        var (oneLabel, _, _) = await RbAsync(["decide", "Anything new?", "yes"]);
        var (twice, _, _) = await RbAsync(["decide", "Anything new?", "yes", "yes"]);
        var (reserved, _, _) = await RbAsync(["decide", "Anything new?", "yes", "unsure"]);
        var (badBar, _, _) = await RbAsync(["decide", "Anything new?", "yes", "no", "--min-confidence", "high"]);

        Assert.AreEqual((2, 2, 2, 2), (oneLabel, twice, reserved, badBar));
        Assert.AreEqual(0, _requests.Count);
    }

    private async Task<(int Exit, string Stdout, string Stderr)> RbAsync(string[] args, string? stdin = null)
    {
        var start = new ProcessStartInfo("python3")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(RbPath());
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        start.Environment["ROCKBOT_BRIDGE_URL"] = _url;
        start.Environment["ROCKBOT_BRIDGE_TOKEN"] = Token;
        start.Environment["ROCKBOT_SESSION"] = "s1";
        start.Environment["ROCKBOT_RUN"] = "r1";
        start.Environment["ROCKBOT_WORKSPACE"] = _workspace;
        start.Environment["PYTHONIOENCODING"] = "utf-8";

        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Inconclusive("rb's tests need python3.");
            throw;
        }
        using (process)
        {
            await process.StandardInput.WriteAsync(stdin ?? "");
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            return (process.ExitCode, (await stdout).ReplaceLineEndings("\n"), await stderr);
        }
    }

    private static string RbPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "RockBot.Sandbox", "rb", "rb");
            if (File.Exists(candidate))
                return candidate;
        }
        throw new FileNotFoundException("src/RockBot.Sandbox/rb/rb not found above the test directory.");
    }
}
