using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace RockBot.Host.Tests;

[TestClass]
public class AgentPlanToolsTests
{
    private static AgentPlanTools NewTools(out AgentPlan list)
    {
        list = new AgentPlan();
        return new AgentPlanTools(list, NullLogger.Instance);
    }

    [TestMethod]
    public void Tools_ExposesTaskCreateAndPlanUpdate()
    {
        var tools = NewTools(out _);

        var names = tools.Tools.OfType<AIFunction>().Select(f => f.Name).ToHashSet();

        Assert.AreEqual(2, names.Count);
        CollectionAssert.AreEquivalent(new[] { "plan_set", "plan_update" }, names.ToArray(),
            $"Expected exactly plan_set and plan_update; the old names are hidden aliases. Got: {string.Join(", ", names)}");
    }

    [TestMethod]
    public void PlanSet_ReturnsConfirmationListingIds()
    {
        var tools = NewTools(out var list);

        var result = tools.PlanSet(["read doc", "search emails"]);

        Assert.IsTrue(result.Contains("2 steps"), $"Result missing step count: {result}");
        Assert.IsTrue(result.Contains("1.") && result.Contains("2."),
            $"Result missing assigned ids: {result}");
        Assert.IsTrue(result.Contains("read doc") && result.Contains("search emails"),
            $"Result missing item descriptions: {result}");

        // State updated.
        Assert.AreEqual(2, list.Snapshot().Count);
    }

    [TestMethod]
    public void PlanSet_EmptyItems_ClearsAndReportsCleared()
    {
        var tools = NewTools(out var list);
        tools.PlanSet(["a", "b"]);

        var result = tools.PlanSet(Array.Empty<string>());

        Assert.AreEqual("Plan cleared.", result);
        Assert.IsTrue(list.IsEmpty);
    }

    [TestMethod]
    public void PlanSet_NullItems_ClearsList()
    {
        var tools = NewTools(out var list);
        tools.PlanSet(["a"]);

        var result = tools.PlanSet(null!);

        Assert.AreEqual("Plan cleared.", result);
        Assert.IsTrue(list.IsEmpty);
    }

    [TestMethod]
    public void PlanUpdate_KnownId_UpdatesAndReturnsConfirmation()
    {
        var tools = NewTools(out var list);
        tools.PlanSet(["one", "two"]);

        var result = tools.PlanUpdate(1, AgentPlan.StatusInProgress);

        Assert.IsTrue(result.Contains("Step 1"), $"Missing step id in result: {result}");
        Assert.IsTrue(result.Contains(AgentPlan.StatusInProgress),
            $"Missing status in result: {result}");
        Assert.AreEqual(AgentPlan.StatusInProgress, list.Snapshot()[0].Status);
    }

    [TestMethod]
    public void PlanUpdate_UnknownId_ReturnsFriendlyError()
    {
        var tools = NewTools(out _);
        tools.PlanSet(["only one"]);

        var result = tools.PlanUpdate(42, AgentPlan.StatusCompleted);

        Assert.IsTrue(result.StartsWith("Error:"), $"Expected error prefix: {result}");
        Assert.IsTrue(result.Contains("42"), $"Should mention the bad id: {result}");
        Assert.IsTrue(result.Contains("1"), $"Should list known ids: {result}");
    }

    [TestMethod]
    public void PlanUpdate_EmptyPlan_ReturnsHelpfulError()
    {
        var tools = NewTools(out _);

        var result = tools.PlanUpdate(1, AgentPlan.StatusCompleted);

        Assert.IsTrue(result.StartsWith("Error:"), $"Expected error prefix: {result}");
        Assert.IsTrue(result.Contains("plan_set"),
            $"Should hint to call plan_set: {result}");
    }

    [TestMethod]
    public void PlanUpdate_InvalidStatus_ReturnsFriendlyError()
    {
        var tools = NewTools(out _);
        tools.PlanSet(["a"]);

        var result = tools.PlanUpdate(1, "blocked");

        Assert.IsTrue(result.StartsWith("Error:"), $"Expected error prefix: {result}");
        Assert.IsTrue(result.Contains("blocked"),
            $"Should echo the bad status: {result}");
    }

    [TestMethod]
    public void PlanUpdate_BlankStatus_ReturnsFriendlyError()
    {
        var tools = NewTools(out _);
        tools.PlanSet(["a"]);

        var result = tools.PlanUpdate(1, "   ");

        Assert.IsTrue(result.StartsWith("Error:"), $"Expected error prefix: {result}");
    }
}
