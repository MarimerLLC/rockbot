using AGUI.Abstractions;
using RockBot.UserProxy.AgUi;

namespace RockBot.UserProxy.AgUi.Tests;

/// <summary>
/// A wisp's steps over AG-UI (#933): each step's call is started once, its re-reported item count
/// is progress text, and its plan is kept under its own key.
/// </summary>
[TestClass]
public sealed class WispProgressMappingTests
{
    private static AgentReply Reply(string content, ToolCallInfo call) => new()
    {
        Content = content,
        SessionId = "agui-session",
        AgentName = "wisp-0123456789a",
        IsFinal = false,
        ToolCall = call,
        Source = ReplySource.Wisp("wisp-0123456789a"),
    };

    private static readonly ToolCallInfo Fetch = new()
    {
        ToolCallId = "wisp-0123456789a:fetch", ToolCallName = "fetch", Phase = ToolCallPhase.Started, ArgsSummary = "web_browse",
    };

    [TestMethod]
    public void AStepsRepeatedStart_IsProgressText_NotASecondToolCallStart()
    {
        var mapper = new TurnEventMapper("agui-session", "run-1");

        var first = mapper.Progress(Reply("fetch: web_browse", Fetch), "notify-progress-wisp-0123456789a");
        var again = mapper.Progress(Reply("fetch: item 12 of 40 · 1 failed", Fetch), "notify-progress-wisp-0123456789a");
        var done = mapper.Progress(Reply("fetch finished", Fetch with { Phase = ToolCallPhase.Finished, Result = "item 40 of 40 · 1 failed" }),
            "notify-progress-wisp-0123456789a");
        var restarted = mapper.Progress(Reply("fetch: web_browse", Fetch), "notify-progress-wisp-0123456789a");

        Assert.IsInstanceOfType<ToolCallStartEvent>(first[0]);
        var snapshot = (ActivitySnapshotEvent)again.Single();
        StringAssert.Contains(snapshot.Content.GetProperty("text").GetString(), "item 12 of 40");
        Assert.IsInstanceOfType<ToolCallResultEvent>(done.Single());
        Assert.IsInstanceOfType<ToolCallStartEvent>(restarted[0], "a call that finished may start again under the same id");
    }

    [TestMethod]
    public void AWispsPlan_IsKeyedByItsId_AndForgotten()
    {
        var mapper = new TurnEventMapper("agui-session", "run-1");
        mapper.PlanSnapshot(new PlanSnapshot
        {
            ThreadId = "agui-session",
            Source = ReplySource.Wisp("wisp-0123456789a"),
            Items = [new PlanItem { Id = "fetch", Description = "fetch · web_browse", Status = "in_progress" }],
        });

        var state = (StateSnapshotEvent)mapper.ForgetPlan("wisp-0123456789a")!;

        Assert.IsNotNull(state, "the wisp's list was kept under its id, not the primary key");
        Assert.IsNull(mapper.ForgetPlan("wisp-0123456789a"));
    }
}
