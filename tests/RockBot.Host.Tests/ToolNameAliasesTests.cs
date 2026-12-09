using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace RockBot.Host.Tests;

/// <summary>
/// Renamed tools keep their old names as hidden aliases for one release: the scheduled-task tools
/// for the schedule tools (#922). The plan tools' old names (<c>task_create</c> / <c>task_update</c>,
/// #921) were dropped in #931.
/// </summary>
[TestClass]
public class ToolNameAliasesTests
{
    private static readonly string[] ScheduleTools =
    [
        "create_schedule", "cancel_schedule", "list_schedules", "set_schedule_gate", "set_schedule_skills",
        "set_schedule_time_zone", "edit_schedule_directive", "update_schedule_directive",
    ];

    private static ChatOptions WithPlanTools(params AITool[] more) => new()
    {
        Tools = [.. new AgentPlanTools(new AgentPlan(), NullLogger.Instance).Tools, .. more],
    };

    private static ChatOptions WithScheduleTools(params AITool[] more) => new()
    {
        Tools = [.. ScheduleTools.Select(n => AIFunctionFactory.Create(() => n, n)), .. more],
    };

    [TestMethod]
    [DataRow("task_create")]
    [DataRow("task_update")]
    [DataRow("plan_set")]
    [DataRow("search_memory")]
    public void Resolve_NoLongerMapsTheOldPlanNames(string called) =>
        Assert.AreEqual(called, ToolNameAliases.Resolve(called, WithPlanTools(), NullLogger.Instance));

    [TestMethod]
    [DataRow("schedule_task", "create_schedule")]
    [DataRow("cancel_scheduled_task", "cancel_schedule")]
    [DataRow("list_scheduled_tasks", "list_schedules")]
    [DataRow("set_task_gate", "set_schedule_gate")]
    [DataRow("set_task_skills", "set_schedule_skills")]
    [DataRow("set_task_time_zone", "set_schedule_time_zone")]
    [DataRow("edit_task_directive", "edit_schedule_directive")]
    [DataRow("update_task_directive", "update_schedule_directive")]
    [DataRow("Schedule_Task", "create_schedule")]
    [DataRow("create_schedule", "create_schedule")]
    public void Resolve_MapsTheOldScheduleNames(string called, string expected) =>
        Assert.AreEqual(expected, ToolNameAliases.Resolve(called, WithScheduleTools(), NullLogger.Instance));

    [TestMethod]
    public void OldNames_ListTheAliasesOfANewName()
    {
        CollectionAssert.AreEqual(new[] { "schedule_task" }, ToolNameAliases.OldNames("create_schedule").ToArray());
        Assert.AreEqual(0, ToolNameAliases.OldNames("plan_update").Count);
        Assert.IsNull(ToolNameAliases.NewName("task_create"));
        Assert.AreEqual(0, ToolNameAliases.OldNames("search_memory").Count);
        Assert.AreEqual("create_schedule", ToolNameAliases.NewName("SCHEDULE_TASK"));
        Assert.IsNull(ToolNameAliases.NewName("create_schedule"));
    }

    [TestMethod]
    public void Resolve_LeavesAToolOfThatNameAlone()
    {
        // A tool the run really holds under the old name (an MCP server's own) keeps its calls.
        var ownSchedule = AIFunctionFactory.Create(() => "scheduled", "schedule_task");
        Assert.AreEqual("schedule_task", ToolNameAliases.Resolve("schedule_task", WithScheduleTools(ownSchedule), NullLogger.Instance));
    }

    [TestMethod]
    public void Resolve_WithoutTheNewTool_LeavesTheName()
    {
        // A worker run has no schedule tools: the call stays unknown rather than pointing at a missing tool.
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create(() => "x", "search_memory")] };
        Assert.AreEqual("schedule_task", ToolNameAliases.Resolve("schedule_task", options, NullLogger.Instance));
    }

    [TestMethod]
    public void Resolve_LoadsTheDeferredFamilyOfTheNewName()
    {
        // The scheduling tools are deferred (#670): a call by an old name loads the family, as a
        // call by the new name would, and then runs the new tool.
        var loader = AIFunctionFactory.Create((string name) => "guide", DeferredToolFamilies.LoaderToolName);
        var options = WithScheduleTools(loader, AIFunctionFactory.Create(() => "x", "search_memory"));

        using var _ = DeferredToolContext.Set(new DeferredToolActivations(), "session-1");
        DeferredToolContext.Partition(options);
        Assert.IsFalse(options.Tools!.Any(t => t.Name == "create_schedule"), "held back until asked for");

        Assert.AreEqual("create_schedule", ToolNameAliases.Resolve("schedule_task", options, NullLogger.Instance));
        Assert.IsTrue(options.Tools!.Any(t => t.Name == "create_schedule"), "the scheduling family is loaded");
    }

    [TestMethod]
    public void RewriteCalls_RenamesTheCall_KeepingItsIdAndArguments()
    {
        var args = new Dictionary<string, object?> { ["name"] = "brief" };
        var message = new ChatMessage(ChatRole.Assistant,
        [
            new TextContent("Cancelling it."),
            new FunctionCallContent("call-7", "cancel_scheduled_task", args),
            new FunctionCallContent("call-8", "search_memory"),
        ]);

        List<ChatMessage> messages = [message];
        ToolNameAliases.RewriteCalls(messages, WithScheduleTools(), NullLogger.Instance);

        var calls = messages[0].Contents.OfType<FunctionCallContent>().ToList();
        Assert.AreEqual("cancel_schedule", calls[0].Name);
        Assert.AreEqual("call-7", calls[0].CallId);
        Assert.AreSame(args, calls[0].Arguments);
        Assert.AreEqual("search_memory", calls[1].Name);
        Assert.IsInstanceOfType<TextContent>(messages[0].Contents[0]);
        Assert.AreEqual("cancel_scheduled_task", message.Contents.OfType<FunctionCallContent>().First().Name,
            "the inner client's message is copied, not changed");
    }

    [TestMethod]
    public void RewriteCalls_RenamesAScheduleCall_KeepingItsIdAndArguments()
    {
        var args = new Dictionary<string, object?> { ["name"] = "brief", ["cron"] = "0 8 * * *", ["description"] = "Brief me." };
        List<ChatMessage> messages = [new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-3", "schedule_task", args)])];

        ToolNameAliases.RewriteCalls(messages, WithScheduleTools(), NullLogger.Instance);

        var call = messages[0].Contents.OfType<FunctionCallContent>().Single();
        Assert.AreEqual("create_schedule", call.Name);
        Assert.AreEqual("call-3", call.CallId);
        Assert.AreSame(args, call.Arguments);
    }

    [TestMethod]
    public void RewriteCalls_RenamesAStreamedCall_InACopyOfTheUpdate()
    {
        var update = new ChatResponseUpdate(ChatRole.Assistant,
            [new FunctionCallContent("call-9", "list_scheduled_tasks", new Dictionary<string, object?>())]);

        var rewritten = ToolNameAliases.RewriteCalls(update, WithScheduleTools(), NullLogger.Instance);

        var call = rewritten.Contents.OfType<FunctionCallContent>().Single();
        Assert.AreEqual("list_schedules", call.Name);
        Assert.AreEqual("call-9", call.CallId);
        Assert.AreEqual("list_scheduled_tasks", update.Contents.OfType<FunctionCallContent>().Single().Name);

        var plain = new ChatResponseUpdate(ChatRole.Assistant, "text");
        Assert.AreSame(plain, ToolNameAliases.RewriteCalls(plain, WithScheduleTools(), NullLogger.Instance));
    }
}
