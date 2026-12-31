using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.AI;
using RockBot.Kernel.Store;

namespace RockBot.Kernel;

/// <summary>
/// The kernel's traces and metrics. Model calls, tool calls and runs follow the OpenTelemetry GenAI
/// conventions (<c>gen_ai.*</c>: <c>invoke_agent</c>, <c>chat</c> and <c>execute_tool</c> spans, token
/// usage and call duration), so generic GenAI dashboards read them; what is RockBot's own (sessions,
/// runs, the model alias, cost) is <c>rockbot.*</c>. Durations are in seconds. BCL
/// <see cref="ActivitySource"/> and <see cref="Meter"/> cost nothing until something listens
/// (RockBot.Telemetry, when <c>Telemetry:Enabled</c> is set).
/// </summary>
public static class KernelDiagnostics
{
    public const string Name = "RockBot.Kernel";

    public static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);

    // Explicit buckets: the SDK's defaults (up to 10,000) fit neither token counts nor long runs.
    // Declared before the instruments that use them: static fields initialize in order.
    private static readonly IReadOnlyList<long> TokenBuckets =
        [1, 4, 16, 64, 256, 1_024, 4_096, 16_384, 65_536, 262_144, 1_048_576, 4_194_304, 16_777_216];
    private static readonly IReadOnlyList<double> CallBuckets =
        [0.01, 0.02, 0.04, 0.08, 0.16, 0.32, 0.64, 1.28, 2.56, 5.12, 10.24, 20.48, 40.96, 81.92, 163.84, 327.68, 655.36];
    private static readonly IReadOnlyList<double> RunBuckets =
        [0.5, 1, 2.5, 5, 10, 30, 60, 120, 300, 600, 1_200, 1_800, 3_600];
    private static readonly IReadOnlyList<long> CountBuckets = [0, 1, 2, 4, 8, 16, 32, 64, 128, 256];

    // GenAI semantic conventions (gen_ai.client.*), plus rockbot.model (the alias) and rockbot.session.kind.
    private static readonly Histogram<long> TokenUsage = Meter.CreateHistogram("gen_ai.client.token.usage", "{token}",
        "Tokens per model call, by gen_ai.token.type (input, output, cached_input, cache_write)", tags: null,
        new InstrumentAdvice<long> { HistogramBucketBoundaries = TokenBuckets });
    private static readonly Histogram<double> CallDuration = Seconds("gen_ai.client.operation.duration", "Duration of model calls", CallBuckets);

    private static readonly Counter<double> Cost = Meter.CreateCounter<double>("rockbot.model.cost", "{USD}",
        "Estimated cost of model calls (zero for a model with no price)");
    private static readonly Histogram<long> PromptSize = Meter.CreateHistogram("rockbot.model.prompt.size", "{token}",
        "Estimated size of the prompt sent at each loop step, as the compactor counts it", tags: null,
        new InstrumentAdvice<long> { HistogramBucketBoundaries = TokenBuckets });

    private static readonly Counter<long> Runs = Meter.CreateCounter<long>("rockbot.runs", "{run}",
        "Runs ended, by rockbot.session.kind, rockbot.model and rockbot.run.outcome (completed, stopped, failed, cancelled)");
    private static readonly UpDownCounter<long> RunsActive = Meter.CreateUpDownCounter<long>("rockbot.runs.active", "{run}", "Runs working now");
    private static readonly Histogram<double> RunDuration = Seconds("rockbot.run.duration", "Duration of runs", RunBuckets);
    private static readonly Histogram<long> RunModelCalls = Meter.CreateHistogram("rockbot.run.model_calls", "{call}", "Model calls per run",
        tags: null, new InstrumentAdvice<long> { HistogramBucketBoundaries = CountBuckets });
    private static readonly Histogram<long> RunToolCalls = Meter.CreateHistogram("rockbot.run.tool_calls", "{call}", "Tool calls per run",
        tags: null, new InstrumentAdvice<long> { HistogramBucketBoundaries = CountBuckets });
    private static readonly Histogram<long> RunTokens = Meter.CreateHistogram("rockbot.run.tokens", "{token}",
        "Tokens per run, all its model calls, by gen_ai.token.type", tags: null, new InstrumentAdvice<long> { HistogramBucketBoundaries = TokenBuckets });

    private static readonly Counter<long> ToolCalls = Meter.CreateCounter<long>("rockbot.tool.calls", "{call}",
        "Tool calls, by gen_ai.tool.name and rockbot.tool.outcome (ok, error)");
    private static readonly Histogram<double> ToolDuration = Seconds("rockbot.tool.duration", "Duration of tool calls", CallBuckets);

    private static readonly Counter<long> Spawns = Meter.CreateCounter<long>("rockbot.spawns", "{run}", "Background runs started with spawn");
    private static readonly Counter<long> Compactions = Meter.CreateCounter<long>("rockbot.compactions", "{compaction}",
        "Session histories compacted, by rockbot.compaction.outcome (done, skipped, failed)");

    private static Histogram<double> Seconds(string name, string description, IReadOnlyList<double> buckets) =>
        Meter.CreateHistogram(name, "s", description, tags: null, new InstrumentAdvice<double> { HistogramBucketBoundaries = buckets });

    /// <summary>A <c>spawn</c> started a background run.</summary>
    public static void Spawned(string alias) => Spawns.Add(1, new KeyValuePair<string, object?>("rockbot.model", alias));

    /// <summary>A compaction was tried: <c>done</c>, <c>skipped</c> (nothing to gain) or <c>failed</c>.</summary>
    public static void Compacted(string alias, string outcome) =>
        Compactions.Add(1, new("rockbot.model", alias), new("rockbot.compaction.outcome", outcome));

    /// <summary>Starts a run's span (<c>invoke_agent</c>) and its totals; end it with <see cref="RunMetrics.End"/>.</summary>
    public static RunMetrics StartRun(SessionInfo session, string runId)
    {
        var activity = Source.StartActivity("invoke_agent rockbot");
        activity?.SetTag("gen_ai.operation.name", "invoke_agent");
        activity?.SetTag("gen_ai.agent.name", "rockbot");
        activity?.SetTag("gen_ai.conversation.id", session.Id);
        activity?.SetTag("rockbot.session.kind", session.Kind);
        activity?.SetTag("rockbot.run.id", runId);
        activity?.SetTag("rockbot.model", session.Model);
        RunsActive.Add(1, new KeyValuePair<string, object?>("rockbot.session.kind", session.Kind));
        return new RunMetrics(session, activity);
    }

    /// <summary>Starts a model call's span (<c>chat</c>).</summary>
    public static Activity? StartModelCall(ModelEntry model, string? fallbackFor = null)
    {
        var activity = Source.StartActivity($"chat {model.Alias}", ActivityKind.Client);
        activity?.SetTag("gen_ai.operation.name", "chat");
        activity?.SetTag("rockbot.model", model.Alias);
        activity?.SetTag("rockbot.model.fallback_for", fallbackFor);
        return activity;
    }

    /// <summary>
    /// Records one model call: its tokens and cost, its duration (from
    /// <paramref name="started"/>, a <see cref="Stopwatch"/> timestamp) and, for a loop step, its prompt size.
    /// </summary>
    public static void ModelCalled(
        RunMetrics? run, ModelEntry model, ChatResponse response, double cost, Activity? activity = null, long? started = null,
        int? promptTokens = null)
    {
        var usage = response.Usage;
        long input = usage?.InputTokenCount ?? 0, output = usage?.OutputTokenCount ?? 0, cached = usage?.CachedInputTokenCount ?? 0;
        var write = usage?.AdditionalCounts?.TryGetValue(ModelPrice.CacheWriteKey, out var w) == true ? w : 0;
        var tags = new TagList
        {
            { "gen_ai.operation.name", "chat" },
            { "gen_ai.response.model", response.ModelId },
            { "rockbot.model", model.Alias },
            { "rockbot.session.kind", run?.SessionKind },
        };
        Tokens(TokenUsage, tags, input, output, cached, write);
        Cost.Add(cost, tags);
        if (started is { } start)
            CallDuration.Record(Stopwatch.GetElapsedTime(start).TotalSeconds, tags);
        if (promptTokens is { } prompt)
            PromptSize.Record(prompt, tags);
        if (activity is not null)
        {
            activity.SetTag("gen_ai.response.model", response.ModelId);
            activity.SetTag("gen_ai.response.finish_reasons", response.FinishReason is { } finish ? new[] { finish.Value } : null);
            activity.SetTag("gen_ai.usage.input_tokens", input);
            activity.SetTag("gen_ai.usage.output_tokens", output);
            activity.SetTag("gen_ai.usage.cache_read.input_tokens", cached);
            activity.SetTag("rockbot.model.cost", cost);
        }
        run?.ModelCalled(input, output, cached, write);
    }

    private static void Tokens(Histogram<long> histogram, TagList tags, long input, long output, long cached, long write)
    {
        foreach (var (type, count) in new[] { ("input", input), ("output", output), ("cached_input", cached), ("cache_write", write) })
        {
            var typed = tags;
            typed.Add("gen_ai.token.type", type);
            histogram.Record(count, typed);
        }
    }

    /// <summary>Starts a tool call's span (<c>execute_tool</c>).</summary>
    public static Activity? StartTool(string name, string callId)
    {
        var activity = Source.StartActivity($"execute_tool {name}");
        activity?.SetTag("gen_ai.operation.name", "execute_tool");
        activity?.SetTag("gen_ai.tool.name", name);
        activity?.SetTag("gen_ai.tool.call.id", callId);
        return activity;
    }

    /// <summary>Records a tool call that started at <paramref name="started"/> (a <see cref="Stopwatch"/> timestamp).</summary>
    public static void ToolCalled(RunMetrics run, Activity? activity, string name, bool ok, long started)
    {
        var outcome = ok ? "ok" : "error";
        var tags = new TagList { { "gen_ai.tool.name", name }, { "rockbot.tool.outcome", outcome }, { "rockbot.session.kind", run.SessionKind } };
        ToolCalls.Add(1, tags);
        ToolDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
        if (!ok)
            activity?.SetStatus(ActivityStatusCode.Error);
        run.ToolCalled();
    }

    /// <summary>One run's totals across its model and tool calls, and its span.</summary>
    public sealed class RunMetrics(SessionInfo session, Activity? activity)
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private long _input, _output, _cached, _write, _modelCalls, _toolCalls;

        public string SessionKind { get; } = session.Kind;

        internal void ModelCalled(long input, long output, long cached, long write)
        {
            Interlocked.Add(ref _input, input);
            Interlocked.Add(ref _output, output);
            Interlocked.Add(ref _cached, cached);
            Interlocked.Add(ref _write, write);
            Interlocked.Increment(ref _modelCalls);
        }

        internal void ToolCalled() => Interlocked.Increment(ref _toolCalls);

        /// <summary>
        /// Records the run's end: <c>completed</c>, <c>stopped</c> (a cap ended it), <c>failed</c> or
        /// <c>cancelled</c> (the kernel stopped; the run resumes on the next start).
        /// </summary>
        public void End(string outcome)
        {
            var tags = new TagList { { "rockbot.session.kind", SessionKind }, { "rockbot.model", session.Model } };
            RunsActive.Add(-1, new KeyValuePair<string, object?>("rockbot.session.kind", SessionKind));
            RunDuration.Record(Stopwatch.GetElapsedTime(_started).TotalSeconds, tags);
            RunModelCalls.Record(_modelCalls, tags);
            RunToolCalls.Record(_toolCalls, tags);
            Tokens(RunTokens, tags, _input, _output, _cached, _write);
            tags.Add("rockbot.run.outcome", outcome);
            Runs.Add(1, tags);
            activity?.SetTag("rockbot.run.outcome", outcome);
            activity?.SetTag("gen_ai.usage.input_tokens", _input);
            activity?.SetTag("gen_ai.usage.output_tokens", _output);
            if (outcome == "failed")
                activity?.SetStatus(ActivityStatusCode.Error);
            activity?.Dispose();
        }
    }
}
