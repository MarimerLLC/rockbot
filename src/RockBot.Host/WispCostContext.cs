namespace RockBot.Host;

/// <summary>
/// What a running wisp's LLM requests cost (#933): its LLM steps and the MCP parameter auto-correct
/// call. <c>SpawnWispsExecutor</c> binds a collector around each wisp; <see cref="LlmUsageLedger"/>
/// adds every request recorded while it is bound, charges the request to the wisp's caller's
/// workload (not the LLM step's own session), and counts it among the wisp LLM steps.
/// </summary>
public static class WispCostContext
{
    private static readonly AsyncLocal<Collector?> CurrentCollector = new();

    /// <summary>The collector of the wisp running on this async flow, or null outside one.</summary>
    public static Collector? Current => CurrentCollector.Value;

    /// <summary>
    /// Binds a collector for a wisp run by <paramref name="callerSessionId"/> (null outside any run)
    /// until the scope is disposed. A nested wisp gets its own.
    /// </summary>
    public static Scope Begin(string? callerSessionId)
    {
        var previous = CurrentCollector.Value;
        var collector = new Collector(callerSessionId);
        CurrentCollector.Value = collector;
        return new Scope(previous, collector);
    }

    /// <summary>A wisp run's LLM requests so far. Thread-safe: parallel steps report concurrently.</summary>
    public sealed class Collector(string? callerSessionId)
    {
        private readonly Lock _lock = new();
        private int _requests;
        private long _input;
        private long _output;
        private double _cost;

        /// <summary>The session of the run that started the wisp, which its requests are charged to.</summary>
        public string? CallerSessionId { get; } = callerSessionId;

        public int Requests { get { lock (_lock) return _requests; } }
        public long InputTokens { get { lock (_lock) return _input; } }
        public long OutputTokens { get { lock (_lock) return _output; } }
        public double CostUsd { get { lock (_lock) return _cost; } }

        public void Add(long inputTokens, long outputTokens, double costUsd)
        {
            lock (_lock)
            {
                _requests++;
                _input += inputTokens;
                _output += outputTokens;
                _cost += costUsd;
            }
        }
    }

    /// <summary>Restores the previous collector on dispose; <see cref="Collector"/> is the run's.</summary>
    public sealed class Scope(Collector? previous, Collector collector) : IDisposable
    {
        public Collector Collector { get; } = collector;

        public void Dispose() => CurrentCollector.Value = previous;
    }
}
