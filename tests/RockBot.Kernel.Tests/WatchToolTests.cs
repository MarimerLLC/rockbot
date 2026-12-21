using Microsoft.Extensions.AI;
using RockBot.Kernel.Store;

namespace RockBot.Kernel.Tests;

[TestClass]
public sealed class WatchToolTests
{
    private static AIFunctionArguments Arguments(params string[] inputs) => new(new Dictionary<string, object?>
    {
        ["action"] = "set",
        ["server"] = "scheduler",
        ["uri"] = "scheduler://events/abc/status",
        ["instructions"] = "tell me when everyone has voted",
    })
    {
        Context = new Dictionary<object, object?>
        {
            [ToolSet.SessionKey] = new SessionInfo("s1", SessionKinds.User, null, "test", DateTimeOffset.UtcNow),
            [ToolSet.RunKey] = "r1",
            [ToolSet.InputsKey] = inputs,
        },
    };

    [TestMethod]
    public async Task InARunTheUserStarted_TheInstructionsAreTheUsers()
    {
        var watches = new FakeWatches();
        var result = await WatchTool.Create(watches).InvokeAsync(Arguments(InputKinds.User));

        Assert.AreEqual("Watching as op-1.", result?.ToString());
        Assert.AreEqual(("set", "scheduler", "scheduler://events/abc/status", "tell me when everyone has voted", true, "s1", "r1"), watches.Last);
    }

    [TestMethod]
    public async Task InABackgroundRunSpawnedFromTheUsers_TheInstructionsAreTheUsers()
    {
        var watches = new FakeWatches();
        await WatchTool.Create(watches).InvokeAsync(Arguments(InputKinds.UserTask));

        Assert.IsTrue(watches.Last!.Value.ByUser);
    }

    [TestMethod]
    public async Task InARunNobodyStarted_TheInstructionsAreTheAgentsOwn()
    {
        var watches = new FakeWatches();
        await WatchTool.Create(watches).InvokeAsync(Arguments(InputKinds.Schedule, InputKinds.WatchChange));

        Assert.IsFalse(watches.Last!.Value.ByUser);
    }

    [TestMethod]
    public async Task TheCondition_ItsConfidenceAndSkipCap_PassThrough()
    {
        var watches = new FakeWatches();
        var arguments = Arguments(InputKinds.User);
        arguments["condition"] = "Has everyone required responded?";
        arguments["min_confidence"] = 0.8;
        arguments["max_skips"] = 3;

        await WatchTool.Create(watches).InvokeAsync(arguments);

        Assert.AreEqual(("Has everyone required responded?", (double?)0.8, (int?)3), watches.Condition);
    }

    private sealed class FakeWatches : IWatches
    {
        public (string Action, string? Server, string? Uri, string? Instructions, bool ByUser, string Session, string? Run)? Last;
        public (string? Condition, double? MinConfidence, int? MaxSkips)? Condition;

        public Task<string> WatchAsync(
            string action, string? server, string? uri, string? purpose, string? instructions, string? id, bool byUser, string session, string? run,
            string? condition, double? minConfidence, int? maxSkips, CancellationToken ct)
        {
            Last = (action, server, uri, instructions, byUser, session, run);
            Condition = (condition, minConfidence, maxSkips);
            return Task.FromResult("Watching as op-1.");
        }
    }
}
