using Microsoft.Extensions.AI;

namespace MiniRockBot.Kernel.Tests;

[TestClass]
public sealed class AgentLoopTests
{
    [TestMethod]
    public async Task ATextReply_IsStreamedInOrder_AndStored()
    {
        using var fx = await new KernelFixture(new ScriptedChatClient().ReplyText("Hello", ", Rocky")).InitAsync();

        await fx.RunAsync("hi");

        CollectionAssert.AreEqual(
            new[] { typeof(RunStarted), typeof(TextStarted), typeof(TextDelta), typeof(TextDelta), typeof(TextEnded), typeof(RunFinished) },
            fx.Events.Select(e => e.GetType()).ToArray());
        Assert.AreEqual("Hello, Rocky", string.Concat(fx.Events.OfType<TextDelta>().Select(d => d.Text)));
        Assert.IsNull(fx.Events.OfType<RunFinished>().Single().StopReason);

        var stored = await fx.Store.GetMessagesAsync("s1");
        Assert.HasCount(2, stored);
        Assert.AreEqual(ChatRole.User, stored[0].Message.Role);
        Assert.AreEqual("hi", stored[0].Message.Text);
        Assert.AreEqual(ChatRole.Assistant, stored[1].Message.Role);
        Assert.AreEqual("Hello, Rocky", stored[1].Message.Text);
    }

    [TestMethod]
    public async Task TheConversation_SurvivesARestart()
    {
        using var first = await new KernelFixture(new ScriptedChatClient().ReplyText("Noted: blue.")).InitAsync();
        await first.RunAsync("My favourite colour is blue.");

        // A new store and loop on the same database file: what a restarted kernel sees.
        using var second = await new KernelFixture(new ScriptedChatClient().ReplyText("Blue."), databasePath: first.DatabasePath).InitAsync();
        await second.RunAsync("What is my favourite colour?");

        var sent = second.Model.Requests.Single();
        var texts = sent.Skip(1).Select(m => m.Text).ToList();
        Assert.HasCount(3, texts, string.Join(" | ", texts));
        StringAssert.EndsWith(texts[0], "My favourite colour is blue.");
        Assert.AreEqual("Noted: blue.", texts[1]);
        StringAssert.EndsWith(texts[2], "What is my favourite colour?");
    }

    [TestMethod]
    public async Task AToolCall_IsRun_AndItsResultGoesBackToTheModel()
    {
        var echo = AIFunctionFactory.Create((string text) => text.ToUpperInvariant(), "echo", "Echoes text in upper case.");
        var model = new ScriptedChatClient()
            .CallTool("c1", "echo", new() { ["text"] = "ping" })
            .ReplyText("Done.");
        using var fx = await new KernelFixture(model, [echo]).InitAsync();

        await fx.RunAsync("echo ping");

        Assert.HasCount(2, model.Requests);
        Assert.IsTrue(model.Options[0]?.Tools?.Any(t => t.Name == "echo"), "the tool is offered to the model");
        var result = model.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.AreEqual("c1", result.CallId);
        Assert.AreEqual("PING", result.Result?.ToString());

        var started = fx.Events.OfType<ToolCallStarted>().Single();
        Assert.AreEqual("echo", started.Name);
        StringAssert.Contains(started.ArgumentsJson, "ping");
        Assert.AreEqual("PING", fx.Events.OfType<ToolCallFinished>().Single().Result);
    }

    [TestMethod]
    public async Task ParallelToolCalls_ReachTheListenerOneAtATime()
    {
        var slow = AIFunctionFactory.Create(async () => { await Task.Delay(20); return "ok"; }, "slow");
        var model = new ScriptedChatClient()
            .Reply(new FunctionCallContent("c1", "slow"), new FunctionCallContent("c2", "slow"), new FunctionCallContent("c3", "slow"))
            .ReplyText("Done.");
        using var fx = await new KernelFixture(model, [slow]).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");

        var inside = 0;
        var overlapped = false;
        await fx.Loop.RunAsync("s1", "go", async _ =>
        {
            if (Interlocked.Increment(ref inside) > 1)
                overlapped = true;
            await Task.Delay(5);
            Interlocked.Decrement(ref inside);
        }, CancellationToken.None);

        Assert.IsFalse(overlapped, "two events were delivered at once");
        Assert.HasCount(2, model.Requests);
    }

