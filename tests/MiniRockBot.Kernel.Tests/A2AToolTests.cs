using System.Text.Json;
using Microsoft.Extensions.AI;
using MiniRockBot.Kernel.Mcp;
using MiniRockBot.Kernel.Store;

namespace MiniRockBot.Kernel.Tests;

[TestClass]
public sealed class A2AToolTests
{
    private readonly FakeAgents _agents = new();
    private readonly InMemorySandbox _sandbox = new();

    private static AIFunctionArguments Arguments(string? agent = null, string? message = null, string? operation = null) => new(new Dictionary<string, object?>
    {
        ["agent"] = agent,
        ["message"] = message,
        ["operation"] = operation,
    })
    {
        Context = new Dictionary<object, object?>
        {
            [ToolSet.SessionKey] = new SessionInfo("s1", SessionKinds.User, null, "test", DateTimeOffset.UtcNow),
            [ToolSet.RunKey] = "r1",
        },
    };

    [TestMethod]
    public async Task WithoutAnAgent_ItListsTheAgents_WithTheirSkillsAndProblems()
    {
        _agents.List =
        [
            new A2AAgentInfo("helper", "writes", "Answers questions.", [new A2ASkillInfo("research", "Researches a topic.")], null),
            new A2AAgentInfo("gone", "writes", null, [], "its card could not be read (refused)"),
        ];

        var text = (await A2ATool.Create(_agents, _agents, _sandbox).InvokeAsync(Arguments()))?.ToString();

        StringAssert.Contains(text, "- helper [writes]: Answers questions.");
        StringAssert.Contains(text, "skills: research (Researches a topic.)");
        StringAssert.Contains(text, "- gone: not available (its card could not be read (refused))");
    }

    [TestMethod]
    public async Task AMessage_GoesThroughTheBridgeAsSend_ForThisSessionAndRun()
    {
        _agents.Call = new McpCallResult(false, null, [new McpContent("text", "The answer is 42.")]);

        var text = (await A2ATool.Create(_agents, _agents, _sandbox).InvokeAsync(Arguments("helper", "six times seven?")))?.ToString();

        Assert.AreEqual("The answer is 42.", text);
        Assert.AreEqual(("helper", "send", "s1", "r1"), (_agents.LastServer, _agents.LastTool, _agents.LastSession, _agents.LastRun));
        Assert.AreEqual("six times seven?", _agents.LastArguments!.Value.GetProperty("message").GetString());
    }

    [TestMethod]
    public async Task AnAnswer_NamesTheOperation_ItContinues()
    {
        _agents.Call = new McpCallResult(false, null, [new McpContent("text", "Sent to helper for operation op-1.")]);

        await A2ATool.Create(_agents, _agents, _sandbox).InvokeAsync(Arguments("helper", "emea", "op-1"));

        Assert.AreEqual("emea", _agents.LastArguments!.Value.GetProperty("message").GetString());
        Assert.AreEqual("op-1", _agents.LastArguments!.Value.GetProperty("operation").GetString());
    }

    [TestMethod]
    public async Task ANewMessage_NamesNoOperation()
    {
        await A2ATool.Create(_agents, _agents, _sandbox).InvokeAsync(Arguments("helper", "hello"));

        Assert.IsFalse(_agents.LastArguments!.Value.TryGetProperty("operation", out _));
    }

    [TestMethod]
    public async Task AnAgentWithoutAMessage_SendsNothing()
    {
        var text = (await A2ATool.Create(_agents, _agents, _sandbox).InvokeAsync(Arguments("helper")))?.ToString();

        StringAssert.Contains(text, "Nothing sent");
        Assert.IsNull(_agents.LastServer);
    }

    private sealed class FakeAgents : IA2AAgents, IMcpBridge
    {
        public IReadOnlyList<A2AAgentInfo> List { get; set; } = [];

        public McpCallResult Call { get; set; } = new(false, null, []);

        public string? LastServer, LastTool, LastSession, LastRun;

        public JsonElement? LastArguments;

        public Task<IReadOnlyList<A2AAgentInfo>> AgentsAsync(CancellationToken ct) => Task.FromResult(List);

        public Task<McpSearchResult> SearchAsync(string? query, string? server, CancellationToken ct) => Task.FromResult(new McpSearchResult([], []));

        public Task<McpCallResult> CallAsync(string server, string tool, JsonElement? arguments, string session, string? run, CancellationToken ct)
        {
            (LastServer, LastTool, LastSession, LastRun, LastArguments) = (server, tool, session, run, arguments);
            return Task.FromResult(Call);
        }

        public Task<McpCallResult> ReadAsync(string server, string? uri, CancellationToken ct) => Task.FromResult(Call);

        public Task<McpCallResult> PromptAsync(string server, string? name, JsonElement? arguments, CancellationToken ct) => Task.FromResult(Call);
    }
}
