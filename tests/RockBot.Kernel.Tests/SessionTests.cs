using Microsoft.Extensions.AI;
using RockBot.Kernel.Store;
using RockBot.Kernel.Workspace;

namespace RockBot.Kernel.Tests;

/// <summary>The inbox and serializer, caps, usage, compaction and the JSONL history.</summary>
[TestClass]
public sealed class SessionTests
{
    [TestMethod]
    public async Task AnInputDuringAToolCall_JoinsTheRunningRun()
    {
        var toolStarted = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var wait = AIFunctionFactory.Create(async () =>
        {
            toolStarted.SetResult();
            await release.Task;
            return "waited";
        }, "wait");
        var model = new ScriptedChatClient().CallTool("c1", "wait").ReplyText("Both done.");
        using var fx = await new KernelFixture(model, [wait]).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        using var _ = fx.Runner.Subscribe("s1", fx.Collect);

        await fx.Runner.SubmitAsync("s1", "user", "one", CancellationToken.None);
        await toolStarted.Task;
        await fx.Runner.SubmitAsync("s1", "user", "two", CancellationToken.None);
        release.SetResult();
        await fx.Runner.IdleAsync("s1");

        Assert.HasCount(1, fx.Events.OfType<RunStarted>().ToList());
        Assert.HasCount(2, fx.Events.OfType<InputDelivered>().ToList());
        var second = model.Requests[1].Skip(1).ToList();
        Assert.AreEqual(ChatRole.Tool, second[2].Role);
        StringAssert.EndsWith(second[3].Text, "two", "the new input follows the tool result in the same run");
    }

    [TestMethod]
    public async Task AnInputDuringAFinalAnswer_StartsTheNextRun()
    {
        var model = new ScriptedChatClient { Delay = TimeSpan.FromMilliseconds(200) }.ReplyText("first").ReplyText("second");
        using var fx = await new KernelFixture(model).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");

        await fx.Runner.SubmitAsync("s1", "user", "one", CancellationToken.None);
        while (model.Requests.Count == 0)
            await Task.Delay(10);
        await fx.Runner.SubmitAsync("s1", "user", "two", CancellationToken.None);
        await fx.Runner.IdleAsync("s1");

        var texts = model.Requests[1].Skip(1).Select(m => m.Text).ToList();
        Assert.HasCount(3, texts, string.Join(" | ", texts));
        Assert.AreEqual("first", texts[1], "the second run saw the whole first one");
    }

    [TestMethod]
    public async Task PendingInputs_AreTakenWhenTheRunnerStarts()
    {
        var model = new ScriptedChatClient().ReplyText("Answered.");
        using var fx = await new KernelFixture(model).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.EnqueueAsync("s1", "user", "left over from before the restart");

        await fx.Runner.StartAsync(CancellationToken.None);
        await fx.Runner.IdleAsync("s1");

        Assert.AreEqual("Answered.", (await fx.Store.GetMessagesAsync("s1")).Last().Message.Text);
        Assert.IsFalse(await fx.Store.HasPendingAsync("s1"));
    }