    [TestMethod]
    public async Task AFailingListener_DoesNotStopTheRun()
    {
        var model = new ScriptedChatClient().ReplyText("Still here.");
        using var fx = await new KernelFixture(model).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");

        await fx.Loop.RunAsync("s1", "hi", _ => throw new IOException("connection reset"), CancellationToken.None);

        var stored = await fx.Store.GetMessagesAsync("s1");
        Assert.AreEqual("Still here.", stored.Last().Message.Text, "the turn completed and was stored");
    }

    [TestMethod]
    public async Task AStreamThatFailsPartWay_StillEndsTheTextItStarted()
    {
        using var fx = await new KernelFixture(client: new FailingAfterTextClient()).InitAsync();

        await fx.RunAsync("hi");

        var types = fx.Events.Select(e => e.GetType()).ToList();
        CollectionAssert.AreEqual(
            new[] { typeof(RunStarted), typeof(TextStarted), typeof(TextDelta), typeof(TextEnded), typeof(RunFailed) },
            types.ToArray());
    }

    private sealed class FailingAfterTextClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "partial");
            await Task.Yield();
            throw new HttpRequestException("stream reset");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [TestMethod]
    public async Task AToolThatThrows_ReportsTheErrorToTheModel()
    {
        var broken = AIFunctionFactory.Create(string () => throw new InvalidOperationException("disk full"), "broken");
        var model = new ScriptedChatClient().CallTool("c1", "broken").ReplyText("It failed.");
        using var fx = await new KernelFixture(model, [broken]).InitAsync();

        await fx.RunAsync("try it");

        var result = model.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.AreEqual("Error: disk full", result.Result?.ToString());
        Assert.IsNotNull(fx.Events.OfType<RunFinished>().SingleOrDefault());
    }

    [TestMethod]
    public async Task AnUnknownTool_IsReportedToTheModel()
    {
        var model = new ScriptedChatClient().CallTool("c1", "nonexistent").ReplyText("Sorry.");
        using var fx = await new KernelFixture(model).InitAsync();

        await fx.RunAsync("go");

        var result = model.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        StringAssert.Contains(result.Result?.ToString(), "no tool named 'nonexistent'");
    }

    [TestMethod]
    public async Task TheIterationCap_EndsTheRun_AndSaysSo()
    {
        var noop = AIFunctionFactory.Create(() => "ok", "noop");
        var model = new ScriptedChatClient();
        for (var i = 0; i < 20; i++)
            model.CallTool($"c{i}", "noop");
        using var fx = await new KernelFixture(model, [noop]).InitAsync();
        fx.Options.MaxIterationsPerRun = 3;

        await fx.RunAsync("loop forever");

        Assert.HasCount(3, model.Requests);
        StringAssert.Contains(fx.Events.OfType<RunFinished>().Single().StopReason, "limit of 3 model calls");
    }

    [TestMethod]
    public async Task ASessionWithAnUnknownModel_FailsTheRun()
    {
        using var fx = await new KernelFixture().InitAsync();

        await fx.RunAsync("hi", model: "missing");

        StringAssert.Contains(fx.Events.OfType<RunFailed>().Single().Message, "'missing'");
        Assert.IsEmpty(await fx.Store.GetMessagesAsync("s1"), "nothing is stored for a run that never started");
    }

    [TestMethod]
    public async Task AModelError_FailsTheRun_ButKeepsTheUserMessage()
    {
        using var fx = await new KernelFixture(new ScriptedChatClient()).InitAsync(); // no steps: the model throws

        await fx.RunAsync("hello?");

        Assert.IsNotNull(fx.Events.OfType<RunFailed>().SingleOrDefault());
        Assert.AreEqual("hello?", (await fx.Store.GetMessagesAsync("s1")).Single().Message.Text);
    }

    [TestMethod]
    public async Task TwoTurnsOnOneSession_RunOneAfterTheOther()
    {
        var model = new ScriptedChatClient { Delay = TimeSpan.FromMilliseconds(100) }.ReplyText("first").ReplyText("second");
        using var fx = await new KernelFixture(model).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");

        await Task.WhenAll(fx.RunAsync("one"), fx.RunAsync("two"));

        // The second call saw the whole first turn, so the turns did not overlap.
        var secondRequest = model.Requests[1].Skip(1).Select(m => m.Text).ToList();
        Assert.HasCount(3, secondRequest, string.Join(" | ", secondRequest));
        Assert.AreEqual("first", secondRequest[1]);
    }
}
