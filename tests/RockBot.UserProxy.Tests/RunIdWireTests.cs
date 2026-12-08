using System.Text;
using System.Text.Json;
using RockBot.Messaging;

namespace RockBot.UserProxy.Tests;

/// <summary>
/// #920: the agent and the proxy are deployed separately, so for one release the run id travels
/// under its new name <c>runId</c> and its old name <c>taskId</c>, and either is read.
/// </summary>
[TestClass]
public class RunIdWireTests
{
    [TestMethod]
    public void ReplySource_FromOlderAgent_ReadsTaskIdAsRunId()
    {
        var reply = Read<ReplySource>("""{"kind":"subagent","taskId":"t1"}""");

        Assert.AreEqual("t1", reply.RunId);
    }

    [TestMethod]
    public void ReplySource_IsWrittenUnderBothNames()
    {
        using var json = Write(ReplySource.Worker("w1"));

        Assert.AreEqual("w1", json.RootElement.GetProperty("runId").GetString());
        Assert.AreEqual("w1", json.RootElement.GetProperty("taskId").GetString(), "an older proxy reads taskId");
    }

    [TestMethod]
    public void ActiveStatusResponse_FromOlderAgent_ReadsTaskIdAsRunId()
    {
        var status = Read<ActiveStatusResponse>("""
            {"subagents":[{"taskId":"s1","description":"research","startedAt":"2026-12-08T10:00:00+00:00"}],
             "isProcessing":false,
             "work":[{"taskId":"w1","kind":"worker","description":"summarize","startedAt":"2026-12-08T10:00:00+00:00"}]}
            """);

        Assert.AreEqual("s1", status.Subagents.Single().RunId);
        Assert.AreEqual("w1", status.Work!.Single().RunId);
    }

    [TestMethod]
    public void ActiveStatusResponse_IsWrittenUnderBothNames()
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
        Assert.AreEqual("s1", subagent.GetProperty("taskId").GetString());
        Assert.AreEqual("w1", work.GetProperty("runId").GetString());
        Assert.AreEqual("w1", work.GetProperty("taskId").GetString());
    }

    private static T Read<T>(string json) =>
        MessageEnvelope.Create(typeof(T).FullName!, Encoding.UTF8.GetBytes(json), "older-build").GetPayload<T>()!;

    private static JsonDocument Write<T>(T payload) => JsonDocument.Parse(payload.ToEnvelope(source: "test").Body);
}
