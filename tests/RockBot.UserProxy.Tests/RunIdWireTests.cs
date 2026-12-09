using System.Text;
using System.Text.Json;
using RockBot.Messaging;

namespace RockBot.UserProxy.Tests;

/// <summary>
/// #920 renamed the run id's wire name from <c>taskId</c> to <c>runId</c> and kept both for one
/// release; #929 dropped the old name. Only <c>runId</c> is written or read.
/// </summary>
[TestClass]
public class RunIdWireTests
{
    [TestMethod]
    public void ReplySource_WithOnlyTheOldName_HasNoRunId()
    {
        var reply = Read<ReplySource>("""{"kind":"subagent","taskId":"t1"}""");

        Assert.IsNull(reply.RunId);
    }

    [TestMethod]
    public void ReplySource_IsWrittenAsRunIdOnly()
    {
        using var json = Write(ReplySource.Worker("w1"));

        Assert.AreEqual("w1", json.RootElement.GetProperty("runId").GetString());
        Assert.IsFalse(json.RootElement.TryGetProperty("taskId", out _));
    }

    [TestMethod]
    public void ActiveStatusResponse_WithOnlyTheOldName_HasNoRunIds()
    {
        var status = Read<ActiveStatusResponse>("""
            {"subagents":[{"taskId":"s1","description":"research","startedAt":"2026-12-08T10:00:00+00:00"}],
             "isProcessing":false,
             "work":[{"taskId":"w1","kind":"worker","description":"summarize","startedAt":"2026-12-08T10:00:00+00:00"}]}
            """);

        Assert.AreEqual(string.Empty, status.Subagents.Single().RunId);
        Assert.AreEqual(string.Empty, status.Work!.Single().RunId);
    }

    [TestMethod]
    public void ActiveStatusResponse_IsWrittenAsRunIdOnly()
    {
        var at = DateTimeOffset.UtcNow;
        using var json = Write(new ActiveStatusResponse
        {
            Subagents = [new ActiveSubagentInfo { RunId = "s1", Description = "research", StartedAt = at }],
            IsProcessing = false,
            Work = [new ActiveWorkItem { RunId = "w1", Kind = ReplySourceKind.Worker, Description = "summarize", StartedAt = at }],
        });

        var subagent = json.RootElement.GetProperty("subagents")[0];
        var work = json.RootElement.GetProperty("work")[0];
        Assert.AreEqual("s1", subagent.GetProperty("runId").GetString());
        Assert.IsFalse(subagent.TryGetProperty("taskId", out _));
        Assert.AreEqual("w1", work.GetProperty("runId").GetString());
        Assert.IsFalse(work.TryGetProperty("taskId", out _));
    }

    private static T Read<T>(string json) =>
        MessageEnvelope.Create(typeof(T).FullName!, Encoding.UTF8.GetBytes(json), "older-build").GetPayload<T>()!;

    private static JsonDocument Write<T>(T payload) => JsonDocument.Parse(payload.ToEnvelope(source: "test").Body);
}
