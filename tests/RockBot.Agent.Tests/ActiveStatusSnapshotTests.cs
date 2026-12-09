using RockBot.UserProxy;

namespace RockBot.Agent.Tests;

/// <summary>The active-work snapshot a reloaded UI reconciles from includes running wisps (#933).</summary>
[TestClass]
public sealed class ActiveStatusSnapshotTests
{
    [TestMethod]
    public void RunningWisps_AreWorkItems_AndNotSubagents()
    {
        var wisp = new ActiveWorkItem
        {
            RunId = "wisp-0123456789a",
            Kind = ReplySourceKind.Wisp,
            Description = "check mail",
            ThreadId = "blazor-session",
            StartedAt = DateTimeOffset.UtcNow,
            BatchId = "batch-1",
        };

        var snapshot = ActiveStatusRequestHandler.BuildSnapshot(null, null, isProcessing: false, wisps: [wisp]);

        Assert.AreSame(wisp, snapshot.Work!.Single());
        Assert.AreEqual(0, snapshot.Subagents.Count, "older proxies read Subagents as subagents only");
    }

    [TestMethod]
    public void WithoutWisps_TheSnapshotIsAsBefore()
    {
        var snapshot = ActiveStatusRequestHandler.BuildSnapshot(null, null, isProcessing: true);

        Assert.AreEqual(0, snapshot.Work!.Count);
        Assert.IsTrue(snapshot.IsProcessing);
    }
}
