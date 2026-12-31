namespace RockBot.Kernel;

/// <summary>Kernel settings, bound from the <c>Kernel</c> configuration section.</summary>
public sealed class KernelOptions
{
    /// <summary>Directory for the kernel's own state (the SQLite database).</summary>
    public string DataDirectory { get; set; } = "data";

    /// <summary>The user's home time zone (IANA id), used to stamp messages and in the prompt.</summary>
    public string HomeTimeZone { get; set; } = "UTC";

    /// <summary>How often to ask the bridge where the user is, when it has a location source.</summary>
    public double LocationPollMinutes { get; set; } = 5;

    /// <summary>A fix older than this no longer counts; the user's zone is home again.</summary>
    public double LocationMaxAgeHours { get; set; } = 72;

    /// <summary>Most model calls in one run before the kernel ends it.</summary>
    public int MaxIterationsPerRun { get; set; } = 50;

    /// <summary>Most input plus output tokens in one run before the kernel ends it.</summary>
    public long MaxTokensPerRun { get; set; } = 2_000_000;

    /// <summary>
    /// Most estimated model spend (USD) per day in the home time zone; past it no run starts a call
    /// to a priced model. Models with no price (local ones) cost nothing and are never stopped.
    /// </summary>
    public double MaxSpendPerDay { get; set; } = 10;

    /// <summary>
    /// Most background turns (a run's or a schedule's) running at once; more wait for a free slot
    /// instead of running side by side. 0 or less: no limit.
    /// </summary>
    public int MaxConcurrentBackgroundRuns { get; set; } = 3;

    /// <summary>
    /// An extra cap for the background turns on one model alias, for a server with few slots, e.g.
    /// <c>{ "local": 2 }</c> for one with two. An alias not listed has no cap of its own; the
    /// aliases are compared case-insensitively.
    /// </summary>
    public Dictionary<string, int> MaxConcurrentRunsPerModel { get; set; } = new();

    /// <summary>
    /// Most background turns waiting for a slot before <c>spawn</c> refuses to start another run.
    /// A schedule's fire is never refused, however many wait. 0 or less: no limit.
    /// </summary>
    public int MaxWaitingBackgroundRuns { get; set; } = 10;

    /// <summary>Compact a session when its prompt is estimated past this fraction of the model's context window.</summary>
    public double CompactAtFraction { get; set; } = 0.6;

    /// <summary>
    /// Compact the Main conversation when its prompt is estimated past this many tokens, if that is
    /// earlier than <see cref="CompactAtFraction"/>. 0: the same limit as every conversation.
    /// </summary>
    public int MainCompactAtTokens { get; set; } = 0;

    /// <summary>Further tries on the same model after a transient error (a 5xx, a timeout, no response) before the next in its chain.</summary>
    public int ModelRetries { get; set; } = 2;

    /// <summary>Wait before the first retry; it doubles after each. A provider's retry-after wins when it sends one.</summary>
    public double ModelRetryDelaySeconds { get; set; } = 2;

    /// <summary>Longest wait a retry-after can ask for; a rate-limited model is paused at most this long.</summary>
    public double MaxRetryAfterSeconds { get; set; } = 120;

    /// <summary>How long a model out of quota, or refused (bad key or model id), stays out of its chain.</summary>
    public double ModelCooldownMinutes { get; set; } = 5;

    /// <summary>Name untitled conversations and schedule sessions from what they were asked, with one small call to their own model.</summary>
    public bool AutoTitles { get; set; } = true;

    /// <summary>Model alias for new sessions that don't name one.</summary>
    public string DefaultModel { get; set; } = "strong";
}
