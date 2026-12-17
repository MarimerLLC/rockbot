using Microsoft.Extensions.AI;
using MiniRockBot.Kernel.Mcp;
using MiniRockBot.Kernel.Store;

namespace MiniRockBot.Kernel.Tests;

/// <summary><c>a2a_reply</c> and the reply a finished run in an <c>a2a</c> session sends its caller.</summary>
[TestClass]
public sealed class A2AInboundTests
{
    private readonly Replies _bridge = new();

    private static SessionInfo Session(string kind) => new("a2a-peer-abc", kind, null, "test", DateTimeOffset.UtcNow);

    private static AIFunctionArguments Arguments(SessionInfo session, string question) => new(new Dictionary<string, object?> { ["question"] = question })
    {
        Context = new Dictionary<object, object?> { [ToolSet.SessionKey] = session, [ToolSet.RunKey] = "r1" },
    };

    [TestMethod]
    public async Task AQuestion_GoesToTheCaller_AndTheRunsOwnReplyIsNotSentAfterIt()
    {
        var inbound = new A2AInbound(_bridge);

        var text = (await A2ATool.CreateReply(inbound).InvokeAsync(Arguments(Session(SessionKinds.A2A), "For how many people?")))?.ToString();
        StringAssert.StartsWith(text, "Asked.");
        Assert.AreEqual(("a2a-peer-abc", "input-required", "For how many people?"), _bridge.Sent.Single());

        Assert.IsTrue(await inbound.ReplyAsync(Session(SessionKinds.A2A), new TurnResult("r1", [], "I asked them.", null, null), CancellationToken.None));
        Assert.HasCount(1, _bridge.Sent, "the run asked instead of answering");
    }

    [TestMethod]
    public async Task OutsideAnA2ASession_NothingIsAsked()
    {
        var text = (await A2ATool.CreateReply(new A2AInbound(_bridge)).InvokeAsync(Arguments(Session(SessionKinds.User), "Which city?")))?.ToString();

        StringAssert.Contains(text, "only for a session another agent started");
        Assert.IsEmpty(_bridge.Sent);
    }

    [TestMethod]
    public async Task AFailedRun_FailsTheCallersTask()
    {
        await new A2AInbound(_bridge).ReplyAsync(Session(SessionKinds.A2A),
            new TurnResult("r2", [InputKinds.A2ARequest], null, null, "the model was unavailable"), CancellationToken.None);

        Assert.AreEqual(("a2a-peer-abc", "failed", "The run failed: the model was unavailable"), _bridge.Sent.Single());
    }

    [TestMethod]
    public async Task ARunThatDidntTakeTheCallersRequest_DoesntAnswerIt()
    {
        var sent = await new A2AInbound(_bridge).ReplyAsync(Session(SessionKinds.A2A),
            new TurnResult("r3", [InputKinds.ApprovalResult], "The email went out.", null, null), CancellationToken.None);

        Assert.IsFalse(sent, "an approval's result is for the user's feed");
        Assert.IsEmpty(_bridge.Sent);
    }

    private sealed class Replies : IA2AReplies
    {
        public List<(string, string, string)> Sent { get; } = [];

        public Task<bool> ReplyAsync(string session, string state, string text, CancellationToken ct)
        {
            Sent.Add((session, state, text));
            return Task.FromResult(true);
        }
    }
}
