using System.Text;
using System.Text.Json;
using MiniRockBot.Kernel.Mcp;

namespace MiniRockBot.Kernel.Tests;

[TestClass]
public sealed class McpToolsTests
{
    private static readonly JsonElement Schema = JsonDocument.Parse("""{"type":"object","properties":{"to":{"type":"string"}}}""").RootElement.Clone();

    private readonly InMemorySandbox _sandbox = new();
    private readonly FakeBridge _bridge = new();

    [TestMethod]
    public async Task Search_ListsServersAndTools_WithEffectAndSchema()
    {
        _bridge.Search = new McpSearchResult(
            [
                new McpServerInfo("mail", true, "Test mailbox", "1.0", 4, null, "Be brief."),
                new McpServerInfo("github", false, null, null, 0, "the server could not be reached", null),
            ],
            [new McpToolInfo("mail", "send_email", null, "Send an email.", "destructive", Schema)]);

        var text = await McpTools.SearchAsync(_bridge, _sandbox, "send email", null, CancellationToken.None);

        StringAssert.Contains(text, "- mail: connected, 4 tools (Test mailbox 1.0)");
        StringAssert.Contains(text, "- github: not connected (the server could not be reached)");
        StringAssert.Contains(text, "- mail/send_email [destructive] Send an email.");
        StringAssert.Contains(text, "input: {\"type\":\"object\"");
        StringAssert.Contains(text, "Instructions from mail:\nBe brief.".ReplaceLineEndings());
    }

    [TestMethod]
    public async Task Search_LongInstructions_GoToAFile()
    {
        var instructions = new string('x', McpTools.MaxInlineInstructions + 1);
        _bridge.Search = new McpSearchResult([new McpServerInfo("mail", true, null, null, 1, null, instructions)], []);

        var text = await McpTools.SearchAsync(_bridge, _sandbox, "", "mail", CancellationToken.None);

        StringAssert.Contains(text, ".out/mcp-mail-instructions.md");
        Assert.AreEqual(instructions, _sandbox.Files[".out/mcp-mail-instructions.md"]);
        Assert.DoesNotContain(instructions, text);
    }

    [TestMethod]
    public async Task Search_WithNoServers_SaysSo()
    {
        _bridge.Search = new McpSearchResult([], []);

        Assert.AreEqual("The user has no MCP servers configured.",
            await McpTools.SearchAsync(_bridge, _sandbox, "email", null, CancellationToken.None));
    }

    [TestMethod]
    public async Task Call_PassesTheSessionRunAndArguments_AndReturnsTheText()
    {
        _bridge.Call = new McpCallResult(false, null, [new McpContent("text", "Sent message 3.")]);
        var arguments = JsonDocument.Parse("""{"to":"a@example.com"}""").RootElement;

        var text = await McpTools.CallAsync(_bridge, _sandbox, "user-1", "run-1", "mail", "send_email", arguments, CancellationToken.None);

        Assert.AreEqual("Sent message 3.", text);
        Assert.AreEqual(("mail", "send_email", "user-1", "run-1"), (_bridge.LastServer, _bridge.LastTool, _bridge.LastSession, _bridge.LastRun));
        Assert.AreEqual("a@example.com", _bridge.LastArguments!.Value.GetProperty("to").GetString());
    }

    [TestMethod]
    public async Task Call_AnError_SaysSo()
    {
        _bridge.Call = new McpCallResult(true, "timeout", [new McpContent("text", "did not answer")]);

        var text = await McpTools.CallAsync(_bridge, _sandbox, "s", null, "mail", "read_inbox", null, CancellationToken.None);

        Assert.AreEqual("The call failed (timeout).\ndid not answer".ReplaceLineEndings(), text);
    }

    [TestMethod]
    public async Task Call_WaitingForApproval_ReturnsTheBridgesWords_NotAFailure()
    {
        _bridge.Call = new McpCallResult(true, "waiting-for-approval",
            [new McpContent("text", "mail/send_email changes something (destructive), so it waits for the user's approval as apr-1.")]);

        var text = await McpTools.CallAsync(_bridge, _sandbox, "s", "r", "mail", "send_email", null, CancellationToken.None);

        Assert.AreEqual("mail/send_email changes something (destructive), so it waits for the user's approval as apr-1.", text);
    }

    [TestMethod]
    public async Task Call_Binary_IsSavedToTheInbox()    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        var pdf = Encoding.ASCII.GetBytes("%PDF");
        _bridge.Call = new McpCallResult(false, null,
        [
            new McpContent("text", "Here they are."),
            new McpContent("image", MimeType: "image/png", Data: Convert.ToBase64String(png)),
            new McpContent("resource", MimeType: null, Data: Convert.ToBase64String(pdf), Uri: "file:///reports/q3.pdf"),
        ]);

        var text = await McpTools.CallAsync(_bridge, _sandbox, "s", null, "Mail Server", "get files", null, CancellationToken.None);

        var saved = _sandbox.Binaries.Keys.Order().ToList();
        Assert.HasCount(2, saved);
        StringAssert.StartsWith(saved[0], "inbox/mail-server-get-files-");
        StringAssert.EndsWith(saved.Single(p => p.EndsWith(".png")), ".png");
        CollectionAssert.AreEqual(png, _sandbox.Binaries[saved.Single(p => p.EndsWith(".png"))]);
        CollectionAssert.AreEqual(pdf, _sandbox.Binaries[saved.Single(p => p.EndsWith("-2.pdf"))]);
        StringAssert.Contains(text, "[image image/png, 7 bytes, saved to inbox/");
        StringAssert.Contains(text, "[resource file:///reports/q3.pdf, 4 bytes, saved to inbox/");
    }

    [TestMethod]
    public async Task Call_ALongResult_IsCut_AndSavedWhole()
    {
        var big = string.Join('\n', Enumerable.Range(0, 5000).Select(i => $"line {i}"));
        _bridge.Call = new McpCallResult(false, null, [new McpContent("text", big)]);

        var text = await McpTools.CallAsync(_bridge, _sandbox, "s", null, "mail", "read_inbox", null, CancellationToken.None);

        Assert.IsLessThan(McpTools.HeadChars + 200, text.Length);
        StringAssert.StartsWith(text, "line 0");
        var saved = _sandbox.Files.Keys.Single(k => k.StartsWith(".out/mcp-mail-read-inbox-"));
        Assert.AreEqual(big, _sandbox.Files[saved]);
        StringAssert.Contains(text, $"the whole result is in {saved}");
    }

    [TestMethod]
    public void Slug_KeepsFileNamesSafe()
    {
        Assert.AreEqual("mail-server", McpTools.Slug("Mail Server"));
        Assert.AreEqual("etc-passwd", McpTools.Slug("../etc/passwd"));
        Assert.AreEqual("x", McpTools.Slug("///"));
    }

    private sealed class FakeBridge : IMcpBridge
    {
        public McpSearchResult Search { get; set; } = new([], []);

        public McpCallResult Call { get; set; } = new(false, null, []);

        public string? LastServer, LastTool, LastSession, LastRun;

        public JsonElement? LastArguments;

        public Task<McpSearchResult> SearchAsync(string? query, string? server, CancellationToken ct) => Task.FromResult(Search);

        public Task<McpCallResult> CallAsync(string server, string tool, JsonElement? arguments, string session, string? run, CancellationToken ct)
        {
            (LastServer, LastTool, LastSession, LastRun, LastArguments) = (server, tool, session, run, arguments);
            return Task.FromResult(Call);
        }
    }
}
