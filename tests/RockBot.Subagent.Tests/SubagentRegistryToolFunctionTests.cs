using Microsoft.Extensions.AI;
using RockBot.Host;
using RockBot.Tools;

namespace RockBot.Subagent.Tests;

/// <summary>
/// #916: a subagent's registry tools run under <see cref="A2AInlineResultContext"/>, so its
/// <c>invoke_agent</c> waits for the agent's answer. The primary's synthesis turn and workers use
/// the same function class without opting in, and keep the dispatch-and-return behavior.
/// </summary>
[TestClass]
public class SubagentRegistryToolFunctionTests
{
    private static readonly ToolRegistration InvokeAgent = new()
    {
        Name = "invoke_agent", Description = "invoke_agent", Source = "a2a",
    };

    [TestMethod]
    public async Task InlineAgentResults_RunsTheCallUnderTheInlineScope()
    {
        var executor = new RecordingExecutor();
        var function = new SubagentRegistryToolFunction(InvokeAgent, executor, "subagent/t1", inlineAgentResults: true);

        var result = await function.InvokeAsync(new AIFunctionArguments(), CancellationToken.None);

        Assert.IsTrue(executor.InlineDuringCall, "invoke_agent should see the inline-result scope");
        Assert.AreEqual("ok", result?.ToString());
        Assert.IsFalse(A2AInlineResultContext.IsActive, "the scope ends with the call");
    }

    [TestMethod]
    public async Task ByDefault_TheCallIsNotInline()
    {
        var executor = new RecordingExecutor();
        var function = new SubagentRegistryToolFunction(InvokeAgent, executor, "session/s1");

        await function.InvokeAsync(new AIFunctionArguments(), CancellationToken.None);

        Assert.IsFalse(executor.InlineDuringCall, "synthesis turns and workers keep the async dispatch");
    }

    [TestMethod]
    public async Task InlineAgentResults_PassesTheSessionThrough()
    {
        var executor = new RecordingExecutor();
        var function = new SubagentRegistryToolFunction(InvokeAgent, executor, "subagent/t1", inlineAgentResults: true);

        await function.InvokeAsync(new AIFunctionArguments(), CancellationToken.None);

        Assert.AreEqual("subagent/t1", executor.SessionId);
    }

    [TestMethod]
    public async Task SubagentRunner_BuildsItsRegistryToolsToReturnAgentAnswersInline()
    {
        var executor = new RecordingExecutor();
        var registry = new FakeRegistry(
            (InvokeAgent, executor),
            (new ToolRegistration { Name = "register_agent", Description = "x", Source = "a2a" }, executor));

        var tools = SubagentRunner.BuildRegistryTools(registry, "subagent/t1");

        Assert.AreEqual("invoke_agent", tools.Single().Name, "the Subagent profile applies");
        await tools.Single().InvokeAsync(new AIFunctionArguments(), CancellationToken.None);
        Assert.IsTrue(executor.InlineDuringCall, "a subagent's invoke_agent returns its answer inline");
        Assert.AreEqual("subagent/t1", executor.SessionId);
    }

    private sealed class FakeRegistry(params (ToolRegistration Registration, IToolExecutor Executor)[] tools) : IToolRegistry
    {
        public IReadOnlyList<ToolRegistration> GetTools() => tools.Select(t => t.Registration).ToList();
        public IToolExecutor? GetExecutor(string toolName) =>
            tools.FirstOrDefault(t => t.Registration.Name == toolName).Executor;
        public void Register(ToolRegistration registration, IToolExecutor executor) => throw new NotSupportedException();
        public bool Unregister(string toolName) => throw new NotSupportedException();
    }

    private sealed class RecordingExecutor : IToolExecutor
    {
        public bool InlineDuringCall { get; private set; }
        public string? SessionId { get; private set; }

        public async Task<ToolInvokeResponse> ExecuteAsync(ToolInvokeRequest request, CancellationToken ct)
        {
            await Task.Yield();
            InlineDuringCall = A2AInlineResultContext.IsActive;
            SessionId = request.SessionId;
            return new ToolInvokeResponse
            {
                ToolCallId = request.ToolCallId,
                ToolName = request.ToolName,
                Content = "ok",
            };
        }
    }
}
