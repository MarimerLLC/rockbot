using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace RockBot.Host.Tests;

/// <summary>#921: <c>task_create</c> / <c>task_update</c> are hidden aliases of the plan tools for one release.</summary>
[TestClass]
public class PlanToolAliasesTests
{
    private static ChatOptions WithPlanTools(params AITool[] more) => new()
    {
        Tools = [.. new AgentPlanTools(new AgentPlan(), NullLogger.Instance).Tools, .. more],
    };

    [TestMethod]
    [DataRow("task_create", "plan_set")]
    [DataRow("task_update", "plan_update")]
    [DataRow("TASK_UPDATE", "plan_update")]
    [DataRow("plan_set", "plan_set")]
    [DataRow("search_memory", "search_memory")]
    public void Resolve_MapsOnlyTheOldNames(string called, string expected) =>
        Assert.AreEqual(expected, PlanToolAliases.Resolve(called, WithPlanTools(), NullLogger.Instance));

    [TestMethod]
    public void Resolve_LeavesAToolOfThatNameAlone()
    {
        // A tool the run really holds under the old name (an MCP server's own) keeps its calls.
        var own = AIFunctionFactory.Create(() => "created", "task_create");
        Assert.AreEqual("task_create", PlanToolAliases.Resolve("task_create", WithPlanTools(own), NullLogger.Instance));
    }

    [TestMethod]
    public void Resolve_WithoutThePlanTools_LeavesTheName()
    {
        // A worker run has no plan tools: the call stays unknown rather than pointing at a missing tool.
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create(() => "x", "search_memory")] };
        Assert.AreEqual("task_create", PlanToolAliases.Resolve("task_create", options, NullLogger.Instance));
    }

    [TestMethod]
    public void RewriteCalls_RenamesTheCall_KeepingItsIdAndArguments()
    {
        var args = new Dictionary<string, object?> { ["id"] = 2, ["status"] = "completed" };
        var message = new ChatMessage(ChatRole.Assistant,
        [
            new TextContent("Checking it off."),
            new FunctionCallContent("call-7", "task_update", args),
            new FunctionCallContent("call-8", "search_memory"),
        ]);

        List<ChatMessage> messages = [message];
        PlanToolAliases.RewriteCalls(messages, WithPlanTools(), NullLogger.Instance);

        var calls = messages[0].Contents.OfType<FunctionCallContent>().ToList();
        Assert.AreEqual("plan_update", calls[0].Name);
        Assert.AreEqual("call-7", calls[0].CallId);
        Assert.AreSame(args, calls[0].Arguments);
        Assert.AreEqual("search_memory", calls[1].Name);
        Assert.IsInstanceOfType<TextContent>(messages[0].Contents[0]);
        Assert.AreEqual("task_update", message.Contents.OfType<FunctionCallContent>().First().Name,
            "the inner client's message is copied, not changed");
    }

    [TestMethod]
    public void RewriteCalls_RenamesAStreamedCall_InACopyOfTheUpdate()
    {
        var update = new ChatResponseUpdate(ChatRole.Assistant,
            [new FunctionCallContent("call-9", "task_create", new Dictionary<string, object?> { ["items"] = new[] { "a" } })]);

        var rewritten = PlanToolAliases.RewriteCalls(update, WithPlanTools(), NullLogger.Instance);

        var call = rewritten.Contents.OfType<FunctionCallContent>().Single();
        Assert.AreEqual("plan_set", call.Name);
        Assert.AreEqual("call-9", call.CallId);
        Assert.AreEqual("task_create", update.Contents.OfType<FunctionCallContent>().Single().Name);

        var plain = new ChatResponseUpdate(ChatRole.Assistant, "text");
        Assert.AreSame(plain, PlanToolAliases.RewriteCalls(plain, WithPlanTools(), NullLogger.Instance));
    }
}
