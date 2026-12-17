using Microsoft.Extensions.AI;
using MiniRockBot.Kernel.Store;

namespace MiniRockBot.Kernel.Tests;

[TestClass]
public sealed class NotifyToolTests
{
    [TestMethod]
    public async Task NotifyUser_PassesTheMessageAndSession_AndReturnsWhatHappened()
    {
        var channel = new FakeChannel();
        var tool = NotifyTool.Create(channel);
        var arguments = new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["message"] = "The nightly report is ready.",
            ["title"] = "Report",
            ["priority"] = "high",
        })
        {
            Context = new Dictionary<object, object?>
            {
                [ToolSet.SessionKey] = new SessionInfo("s1", SessionKinds.Schedule, null, "test", DateTimeOffset.UtcNow),
            },
        };

        var result = await tool.InvokeAsync(arguments);

        Assert.AreEqual("Sent to the user's phone.", result?.ToString());
        Assert.AreEqual(("The nightly report is ready.", "Report", "high", "s1"), channel.Last);
    }

    private sealed class FakeChannel : IPushChannel
    {
        public (string, string?, string?, string)? Last;

        public Task<string> NotifyAsync(string message, string? title, string? priority, string session, CancellationToken ct)
        {
            Last = (message, title, priority, session);
            return Task.FromResult("Sent to the user's phone.");
        }
    }
}
