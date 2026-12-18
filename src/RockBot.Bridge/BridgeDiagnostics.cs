using System.Diagnostics;
using System.Diagnostics.Metrics;
using RockBot.Bridge.Mcp;

namespace RockBot.Bridge;

/// <summary>
/// The bridge's metrics: calls through the gateway to MCP servers and A2A agents, and the approval
/// gate. Durations in seconds. Model calls pass through as HTTP, which the HttpClient metrics count.
/// Free until RockBot.Telemetry listens (<c>Telemetry:Enabled</c>).
/// </summary>
public static class BridgeDiagnostics
{
    public const string Name = "RockBot.Bridge";

    private static readonly Meter Meter = new(Name);

    private static readonly IReadOnlyList<double> Buckets =
        [0.01, 0.02, 0.04, 0.08, 0.16, 0.32, 0.64, 1.28, 2.56, 5.12, 10.24, 20.48, 40.96, 81.92, 163.84, 327.68, 655.36];

    private static readonly Counter<long> Calls = Meter.CreateCounter<long>("rockbot.bridge.calls", "{call}",
        "Calls through the gateway, by rockbot.target.kind (mcp, a2a), rockbot.target.name, rockbot.target.tool, " +
        "rockbot.caller (host, sandbox, bridge) and rockbot.call.outcome (ok, waiting-for-approval or the error)");
    private static readonly Histogram<double> CallDuration = Meter.CreateHistogram("rockbot.bridge.call.duration", "s",
        "Duration of calls through the gateway", tags: null, new InstrumentAdvice<double> { HistogramBucketBoundaries = Buckets });
    private static readonly Counter<long> Approvals = Meter.CreateCounter<long>("rockbot.bridge.approvals", "{approval}",
        "The approval gate, by rockbot.approval.event (requested, approved, rejected, expired)");

    /// <summary>Records a call through the gateway that started at <paramref name="started"/> (a <see cref="Stopwatch"/> timestamp).</summary>
    public static void Called(string? target, string? tool, bool agent, string caller, McpCallResponse response, long started)
    {
        var outcome = response.IsError ? response.Error ?? "error" : "ok";
        var tags = new TagList
        {
            { "rockbot.target.kind", agent ? "a2a" : "mcp" },
            { "rockbot.target.name", target },
            { "rockbot.target.tool", tool },
            { "rockbot.caller", caller },
            { "rockbot.call.outcome", outcome },
        };
        Calls.Add(1, tags);
        CallDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
        if (outcome == "waiting-for-approval")
            Approval("requested");
        Activity.Current?.SetTag("rockbot.call.outcome", outcome);
    }

    /// <summary>An approval event (<paramref name="count"/> at once for expiries).</summary>
    public static void Approval(string @event, long count = 1) =>
        Approvals.Add(count, new KeyValuePair<string, object?>("rockbot.approval.event", @event));
}
