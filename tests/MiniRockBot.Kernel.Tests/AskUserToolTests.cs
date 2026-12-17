using Microsoft.Extensions.AI;
using MiniRockBot.Kernel.Store;

namespace MiniRockBot.Kernel.Tests;

[TestClass]
public sealed class AskUserToolTests
{
    private static AIFunctionArguments Arguments(params string[] inputs) => new(new Dictionary<string, object?> { ["question"] = "Tuesday or Wednesday?" })
    {
        Context = new Dictionary<object, object?>
        {
            [ToolSet.SessionKey] = new SessionInfo("s1", SessionKinds.Schedule, null, "test", DateTimeOffset.UtcNow),
            [ToolSet.RunKey] = "r1",
            [ToolSet.InputsKey] = inputs,
        },
    };

    [TestMethod]
    public async Task FromARunNobodyWatches_TheQuestionGoesToTheBridge()
    {
        var questions = new FakeQuestions();
        var result = await AskUserTool.Create(questions).InvokeAsync(Arguments(InputKinds.Schedule));

        Assert.AreEqual("Asked as op-1.", result?.ToString());
        Assert.AreEqual(("Tuesday or Wednesday?", "s1", "r1"), questions.Last);
    }

    [TestMethod]
    public async Task InARunTheUserStarted_ItSaysToAskInTheReply()
    {
        var questions = new FakeQuestions();
        var result = await AskUserTool.Create(questions).InvokeAsync(Arguments(InputKinds.User));

        StringAssert.Contains(result?.ToString(), "ask in your reply");
        Assert.IsNull(questions.Last);
    }

    private sealed class FakeQuestions : IUserQuestions
    {
        public (string, string, string?)? Last;

        public Task<string> AskAsync(string question, string session, string? run, CancellationToken ct)
        {
            Last = (question, session, run);
            return Task.FromResult("Asked as op-1.");
        }
    }
}
