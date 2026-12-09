namespace RockBot.Host;

/// <summary>
/// What a running wisp's LLM requests cost (#933): its LLM steps and the MCP parameter auto-correct
/// call. <c>SpawnWispsExecutor</c> binds a collector around each wisp's execution;
/// <see cref="LlmUsageLedger"/> adds every request recorded while it is open, charges the request to
/// the wisp's caller's workload (not the LLM step's own session), and counts it among the wisp LLM
/// steps.
/// </summary>
public static class WispCostContext
{
    private static readonly AsyncLocal<Collector?> CurrentCollector = new();

    /// <summary>
    /// The collector of the wisp running on this async flow, or null outside one. A collector whose
    /// wisp has ended is closed and isn't returned: work a wisp started in the background, which
    /// copies the async flow, finishes as the caller's, not the wisp's.
    /// </summary>
    public static Collector? Current => CurrentCollector.Value is { IsOpen: true } collector ? collector : null;

    /// <summary>
    /// Binds a collector for a wisp run by <paramref name="callerSessionId"/> (null outside any run)
    /// until the scope is disposed. A nested wisp's collector also adds to its parent's, so a wisp's
    /// cost includes the wisps it ran.
    /// </summary>
    public static Scope Begin(string? callerSessionId)
    {
        var previous = CurrentCollector.Value;
        var collector = new Collector(callerSessionId, Current);
        CurrentCollector.Value = collector;
        return new Scope(previous, collector);
    }

    /// <summary>A wisp run's LLM requests so far. Thread-safe: parallel steps report concurrently.</summary>
    public sealed class Collector(string? callerSessionId, Collector? parent = null)
    {
        private readonly Lock _lock = new();
        private int _requests;
        private int _unpriced;
        private long _input;
        private long _output;
        private double _cost;
        private bool _open = true;

        /// <summary>The session of the run that started the wisp, which its requests are charged to.</summary>
        public string? CallerSessionId { get; } = callerSessionId;

        /// <summary>False once the wisp's execution has ended; a closed collector takes no more requests.</summary>
        public bool IsOpen { get { lock (_lock) return _open; } }

        public int Requests { get { lock (_lock) return _requests; } }

        /// <summary>Requests on a model no pricing row matches, so <see cref="CostUsd"/> leaves them out.</summary>
        public int UnpricedRequests { get { lock (_lock) return _unpriced; } }

        public long InputTokens { get { lock (_lock) return _input; } }
        public long OutputTokens { get { lock (_lock) return _output; } }
        public double CostUsd { get { lock (_lock) return _cost; } }

        /// <summary>Adds one request, to this wisp and to any wisp that ran it.</summary>
        /// <param name="priced">False when no pricing row matched the model, so its cost isn't known.</param>
        public void Add(long inputTokens, long outputTokens, double costUsd, bool priced = true)
        {
            lock (_lock)
            {
                if (!_open)
                    return;
                _requests++;
                _input += inputTokens;
                _output += outputTokens;
                _cost += costUsd;
                if (!priced)
                    _unpriced++;
            }
            parent?.Add(inputTokens, outputTokens, costUsd, priced);
        }

        internal void Close()
        {
            lock (_lock)
                _open = false;
        }
    }

    /// <summary>Closes the collector and restores the previous one on dispose.</summary>
    public sealed class Scope(Collector? previous, Collector collector) : IDisposable
    {
        public Collector Collector { get; } = collector;

        public void Dispose()
        {
            Collector.Close();
            CurrentCollector.Value = previous;
        }
    }
}
