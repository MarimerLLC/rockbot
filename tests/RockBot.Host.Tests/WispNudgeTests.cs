namespace RockBot.Host.Tests;

[TestClass]
public class WispNudgeTests
{
    [TestMethod]
    [DataRow("calendar-mcp__get_calendar_events", true)]
    [DataRow("web_search", true)]
    [DataRow("web_browse", true)]
    [DataRow("mcp_invoke_tool", true)]
    [DataRow("invoke_agent", true)]
    [DataRow("convert_time", false)]
    [DataRow("save_to_working_memory", false)]
    [DataRow("calendar-mcp__schedule_meeting-prompt", false)]
    public void IsWispCallable_MatchesWhatADirectStepCanCall(string tool, bool expected) =>
        Assert.AreEqual(expected, WispNudge.IsWispCallable(tool));

    [TestMethod]
    public void ThirdDirectCallToOneTool_GetsTheNote_Once()
    {
        var nudge = new WispNudge();

        Assert.IsNull(nudge.Observe("web_search"));
        Assert.IsNull(nudge.Observe("web_browse"));
        Assert.IsNull(nudge.Observe("web_browse"));
        var note = nudge.Observe("web_browse");

        Assert.IsNotNull(note);
        StringAssert.Contains(note, "4 direct calls");
        StringAssert.Contains(note, "web_browse ×3, web_search");
        StringAssert.Contains(note, "promote_skill_asset");
        Assert.IsNull(nudge.Observe("web_browse"), "the note is shown once per run");
    }

    [TestMethod]
    public void FiveDirectCallsToDifferentTools_GetTheNote()
    {
        var nudge = new WispNudge();
        string? note = null;
        foreach (var tool in new[] { "a__one", "a__two", "b__one", "b__two", "c__one" })
        {
            Assert.IsNull(note);
            note = nudge.Observe(tool);
        }

        Assert.IsNotNull(note);
    }

    [TestMethod]
    public void ThirdInlineAgentCall_GetsTheNote()
    {
        // #916: a subagent may call invoke_agent directly; more than a one-off belongs in a wisp.
        using var inline = A2AInlineResultContext.Begin();
        var nudge = new WispNudge();

        Assert.IsNull(nudge.Observe("invoke_agent"));
        Assert.IsNull(nudge.Observe("invoke_agent"));
        var note = nudge.Observe("invoke_agent");

        Assert.IsNotNull(note);
        StringAssert.Contains(note, "invoke_agent ×3");
    }

    [TestMethod]
    public void DispatchedAgentCalls_AreNotCounted()
    {
        // A scheduled run's invoke_agent is dispatched and told to stop; a note to redo it in a
        // wisp would send the task twice.
        var nudge = new WispNudge();
        foreach (var tool in new[] { "a__one", "a__two", "b__one", "b__two" })
            Assert.IsNull(nudge.Observe(tool));

        Assert.IsNull(nudge.Observe("invoke_agent"));
        Assert.IsNull(nudge.Observe("invoke_agent"));
        Assert.IsNull(nudge.Observe("invoke_agent"));
    }

    [TestMethod]
    public void BuiltInTools_AreNotCounted()
    {
        var nudge = new WispNudge();
        for (var i = 0; i < 10; i++)
            Assert.IsNull(nudge.Observe("get_from_working_memory"));
    }

    [TestMethod]
    public void ARunThatUsesSpawnWisps_IsNeverTold()
    {
        var nudge = new WispNudge();
        Assert.IsNull(nudge.Observe("web_search"));
        Assert.IsNull(nudge.Observe("spawn_wisps"));
        for (var i = 0; i < 6; i++)
            Assert.IsNull(nudge.Observe("web_browse"));
    }

    [TestMethod]
    public void Context_IsNullUnlessBound_AndRestoresThePreviousOne()
    {
        Assert.IsNull(WispNudgeContext.ObserveLoopCall("web_search"));

        var outer = new WispNudge();
        using (WispNudgeContext.Set(outer))
        {
            using (WispNudgeContext.Set(null))
                Assert.IsNull(WispNudgeContext.Value, "a nested run does not inherit its parent's nudge");
            Assert.AreSame(outer, WispNudgeContext.Value);
        }
        Assert.IsNull(WispNudgeContext.Value);
    }
}
