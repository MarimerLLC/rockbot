using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Messaging;

namespace RockBot.Host.Tests;

/// <summary>
/// #920: a subagent's "task id" became its "run id". Since #929 bus messages carry only the new
/// name; stored conversation turns still read the old one (but no longer write it), and relay
/// turns written with the old wording are still recognised.
/// </summary>
[TestClass]
public class RunIdCompatibilityTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow;

    // ── Bus messages ─────────────────────────────────────────────────────────

    [TestMethod]
    public void SubagentResultMessage_WithOnlyTheOldName_HasNoRunId()
    {
        // #929: taskId is no longer read. The result handler dead-letters a message with no run id.
        var old = Envelope<SubagentResultMessage>("""
            {"taskId":"abc123","subagentSessionId":"subagent-abc123","primarySessionId":"s1",
             "output":"done","isSuccess":true,"timestamp":"2026-12-08T10:00:00+00:00"}
            """);

        var message = old.GetPayload<SubagentResultMessage>()!;

        Assert.AreEqual(string.Empty, message.RunId);
    }

    [TestMethod]
    public void SubagentResultMessage_IsWrittenAsRunIdOnly()
    {
        var envelope = new SubagentResultMessage
        {
            RunId = "abc123", SubagentSessionId = "subagent-abc123", PrimarySessionId = "s1",
            Output = "done", IsSuccess = true, Timestamp = At,
        }.ToEnvelope<SubagentResultMessage>(source: "test");

        using var json = JsonDocument.Parse(envelope.Body);
        Assert.AreEqual("abc123", json.RootElement.GetProperty("runId").GetString());
        Assert.IsFalse(json.RootElement.TryGetProperty("taskId", out _), "the old name is no longer written");
        Assert.AreEqual("abc123", envelope.GetPayload<SubagentResultMessage>()!.RunId, "round trip");
    }

    [TestMethod]
    public void SubagentProgressMessage_WithOnlyTheOldName_HasNoRunId()
    {
        var old = Envelope<SubagentProgressMessage>("""
            {"taskId":"w1","subagentSessionId":"worker-w1","primarySessionId":"s1",
             "message":"halfway","timestamp":"2026-12-08T10:00:00+00:00","kind":"worker"}
            """);

        Assert.AreEqual(string.Empty, old.GetPayload<SubagentProgressMessage>()!.RunId);
    }

    [TestMethod]
    public void SubagentProgressMessage_IsWrittenAsRunIdOnly()
    {
        var envelope = new SubagentProgressMessage
        {
            RunId = "w1", SubagentSessionId = "worker-w1", PrimarySessionId = "s1",
            Message = "halfway", Timestamp = At,
        }.ToEnvelope<SubagentProgressMessage>(source: "test");

        using var json = JsonDocument.Parse(envelope.Body);
        Assert.AreEqual("w1", json.RootElement.GetProperty("runId").GetString());
        Assert.IsFalse(json.RootElement.TryGetProperty("taskId", out _), "the old name is no longer written");
    }

    // ── Stored conversation turns ────────────────────────────────────────────

    [TestMethod]
    public async Task ConversationTurnSource_StoredByAnOlderBuild_KeepsItsRunId()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rockbot-runid-{Guid.NewGuid():N}");
        try
        {
            var file = Path.Combine(dir, "conversations", "s1.json");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, $$$"""
                [{"role":"user","content":"[Subagent task abc completed]: done","timestamp":"{{{At:O}}}",
                  "agentName":"subagent-abc","source":{"kind":"subagent","taskId":"abc"}}]
                """);

            var memory = CreateMemory(dir);
            await memory.StartAsync(CancellationToken.None);

            var turn = (await memory.GetTurnsAsync("s1")).Single();
            Assert.AreEqual("abc", turn.Source?.RunId);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public async Task ConversationTurnSource_IsStoredAsRunIdOnly()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rockbot-runid-{Guid.NewGuid():N}");
        try
        {
            var memory = CreateMemory(dir);
            await memory.AddTurnAsync("s1", new ConversationTurn("user", "[Subagent run abc completed]: done", At)
            {
                AgentName = "subagent-abc",
                Source = new ConversationTurnSource("subagent", "abc"),
            });

            var stored = await File.ReadAllTextAsync(Path.Combine(dir, "conversations", "s1.json"));
            StringAssert.Contains(stored, "\"runId\":\"abc\"");
            Assert.IsFalse(stored.Contains("taskId", StringComparison.Ordinal), "#929: the old name is read, never written");

            var restored = CreateMemory(dir);
            await restored.StartAsync(CancellationToken.None);
            Assert.AreEqual("abc", (await restored.GetTurnsAsync("s1")).Single().Source?.RunId, "round trip");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // ── Relay-turn wording ───────────────────────────────────────────────────

    [TestMethod]
    public async Task ConversationTurnSource_WithoutARunId_WritesNeitherName()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rockbot-runid-{Guid.NewGuid():N}");
        try
        {
            var memory = CreateMemory(dir);
            await memory.AddTurnAsync("s1", new ConversationTurn("assistant", "hi", At)
            {
                Source = new ConversationTurnSource("primary"),
            });

            var stored = await File.ReadAllTextAsync(Path.Combine(dir, "conversations", "s1.json"));
            Assert.IsFalse(stored.Contains("taskId", StringComparison.Ordinal), stored);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("[Subagent run abc completed]: done")]
    [DataRow("[Subagent task abc completed]: done")]
    public void RelayTurn_InEitherWording_IsClassifiedAsSubagentRelay(string text)
    {
        var categories = ContextCategorizer.Classify(
        [
            new(ChatRole.System, "prompt"),
            new(ChatRole.User, text),
            new(ChatRole.Assistant, "relayed"),
            new(ChatRole.User, "thanks"),
        ]);

        Assert.AreEqual(ContextCategory.SubagentRelay, categories[1]);
    }

    private static MessageEnvelope Envelope<T>(string json) => MessageEnvelope.Create(
        messageType: typeof(T).FullName!, body: System.Text.Encoding.UTF8.GetBytes(json), source: "older-build");

    private static FileConversationMemory CreateMemory(string profileDir)
    {
        var convOptions = Options.Create(new ConversationMemoryOptions { BasePath = "conversations" });
        return new FileConversationMemory(
            new InMemoryConversationMemory(convOptions, NullLogger<InMemoryConversationMemory>.Instance),
            convOptions,
            Options.Create(new AgentProfileOptions { BasePath = profileDir }),
            NullLogger<FileConversationMemory>.Instance);
    }
}
