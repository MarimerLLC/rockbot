using Microsoft.Extensions.AI;
using MiniRockBot.Kernel.Store;
using MiniRockBot.Kernel.Workspace;

namespace MiniRockBot.Kernel.Tests;

[TestClass]
public sealed class PromptBuilderTests
{
    private static readonly SessionInfo Session = new("s1", "user", null, "test", DateTimeOffset.UnixEpoch);

    private static PromptBuilder Builder() => new(new KernelOptions { HomeTimeZone = "America/Chicago" });

    [TestMethod]
    public void TheSystemPrompt_NamesTheDayInTheHomeZone_AndTheSessionKind()
    {
        // 03:00 UTC on 12 December is still 11 December in Chicago.
        var now = new DateTimeOffset(2026, 12, 12, 3, 0, 0, TimeSpan.Zero);

        var system = Builder().Build(Session, [], WorkspaceContext.Empty, now)[0];

        Assert.AreEqual(ChatRole.System, system.Role);
        StringAssert.Contains(system.Text, "Friday, 11 December 2026");
        StringAssert.Contains(system.Text, "America/Chicago");
        StringAssert.Contains(system.Text, "user session");
    }

    [TestMethod]
    public void UserMessages_AreStampedWithTheTimeTheyWereStored()
    {
        var at = new DateTimeOffset(2026, 12, 11, 20, 5, 0, TimeSpan.Zero);
        var history = new[] { new StoredMessage(1, new ChatMessage(ChatRole.User, "hello"), false, at) };

        var user = Builder().Build(Session, history, WorkspaceContext.Empty, at)[1];

        Assert.AreEqual("[2026-12-11 14:05] hello", user.Text);
    }

    [TestMethod]
    public void UnsignedReasoning_IsLeftOut_SoAnotherModelAcceptsTheHistory()
    {
        var at = DateTimeOffset.UnixEpoch;
        var history = new[]
        {
            new StoredMessage(1, new ChatMessage(ChatRole.User, "hi"), false, at),
            new StoredMessage(2, new ChatMessage(ChatRole.Assistant,
                [new TextReasoningContent("local thoughts"), new TextReasoningContent("signed") { ProtectedData = "sig" }, new TextContent("hello")]), false, at),
        };

        var assistant = Builder().Build(Session, history, WorkspaceContext.Empty, at)[2];

        Assert.AreEqual("signed", assistant.Contents.OfType<TextReasoningContent>().Single().Text);
        Assert.AreEqual("hello", assistant.Text);
        Assert.AreEqual(3, history[1].Message.Contents.Count, "the stored message is not changed");
    }

    [TestMethod]
    public void AToolCallWithNoResult_GetsOneThatSaysTheRunWasInterrupted()
    {
        var at = DateTimeOffset.UnixEpoch;
        var history = new[]
        {
            new StoredMessage(1, new ChatMessage(ChatRole.User, "run it"), false, at),
            new StoredMessage(2, new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "shell")]), false, at),
        };

        var messages = Builder().Build(Session, history, WorkspaceContext.Empty, at);

        var result = messages[3].Contents.OfType<FunctionResultContent>().Single();
        Assert.AreEqual(ChatRole.Tool, messages[3].Role);
        Assert.AreEqual("c1", result.CallId);
        StringAssert.Contains(result.Result?.ToString(), "interrupted");
    }

    [TestMethod]
    public void APartlyAnsweredBatch_GetsResultsOnlyForTheMissingCalls()
    {
        var at = DateTimeOffset.UnixEpoch;
        var history = new[]
        {
            new StoredMessage(1, new ChatMessage(ChatRole.Assistant,
                [new FunctionCallContent("c1", "a"), new FunctionCallContent("c2", "b")]), false, at),
            new StoredMessage(2, new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "done")]), false, at),
        };

        var messages = Builder().Build(Session, history, WorkspaceContext.Empty, at);

        var results = messages[2].Contents.OfType<FunctionResultContent>().ToList();
        Assert.HasCount(3, messages);
        CollectionAssert.AreEquivalent(new[] { "c1", "c2" }, results.Select(r => r.CallId).ToArray());
    }
}
