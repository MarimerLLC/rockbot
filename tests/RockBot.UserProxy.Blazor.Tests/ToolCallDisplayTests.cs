using RockBot.UserProxy.Blazor.Services;

namespace RockBot.UserProxy.Blazor.Tests;

/// <summary>How an activity log's tool-call card words a batch tool's nested calls (#933).</summary>
[TestClass]
public sealed class ToolCallDisplayTests
{
    [TestMethod]
    [DataRow("calendar-mcp__create_event FAILED (wisp w2 step create)", true)]
    [DataRow("calendar-mcp__create_event ok (wisp w1 step create)", false)]
    [DataRow("web_search ok (wisp w1 step FAILED-retry)", false, DisplayName = "a step id isn't the outcome")]
    [DataRow("… and 12 more call(s)", false)]
    public void IsFailedLine_ReadsTheOutcomeWord(string line, bool failed) =>
        Assert.AreEqual(failed, ToolCallDisplay.IsFailedLine(line));

    [TestMethod]
    public void NestedSummary_CountsTheLines_WhenThereAreNoTotals()
    {
        Assert.AreEqual("2", ToolCallDisplay.NestedSummary(Call(["a ok", "b ok"])));
        Assert.AreEqual("3, 2 failed", ToolCallDisplay.NestedSummary(Call(["a ok", "b FAILED", "c FAILED (wisp w step s)"])));
        Assert.AreEqual("2+, 1 failed", ToolCallDisplay.NestedSummary(Call(["a ok", "b FAILED", "… and 48 more call(s)"])));
    }

    [TestMethod]
    public void NestedSummary_UsesTheTotals_WhenTheLinesCoverOnlySome()
    {
        var call = Call(["a FAILED", "b FAILED", "… and 118 more call(s)"]) with { NestedCallCount = 120, NestedFailedCount = 80 };

        Assert.AreEqual("120, 80 failed", ToolCallDisplay.NestedSummary(call));
    }

    private static ToolCallInfo Call(IReadOnlyList<string> lines) => new()
    {
        ToolCallId = "c1", ToolCallName = "spawn_wisps", Phase = ToolCallPhase.Finished, NestedCalls = lines,
    };
}
