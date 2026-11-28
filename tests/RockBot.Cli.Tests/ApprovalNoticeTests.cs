using RockBot.UserProxy;
using RockBot.UserProxy.Cli;

namespace RockBot.Cli.Tests;

/// <summary>The CLI's one-line approval prompt (#871) is for its own session's actions and background runs' only.</summary>
[TestClass]
public class ApprovalNoticeTests
{
    private static PendingActionNotice Notice(string? sessionId) => new()
    {
        ActionId = "act-1",
        State = PendingActionState.Pending,
        ToolName = "create_event",
        Target = "calendar",
        Summary = "create_event on calendar",
        SessionId = sessionId,
    };

    [TestMethod]
    [DataRow("cli-1", "cli-1", true)]
    [DataRow("web-7", "cli-1", false)]
    [DataRow(null, "cli-1", true)]
    [DataRow("web-7", null, true)]
    public void IsForThisSession(string? actionSession, string? viewing, bool expected) =>
        Assert.AreEqual(expected, PlainConsoleFrontend.IsForThisSession(Notice(actionSession), viewing));
}
