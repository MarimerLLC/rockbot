using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.AI;

namespace RockBot.Kernel.Tests;

[TestClass]
public sealed class KernelDiagnosticsTests
{
    [TestMethod]
    public async Task ARun_IsTracedWithGenAiSpans_AndItsToolCallIsCounted()
    {
        var spans = new ConcurrentBag<Activity>();
        using var tracing = new ActivityListener
        {
            ShouldListenTo = s => s.Name == KernelDiagnostics.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Add,
        };
        ActivitySource.AddActivityListener(tracing);

        // Other tests run turns at the same time: count only this test's tool.
        var calls = new ConcurrentBag<(string Instrument, IReadOnlyDictionary<string, object?> Tags)>();
        var promptSizes = new ConcurrentBag<long>();
        var durations = new ConcurrentBag<double>();
        using var metrics = new MeterListener();
        metrics.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == KernelDiagnostics.Name)
                listener.EnableMeasurementEvents(instrument);
        };
        metrics.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var map = new Dictionary<string, object?>();
            foreach (var tag in tags)
                map[tag.Key] = tag.Value;
            if (map.GetValueOrDefault("gen_ai.tool.name") as string == "telemetry_probe")
                calls.Add((instrument.Name, map));
            if (instrument.Name == "rockbot.model.prompt.size")
                promptSizes.Add(value);
        });
        metrics.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
        {
            if (instrument.Name == "gen_ai.client.operation.duration")
                durations.Add(value);
        });
        metrics.Start();

        var probe = AIFunctionFactory.Create(() => "ok", "telemetry_probe", "Answers ok.");
        var model = new ScriptedChatClient().CallTool("c1", "telemetry_probe", []).ReplyText("Done.");
        using var fx = await new KernelFixture(model, [probe]).InitAsync();

        await fx.RunAsync("probe");

        var tool = spans.Single(s => s.OperationName == "execute_tool telemetry_probe");
        Assert.AreEqual("c1", tool.GetTagItem("gen_ai.tool.call.id"));
        var run = spans.Single(s => s.OperationName == "invoke_agent rockbot" && s.TraceId == tool.TraceId);
        Assert.AreEqual(run.SpanId, tool.ParentSpanId, "the tool call is a child of its run");
        Assert.AreEqual("completed", run.GetTagItem("rockbot.run.outcome"));
        Assert.AreEqual("s1", run.GetTagItem("gen_ai.conversation.id"));
        Assert.AreEqual(2, spans.Count(s => s.OperationName == "chat test" && s.TraceId == tool.TraceId), "one span per model call");
        Assert.AreEqual("ok", calls.Single(c => c.Instrument == "rockbot.tool.calls").Tags["rockbot.tool.outcome"]);
        // Other runs record these too; each of ours must be sane: a prompt has tokens, a call takes under a minute here.
        Assert.IsTrue(promptSizes.Any(s => s > 0), "prompt sizes are recorded");
        Assert.IsTrue(durations.Count > 0 && durations.All(d => d is >= 0 and < 60), "model call durations are in seconds");
    }
}
