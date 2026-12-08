using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.Host.Tests;

/// <summary>
/// #922 renamed scheduled tasks to schedules. What the previous release left behind still works:
/// the store's file and field names, a fire in flight under the old message type, autonomy rules
/// naming the old tools, introspection read by an older client, and the old configuration keys.
/// </summary>
[TestClass]
public class ScheduleRenameCompatibilityTests
{
    private string _tempDir = null!;

    [TestInitialize]
    public void Setup() =>
        _tempDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"rockbot-922-{Guid.NewGuid():N}")).FullName;

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // ── The store keeps its on-disk names ───────────────────────────────────

    [TestMethod]
    public async Task Store_ReadsAFileWrittenBeforeTheRename_AndWritesTheSameFieldNames()
    {
        var path = Path.Combine(_tempDir, "scheduled-tasks.json");
        await File.WriteAllTextAsync(path, """
            [{
              "name": "heartbeat-patrol",
              "cronExpression": "0 */4 * * *",
              "description": "patrol",
              "createdAt": "2026-01-01T00:00:00+00:00",
              "isSystemTask": true,
              "directive": "checklist",
              "gate": { "skill": "mail", "resource": "new.json", "mode": "Changed", "maxConsecutiveSkips": 4 }
            }]
            """);
        var store = new FileScheduleStore(path, NullLogger<FileScheduleStore>.Instance);

        var schedule = (await store.GetAsync("heartbeat-patrol"))!;
        Assert.IsTrue(schedule.IsSystem, "isSystemTask still reads");
        Assert.AreEqual("checklist", schedule.Directive);
        Assert.AreEqual(ScheduleGateMode.Changed, schedule.Gate!.Mode);

        await store.UpdateLastFiredAsync("heartbeat-patrol", DateTimeOffset.UtcNow);
        var json = await File.ReadAllTextAsync(path);
        StringAssert.Contains(json, "\"isSystemTask\": true");
        Assert.IsFalse(json.Contains("\"isSystem\":", StringComparison.Ordinal), "the new C# name is not written");
    }

    // ── A fire in flight under the old message type ─────────────────────────

    [TestMethod]
    public void FiredMessage_KeepsItsJsonNames()
    {
        var json = JsonSerializer.Serialize(
            new ScheduleFiredMessage("inbox", "Check mail.", IsSystem: true),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        StringAssert.Contains(json, "\"taskName\":\"inbox\"");
        StringAssert.Contains(json, "\"isSystemTask\":true");
    }

    [TestMethod]
    public async Task AnEnvelopeTypedWithTheOldName_ReachesTheScheduleHandler()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var handler = new RecordingHandler();
        services.AddSingleton(handler);
        services.AddRockBotHost(agent => agent
            .WithIdentity("agent")
            .HandleMessage<ScheduleFiredMessage, ForwardingHandler>()
            .AcceptMessageType<ScheduleFiredMessage>(ScheduleFiredMessage.LegacyMessageType));
        var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<MessageTypeResolver>();

        Assert.AreEqual("RockBot.Host.ScheduledTaskMessage", ScheduleFiredMessage.LegacyMessageType);
        Assert.AreEqual(typeof(ScheduleFiredMessage), resolver.Resolve(ScheduleFiredMessage.LegacyMessageType));
        Assert.AreEqual(typeof(ScheduleFiredMessage), resolver.Resolve(typeof(ScheduleFiredMessage).FullName!));

        // The body the previous release published.
        var body = Encoding.UTF8.GetBytes(
            """{"taskName":"inbox","description":"Check mail.","isSystemTask":true,"clientCapabilities":0}""");
        var envelope = MessageEnvelope.Create(ScheduleFiredMessage.LegacyMessageType, body, source: "agent");
        using var scope = provider.CreateScope();
        var context = new MessageHandlerContext
        {
            Envelope = envelope,
            Agent = provider.GetRequiredService<AgentIdentity>(),
            Services = scope.ServiceProvider,
            CancellationToken = CancellationToken.None,
        };

        await resolver.GetDispatch(envelope.MessageType)!(envelope, scope.ServiceProvider, context, NullLogger.Instance);

        Assert.AreEqual(MessageResult.Ack, context.Result);
        Assert.AreEqual("inbox", handler.Received?.ScheduleName);
        Assert.IsTrue(handler.Received?.IsSystem);
    }

    // ── Autonomy rules naming the old tools ─────────────────────────────────

    [TestMethod]
    [DataRow("schedule_task")]
    [DataRow("create_schedule")]
    [DataRow("schedule_*")]
    public void ARuleForTheOldName_StillMatchesTheNewTool(string ruleTool)
    {
        var rule = new ActionRule { Id = "r1", Tool = ruleTool, Level = ActionAutonomyLevel.Auto };
        Assert.IsTrue(rule.Matches("create_schedule", ConsequentialActions.AutomationTarget, RunOrigin.UserTurn));
    }

    [TestMethod]
    public void ARuleForTheOldName_DoesNotMatchOtherTools()
    {
        var rule = new ActionRule { Id = "r1", Tool = "schedule_task", Level = ActionAutonomyLevel.Auto };
        Assert.IsFalse(rule.Matches("cancel_schedule", ConsequentialActions.AutomationTarget, RunOrigin.UserTurn));
        Assert.IsFalse(rule.Matches("create_event", "calendar", RunOrigin.UserTurn));
    }

    // ── Introspection read by an older or newer client ──────────────────────

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public void Usage_SendsSchedulesUnderBothNames()
    {
        var usage = new UsageIntrospection { Schedules = [new ScheduleUsageIntrospection { TaskName = "weekly", Runs = 3 }] };

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(usage, Web));
        Assert.AreEqual("weekly", doc.RootElement.GetProperty("schedules")[0].GetProperty("taskName").GetString());
        Assert.AreEqual("weekly", doc.RootElement.GetProperty("scheduledTasks")[0].GetProperty("taskName").GetString());
    }

    [TestMethod]
    public void Usage_FromAnOlderAgent_FillsSchedules()
    {
        var usage = JsonSerializer.Deserialize<UsageIntrospection>(
            """{"scheduledTasks":[{"taskName":"weekly","runs":3}]}""", Web)!;
        Assert.AreEqual("weekly", usage.Schedules.Single().TaskName);

        var both = JsonSerializer.Deserialize<UsageIntrospection>(
            """{"schedules":[{"taskName":"a"}],"scheduledTasks":[{"taskName":"a"}]}""", Web)!;
        Assert.AreEqual(1, both.Schedules.Count);

        var reordered = JsonSerializer.Deserialize<UsageIntrospection>(
            """{"scheduledTasks":[{"taskName":"a"}],"schedules":[{"taskName":"a"}]}""", Web)!;
        Assert.AreEqual(1, reordered.Schedules.Count);
    }

    // ── Configuration keys ──────────────────────────────────────────────────

    private static IConfiguration Bind(Dictionary<string, string?> values)
    {
        var builder = new ConfigurationBuilder().AddInMemoryCollection(values);
        var config = builder.Build();
        var (legacy, _) = LegacyConfigKeys.Resolve(config);
        return builder.AddInMemoryCollection(legacy).Build();
    }

    [TestMethod]
    public void AnOldKey_FillsTheNewOne_AndIsReported()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ScheduledTaskCost:AnomalyMultiplier"] = "5",
            ["Dream:ScheduledTaskEfficiencyEnabled"] = "false",
            ["ModelBehaviors:Models:deepseek:ScheduledTaskResultMode"] = "VerbatimOutput",
            ["SavedResponses:MaxScheduledRunsPerTask"] = "7",
        }).Build();

        var (values, warnings) = LegacyConfigKeys.Resolve(config);

        Assert.AreEqual("5", values["ScheduleCost:AnomalyMultiplier"]);
        Assert.AreEqual("false", values["Dream:ScheduleEfficiencyEnabled"]);
        Assert.AreEqual("VerbatimOutput", values["ModelBehaviors:Models:deepseek:ScheduleResultMode"]);
        Assert.AreEqual("7", values["SavedResponses:MaxRunsPerSchedule"]);
        Assert.AreEqual(4, warnings.Count);
        Assert.IsTrue(warnings.Any(w => w.Contains("'ScheduledTaskCost:AnomalyMultiplier'") && w.Contains("'ScheduleCost:AnomalyMultiplier'")));
    }

    [TestMethod]
    public void TheNewKey_Wins_WhenBothAreSet()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ScheduledTaskCost:AnomalyMultiplier"] = "5",
            ["ScheduleCost:AnomalyMultiplier"] = "4",
        }).Build();

        var (values, warnings) = LegacyConfigKeys.Resolve(config);

        Assert.AreEqual(0, values.Count);
        Assert.AreEqual(0, warnings.Count);
    }

    [TestMethod]
    public void TheOldKeys_BindToTheRenamedOptions()
    {
        var config = Bind(new Dictionary<string, string?>
        {
            ["ScheduledTaskCost:AnomalyMultiplier"] = "5",
            ["Dream:ScheduledTaskEfficiencyEnabled"] = "false",
            ["Dream:ScheduledTaskEfficiencyDirectivePath"] = "custom.md",
            ["SavedResponses:MaxScheduledRunsPerTask"] = "7",
        });

        Assert.AreEqual(5.0, config.GetSection("ScheduleCost").Get<ScheduleCostOptions>()!.AnomalyMultiplier);
        var dream = new DreamOptions();
        config.GetSection("Dream").Bind(dream);
        Assert.IsFalse(dream.ScheduleEfficiencyEnabled);
        Assert.AreEqual("custom.md", dream.ScheduleEfficiencyDirectivePath);
        var saved = new SavedResponseOptions();
        config.GetSection("SavedResponses").Bind(saved);
        Assert.AreEqual(7, saved.MaxRunsPerSchedule);
    }

    [TestMethod]
    [DataRow("ModelBehaviors:Models:deepseek:ScheduledTaskResultMode", "ModelBehaviors:Models:deepseek:ScheduleResultMode")]
    [DataRow("modelbehaviors:models:gpt:scheduledtaskresultmode", "ModelBehaviors:Models:gpt:ScheduleResultMode")]
    [DataRow("ModelBehaviors:BasePath", null)]
    [DataRow("ModelBehaviors:Models:deepseek:x:ScheduledTaskResultMode", null)]
    public void MapKey_MatchesWholeSegments(string key, string? expected) =>
        Assert.AreEqual(expected, LegacyConfigKeys.MapKey(key,
            "ModelBehaviors:Models:*:ScheduledTaskResultMode", "ModelBehaviors:Models:*:ScheduleResultMode"));

    internal sealed class RecordingHandler
    {
        public ScheduleFiredMessage? Received { get; set; }
    }

    internal sealed class ForwardingHandler(RecordingHandler recorder) : IMessageHandler<ScheduleFiredMessage>
    {
        public Task HandleAsync(ScheduleFiredMessage message, MessageHandlerContext context)
        {
            recorder.Received = message;
            return Task.CompletedTask;
        }
    }
}
