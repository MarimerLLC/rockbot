using Microsoft.Extensions.AI;

namespace RockBot.Kernel.Tests;

[TestClass]
public sealed class ModelFallbackTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 19, 15, 0, 0, TimeSpan.Zero);

    private static KernelOptions Options(int retries = 2, double maxSpend = 10) => new()
    {
        HomeTimeZone = "America/Chicago", DefaultModel = "test", MaxIterationsPerRun = 10,
        ModelRetries = retries, ModelRetryDelaySeconds = 0.001, MaxSpendPerDay = maxSpend,
    };

    private static ModelCallException Status(int status, string body = "", TimeSpan? retryAfter = null) =>
        new(status, retryAfter, $"The model provider answered {status}: {body}");

    private static AIContent[] Answer(string text) =>
        [new TextContent(text), new UsageContent(new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10 })];

    private static async Task<KernelFixture> Fixture(
        FlakyChatClient primary, ScriptedChatClient backup, KernelOptions? options = null, TimeProvider? time = null,
        ModelPrice? backupPrice = null, int backupWindow = 100_000) =>
        await new KernelFixture(options: options ?? Options(), time: time, models: new ModelCatalog(
        [
            new ModelEntry("test", primary, 100_000, Fallbacks: ["backup"]),
            new ModelEntry("backup", backup, backupWindow, backupPrice),
        ])).InitAsync();

    private static async Task<TurnResult> RunAsync(KernelFixture fx, string text, string session = "s1")
    {
        await fx.Store.GetOrCreateSessionAsync(session, "user", "test");
        await fx.Store.EnqueueAsync(session, "user", text);
        return await fx.Loop.RunTurnAsync(session, fx.Collect, CancellationToken.None);
    }

    [TestMethod]
    public async Task ATransientError_IsRetriedOnTheSameModel()
    {
        var primary = new FlakyChatClient(Status(503));
        primary.Then.Reply(Answer("ok"));
        var backup = new ScriptedChatClient();
        using var fx = await Fixture(primary, backup);

        var result = await RunAsync(fx, "hi");

        Assert.AreEqual("ok", result.Reply);
        Assert.AreEqual(2, primary.Calls);
        Assert.IsEmpty(backup.Requests);
        Assert.IsNull(result.Fallback);
        Assert.IsEmpty(fx.Events.OfType<ModelFallback>());
    }

    [TestMethod]
    public async Task AFallback_IsReportedByTheModelsNames_NotTheirAliases()
    {
        var primary = new FlakyChatClient(Status(401));
        var backup = new ScriptedChatClient().Reply(Answer("from backup"));
        using var fx = await new KernelFixture(options: Options(), models: new ModelCatalog(
        [
            new ModelEntry("test", primary, 100_000, Fallbacks: ["backup"], ModelId: "claude-a"),
            new ModelEntry("backup", backup, 100_000, ModelId: "gpt-b"),
        ])).InitAsync();

        var result = await RunAsync(fx, "hi");

        var fallback = fx.Events.OfType<ModelFallback>().Single();
        Assert.AreEqual(("claude-a", "gpt-b"), (fallback.From, fallback.To));
        StringAssert.Contains(result.Outcome, "Fallback model 'gpt-b' answered in place of 'claude-a'");
        Assert.AreEqual("gpt-b", (await fx.Store.GetUsageTotalsAsync(Start.AddYears(-1), byModel: true)).Single().Model);
        Assert.AreEqual("test", (await fx.Store.GetSessionAsync("s1"))!.Model, "the session keeps its alias");
    }

    [TestMethod]
    public async Task WhenRetriesRunOut_TheFallbackAnswers_AndUsageAndOutcomeSaySo()
    {
        var primary = new FlakyChatClient(Status(529, "overloaded_error"), Status(503), Status(502));
        var backup = new ScriptedChatClient().Reply(Answer("from backup"));
        using var fx = await Fixture(primary, backup);

        var result = await RunAsync(fx, "hi");

        Assert.AreEqual("from backup", result.Reply);
        Assert.AreEqual(3, primary.Calls, "the first try and two retries");
        var fallback = fx.Events.OfType<ModelFallback>().Single();
        Assert.AreEqual(("test", "backup", "unavailable"), (fallback.From, fallback.To, fallback.Reason));
        StringAssert.Contains(result.Outcome, "Fallback model 'backup' answered in place of 'test', which was unavailable.");

        var byModel = await fx.Store.GetUsageTotalsAsync(Start.AddYears(-1), byModel: true);
        var row = byModel.Single();
        Assert.AreEqual(("backup", 1L, 1L), (row.Model, row.Calls, row.FallbackCalls));
        Assert.AreEqual("from backup", (await fx.Store.GetMessagesAsync("s1")).Last().Message.Text);
    }

    [TestMethod]
    public async Task ARateLimit_PausesTheModelForItsRetryAfter_AndMovesOnAtOnce()
    {
        var time = new ManualTime(Start);
        var primary = new FlakyChatClient(Status(429, "rate_limit_error", TimeSpan.FromSeconds(60)));
        primary.Then.Reply(Answer("primary again"));
        var backup = new ScriptedChatClient().Reply(Answer("one")).Reply(Answer("two"));
        using var fx = await Fixture(primary, backup, time: time);

        Assert.AreEqual("one", (await RunAsync(fx, "first")).Reply);
        Assert.AreEqual(1, primary.Calls, "no retry on a throttled model while another can answer");

        Assert.AreEqual("two", (await RunAsync(fx, "second", "s2")).Reply);
        Assert.AreEqual(1, primary.Calls, "still paused: a second session goes straight to the fallback");
        StringAssert.Contains(fx.Events.OfType<ModelFallback>().Last().Reason, "rate limited");

        time.Now = Start.AddSeconds(61);
        Assert.AreEqual("primary again", (await RunAsync(fx, "third", "s3")).Reply);
    }

    [TestMethod]
    public async Task OutOfQuota_HoldsTheModelForTheCooldown()
    {
        var time = new ManualTime(Start);
        var primary = new FlakyChatClient(Status(400, "Your credit balance is too low to access the Anthropic API."));
        primary.Then.Reply(Answer("back"));
        var backup = new ScriptedChatClient().Reply(Answer("one")).Reply(Answer("two"));
        using var fx = await Fixture(primary, backup, time: time);

        await RunAsync(fx, "first");
        await RunAsync(fx, "second", "s2");
        Assert.AreEqual(1, primary.Calls, "no retry, and held for the cooldown");

        time.Now = Start.AddMinutes(6);
        Assert.AreEqual("back", (await RunAsync(fx, "third", "s3")).Reply);
    }

    [TestMethod]
    public async Task AnUnknownError_FailsTheRun_WithoutAFallback()
    {
        var primary = new FlakyChatClient(Status(400, "prompt is too long: 250000 tokens > 200000 maximum"));
        var backup = new ScriptedChatClient();
        using var fx = await Fixture(primary, backup);

        var result = await RunAsync(fx, "hi");

        StringAssert.Contains(result.Error, "prompt is too long");
        Assert.AreEqual(1, primary.Calls);
        Assert.IsEmpty(backup.Requests);
    }

    [TestMethod]
    public async Task APricedFallback_IsSkipped_WhenTheSpendCapStopsIt()
    {
        var primary = new FlakyChatClient(Status(401, "invalid x-api-key"));
        var backup = new ScriptedChatClient();
        using var fx = await Fixture(primary, backup, Options(maxSpend: 0), backupPrice: new ModelPrice(1, 1));

        var result = await RunAsync(fx, "hi");

        Assert.IsNotNull(result.Error);
        Assert.IsEmpty(backup.Requests);
    }

    [TestMethod]
    public async Task AFallbackWithTooSmallAContextWindow_IsSkipped()
    {
        var primary = new FlakyChatClient(Status(503), Status(503), Status(503));
        var backup = new ScriptedChatClient();
        using var fx = await Fixture(primary, backup, backupWindow: 10);

        var result = await RunAsync(fx, "hi");

        StringAssert.Contains(result.Error, "503");
        Assert.IsEmpty(backup.Requests);
    }

    [TestMethod]
    public async Task WithNoFallback_TheLastErrorIsTheRunsError()
    {
        var primary = new FlakyChatClient(Status(503, "Service Unavailable"), Status(503, "Service Unavailable"));
        using var fx = await new KernelFixture(client: primary, options: Options(retries: 1)).InitAsync();

        await fx.RunAsync("hi");

        StringAssert.Contains(fx.Events.OfType<RunFailed>().Single().Message, "503");
        Assert.AreEqual(2, primary.Calls);
    }

    [TestMethod]
    [DataRow(503, "", ModelErrorKind.Transient)]
    [DataRow(529, "overloaded_error", ModelErrorKind.Transient)]
    [DataRow(429, "rate_limit_error", ModelErrorKind.RateLimited)]
    [DataRow(429, "insufficient_quota", ModelErrorKind.QuotaExhausted)]
    [DataRow(400, "You have reached your specified API usage limits", ModelErrorKind.QuotaExhausted)]
    [DataRow(402, "", ModelErrorKind.QuotaExhausted)]
    [DataRow(401, "", ModelErrorKind.HardError)]
    [DataRow(404, "model not found", ModelErrorKind.HardError)]
    [DataRow(400, "content_filter", ModelErrorKind.ContentFilter)]
    [DataRow(400, "maximum context length exceeded", ModelErrorKind.Unknown)]
    public void ProviderErrors_AreClassifiedByStatusAndBody(int status, string body, ModelErrorKind kind)
    {
        // Wrapped, as an SDK may wrap what its HTTP client throws.
        var wrapped = new InvalidOperationException("SDK failure", Status(status, body));
        Assert.AreEqual(kind, ModelErrors.Classify(wrapped).Kind);
    }

    [TestMethod]
    public void ErrorsWithNoResponse_AreTransient()
    {
        Assert.AreEqual(ModelErrorKind.Transient, ModelErrors.Classify(new HttpRequestException("connection refused")).Kind);
        Assert.AreEqual(ModelErrorKind.Transient, ModelErrors.Classify(new TaskCanceledException("timed out")).Kind);
        Assert.AreEqual(ModelErrorKind.Transient, ModelErrors.Classify(new Exception("stream error: overloaded_error")).Kind);
        Assert.AreEqual(ModelErrorKind.Unknown, ModelErrors.Classify(new InvalidOperationException("no more steps")).Kind);
    }

    /// <summary>Throws the given errors, one per call, then plays <see cref="Then"/>.</summary>
    private sealed class FlakyChatClient(params Exception[] failures) : IChatClient
    {
        private readonly Queue<Exception> _failures = new(failures);

        public ScriptedChatClient Then { get; } = new();

        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Then.GetResponseAsync(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return _failures.TryDequeue(out var failure)
                ? throw failure
                : Then.GetStreamingResponseAsync(messages, options, cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