    [TestMethod]
    public async Task ARunCutShortByARestart_IsResumed()
    {
        var model = new ScriptedChatClient().ReplyText("Picking up where I was.");
        using var fx = await new KernelFixture(model).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.AppendMessagesAsync("s1", [new ChatMessage(ChatRole.User, "do the thing"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "shell")])]);
        await fx.Store.SetOpenRunAsync("s1", "old-run");

        await fx.Runner.StartAsync(CancellationToken.None);
        await fx.Runner.IdleAsync("s1");

        Assert.AreEqual("Picking up where I was.", (await fx.Store.GetMessagesAsync("s1")).Last().Message.Text);
        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.OpenRun);
        StringAssert.Contains(model.Requests[0].Last().Contents.OfType<FunctionResultContent>().Single().Result?.ToString(), "interrupted");
    }

    [TestMethod]
    public async Task TheTokenCap_EndsTheRun()
    {
        var model = new ScriptedChatClient()
            .Reply(new FunctionCallContent("c1", "noop"), Usage(input: 900, output: 200))
            .ReplyText("never sent");
        var noop = AIFunctionFactory.Create(() => "ok", "noop");
        var options = new KernelOptions { HomeTimeZone = "UTC", MaxTokensPerRun = 1_000 };
        using var fx = await new KernelFixture(model, [noop], options: options).InitAsync();

        await fx.RunAsync("go");

        Assert.HasCount(1, model.Requests);
        StringAssert.Contains(fx.Events.OfType<RunFinished>().Single().StopReason, "limit of 1,000 tokens");
    }

    [TestMethod]
    public async Task TheDailySpendCap_StopsModelCalls_AcrossRuns()
    {
        var model = new ScriptedChatClient().Reply(new TextContent("Expensive."), Usage(input: 2_000, output: 0));
        var options = new KernelOptions { HomeTimeZone = "UTC", MaxSpendPerDay = 0.01 };
        using var fx = await new KernelFixture(model, options: options, price: new ModelPrice(10, 10)).InitAsync();

        await fx.RunAsync("first");   // costs $0.02
        fx.Events.Clear();
        await fx.RunAsync("second");

        Assert.HasCount(1, model.Requests, "no model call once the cap is reached");
        StringAssert.Contains(fx.Events.OfType<RunFinished>().Single().StopReason, "daily limit of $0.01");
    }

    [TestMethod]
    public async Task TheDailySpendCap_DoesNotStopAModelWithNoPrice()
    {
        var model = new ScriptedChatClient().ReplyText("Free.");
        var options = new KernelOptions { HomeTimeZone = "UTC", MaxSpendPerDay = 0.01 };
        using var fx = await new KernelFixture(model, options: options).InitAsync();
        // A paid model already spent past the cap today.
        await fx.Store.RecordUsageAsync(new UsageRecord("paid-run", "s0", "strong", 2_000, 0, 0, 0, 0.02));

        await fx.RunAsync("go");

        Assert.HasCount(1, model.Requests, "a free model still runs past the cap");
        Assert.IsNull(fx.Events.OfType<RunFinished>().Single().StopReason);
    }

    [TestMethod]
    public async Task ALongSession_IsCompacted_AndThePromptCarriesTheSummaryAndTheHistoryPath()
    {
        var model = new ScriptedChatClient().ReplyText("SUMMARY: the user likes blue.").ReplyText("Blue.");
        using var fx = await new KernelFixture(model, contextWindowTokens: 3_000).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        for (var i = 0; i < 4; i++)
        {
            await fx.Store.AppendMessagesAsync("s1", [new ChatMessage(ChatRole.User, new string('u', 900)),
                new ChatMessage(ChatRole.Assistant, new string('a', 900))]);
        }

        await fx.RunAsync("what color?");

        var session = (await fx.Store.GetSessionAsync("s1"))!;
        Assert.AreEqual("SUMMARY: the user likes blue.", session.Summary);
        var all = await fx.Store.GetMessagesAsync("s1", includeCompacted: true);
        Assert.IsGreaterThanOrEqualTo(6, all.Count(m => m.Compacted), "the old messages are compacted, not deleted");
        var lead = model.Requests[1][1];
        Assert.AreEqual(ChatRole.User, lead.Role, "the summary leads the messages, so they never start with the assistant's");
        StringAssert.Contains(lead.Text, "SUMMARY: the user likes blue.");
        StringAssert.Contains(lead.Text, "sessions/s1.jsonl");
        Assert.DoesNotContain("SUMMARY", model.Requests[1][0].Text, "the system prompt is unchanged by compaction");
        StringAssert.EndsWith(model.Requests[1].Last().Text, "what color?");
    }

    [TestMethod]
    public async Task AFailedSummary_LeavesThePromptAsItWas_AndTheRunGoesOn()
    {
        var model = new ScriptedChatClient().ReplyText("Still answered.");
        using var fx = await new KernelFixture(client: new NoSummaryClient(model), contextWindowTokens: 3_000).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.AppendMessagesAsync("s1", [new ChatMessage(ChatRole.User, new string('u', 6_000)), new ChatMessage(ChatRole.Assistant, "ok")]);

        await fx.RunAsync("next");

        Assert.AreEqual("Still answered.", (await fx.Store.GetMessagesAsync("s1")).Last().Message.Text);
        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.Summary);
    }

    [TestMethod]
    public void Compaction_IsNotDue_WhenTheFixedPromptAloneIsPastTheThreshold()
    {
        var compactor = new Compactor(null!, new KernelOptions(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Compactor>.Instance);
        var model = new ModelEntry("test", new ScriptedChatClient(), 300);

        Assert.IsFalse(compactor.IsDue(model, [new ChatMessage(ChatRole.System, new string('s', 900)), new ChatMessage(ChatRole.User, "hi")]));
        Assert.IsTrue(compactor.IsDue(model, [new ChatMessage(ChatRole.System, "short"), new ChatMessage(ChatRole.User, new string('u', 900))]));
    }

    [TestMethod]
    public async Task ARunCutShortAfterItsFinalAnswer_EndsWithoutCallingTheModel()
    {
        var model = new ScriptedChatClient();
        using var fx = await new KernelFixture(model).InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.AppendMessagesAsync("s1", [new ChatMessage(ChatRole.User, "hi"), new ChatMessage(ChatRole.Assistant, "Hello.")]);
        await fx.Store.SetOpenRunAsync("s1", "old-run");

        await fx.Runner.StartAsync(CancellationToken.None);
        await fx.Runner.IdleAsync("s1");

        Assert.IsEmpty(model.Requests);
        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.OpenRun);
    }

    [TestMethod]
    public async Task ADeliveredInput_KeepsTheTimeItArrived()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.EnqueueAsync("s1", "user", "sent earlier");
        await Task.Delay(50);

        var items = await fx.Store.DeliverPendingAsync("s1", AgentLoop.Render);

        Assert.AreEqual(items.Single().CreatedAt, (await fx.Store.GetMessagesAsync("s1")).Single().CreatedAt);
    }

    /// <summary>Streams from the script but fails every non-streaming call, as a summary request would.</summary>
    private sealed class NoSummaryClient(ScriptedChatClient inner) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("503 Service Unavailable");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            inner.GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [TestMethod]
    public void TheCut_NeverSeparatesAToolResultFromItsCall()
    {
        var at = DateTimeOffset.UnixEpoch;
        var history = new[]
        {
            new StoredMessage(1, new ChatMessage(ChatRole.User, new string('x', 600)), false, at),
            new StoredMessage(2, new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "t")]), false, at),
            new StoredMessage(3, new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "r")]), false, at),
        };

        Assert.AreEqual(1, Compactor.CutIndex(history, keepTokens: 5));
    }

    [TestMethod]
    public async Task EveryMessage_IsCopiedToTheSessionsJsonl_CatchingUpAfterAnOutage()
    {
        var model = new ScriptedChatClient().ReplyText("One.").ReplyText("Don't + two.");
        using var fx = await new KernelFixture(model).InitAsync();
        var mirror = new HistoryMirror(fx.Store, fx.Sandbox, Microsoft.Extensions.Logging.Abstractions.NullLogger<HistoryMirror>.Instance);

        await fx.RunAsync("first");
        fx.Sandbox.Unreachable = "down";
        await mirror.SyncAsync("s1", CancellationToken.None); // nothing new; must not throw
        fx.Sandbox.Unreachable = null;
        await fx.RunAsync("second");

        var lines = fx.Sandbox.Files["sessions/s1.jsonl"].TrimEnd('\n').Split('\n');
        Assert.HasCount(4, lines);
        StringAssert.Contains(lines[3], "\"text\":\"Don't + two.\"");
    }

    [TestMethod]
    public async Task TheTitle_IsSetTrimmed_AndAnEmptyOneClearsIt()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");

        Assert.IsTrue(await fx.Store.SetSessionTitleAsync("s1", "  Trip plan  "));
        Assert.AreEqual("Trip plan", (await fx.Store.GetSessionAsync("s1"))!.Title);

        Assert.IsTrue(await fx.Store.SetSessionTitleAsync("s1", "   "));
        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.Title, "an empty title clears back to the id");

        Assert.IsFalse(await fx.Store.SetSessionTitleAsync("no-such-session", "x"), "no such session");
    }

    [TestMethod]
    public async Task ATitleOverTheCap_IsRefused_NotTruncated()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => fx.Store.SetSessionTitleAsync("s1", new string('x', KernelStore.MaxTitleChars + 1), CancellationToken.None));
        Assert.IsNull((await fx.Store.GetSessionAsync("s1"))!.Title, "the refused title changes nothing");

        Assert.IsTrue(await fx.Store.SetSessionTitleAsync("s1", new string('x', KernelStore.MaxTitleChars), CancellationToken.None));
        Assert.AreEqual(KernelStore.MaxTitleChars, (await fx.Store.GetSessionAsync("s1"))!.Title!.Length);
    }

    [TestMethod]
    public async Task Archiving_HidesTheSessionFromTheList_AndKeepsEverythingElse()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        await fx.Store.GetOrCreateSessionAsync("s2", "user", "test");
        await fx.Store.AppendMessagesAsync("s1", [new ChatMessage(ChatRole.User, "hello")]);

        Assert.IsTrue(await fx.Store.ArchiveSessionAsync("s1"));
        var listed = await fx.Store.ListSessionsAsync(["user"], 10);
        Assert.HasCount(1, listed);
        Assert.AreEqual("s2", listed[0].Session.Id, "the archived session leaves the list");

        // Nothing is deleted: the session stays readable by id, with its messages.
        var archived = await fx.Store.GetSessionAsync("s1");
        Assert.IsNotNull(archived);
        Assert.IsNotNull(archived!.ArchivedAt);
        Assert.HasCount(1, await fx.Store.GetMessagesAsync("s1"));

        // A message arriving later does not un-archive it.
        await fx.Store.AppendMessagesAsync("s1", [new ChatMessage(ChatRole.User, "still here")]);
        Assert.IsNotNull((await fx.Store.GetSessionAsync("s1"))!.ArchivedAt);
        Assert.HasCount(2, await fx.Store.GetMessagesAsync("s1"));
        Assert.IsFalse((await fx.Store.ListSessionsAsync(["user"], 10)).Any(l => l.Session.Id == "s1"));

        Assert.IsFalse(await fx.Store.ArchiveSessionAsync("no-such-session"), "no such session");
    }

    private static UsageContent Usage(long input, long output) =>
        new(new UsageDetails { InputTokenCount = input, OutputTokenCount = output, TotalTokenCount = input + output });

    [TestMethod]
    public async Task Upgrade_MovesTheStrongAlias_ToSonnet()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("old", "user", "strong");
        await fx.Store.GetOrCreateSessionAsync("other", "user", "local");
        await fx.Store.RecordUsageAsync(new UsageRecord("r1", "old", "strong", 10, 1, 0, 0, 0.01));
        await fx.Store.RecordUsageAsync(new UsageRecord("r2", "old", "terra", 10, 1, 0, 0, 0.02, FallbackFor: "strong"));
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fx.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version = 9;"; // the schema before the rename
            await command.ExecuteNonQueryAsync();
        }

        await fx.Store.InitializeAsync();

        Assert.AreEqual("sonnet", (await fx.Store.GetSessionAsync("old"))!.Model);
        Assert.AreEqual("local", (await fx.Store.GetSessionAsync("other"))!.Model);
        var totals = await fx.Store.GetUsageTotalsAsync(DateTimeOffset.MinValue, byModel: true);
        CollectionAssert.AreEquivalent(new[] { "sonnet", "terra" }, totals.Select(t => t.Model).ToArray());
        Assert.AreEqual(1, totals.Single(t => t.Model == "terra").FallbackCalls);
    }
}
