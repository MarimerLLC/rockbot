using RockBot.UserProxy.Blazor.Services;

namespace RockBot.UserProxy.Blazor.Tests;

/// <summary>How an activity log's tool-call card words a batch tool's nested calls (#933).</summary>
[TestClass]
public sealed class ToolCallDisplayTests
{
    [TestMethod]
    [DataRow("calendar-mcp__create_event FAILED (wisp w2 step create)", true)]
    [DataRow("calendar-mcp__create_event ok (wisp w1 step create)", false)]
    [DataRow("… and 12 more call(s)", false)]
    public void IsFailedLine_ReadsTheAgentsMarker(string line, bool failed) =>
        Assert.AreEqual(failed, ToolCallDisplay.IsFailedLine(line));

    [TestMethod]
    public void NestedSummary_CountsCallsAndFailures_NotTheMoreLine()
    {
        Assert.AreEqual("2", ToolCallDisplay.NestedSummary(["a ok", "b ok"]));
        Assert.AreEqual("3, 2 failed", ToolCallDisplay.NestedSummary(["a ok", "b FAILED", "c FAILED (wisp w step s)"]));
        Assert.AreEqual("2+, 1 failed", ToolCallDisplay.NestedSummary(["a ok", "b FAILED", "… and 48 more call(s)"]));
    }
}
