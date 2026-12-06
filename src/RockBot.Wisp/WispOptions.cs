namespace RockBot.Wisp;

/// <summary>
/// Configuration options for the wisp executor subsystem.
/// </summary>
public sealed class WispOptions
{
    /// <summary>
    /// Root directory for shared volume file I/O. Wisp steps with output_to/input_from
    /// resolve paths relative to this base. When null, file I/O is skipped and data
    /// passes only through working memory.
    /// </summary>
    public string? SharedVolumePath { get; set; }

    /// <summary>
    /// Maximum number of wisps to execute concurrently within a single batch.
    /// The caller can submit any number of definitions; the system gates execution
    /// to this limit using a semaphore.
    /// </summary>
    public int MaxConcurrentWisps { get; set; } = 10;

    /// <summary>
    /// How long a successful wisp's step outputs (<c>wisp/&lt;id&gt;/&lt;step&gt;/output</c>) stay in
    /// working memory. Long enough for the calling agent to hand them to a worker through
    /// <c>input_keys</c> instead of fetching the same data again (#847). It was a hard-coded
    /// five minutes, which a few turns of deliberation could outlast. Zero or less falls back to
    /// five minutes.
    /// </summary>
    public TimeSpan SuccessOutputTtl { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// When true, wisp runs originating from a scheduled-task session
    /// (sessionId prefixed with <c>patrol/</c>) eagerly attach their body as a
    /// provisional resource on the originating skill once the shape has succeeded
    /// at least <see cref="EagerScheduledTaskPromotionThreshold"/> times. Bypasses
    /// the slower dream-pass promotion path so recurring scheduled work captures
    /// reusable assets after the first couple of fires instead of waiting for a
    /// nightly dream cycle.
    /// </summary>
    public bool EagerScheduledTaskPromotionEnabled { get; set; } = true;

    /// <summary>
    /// Minimum same-shape successful runs required before a scheduled-task wisp is
    /// eagerly attached as a provisional skill resource. Defaults to 2 (record on
    /// the first success, promote on the second).
    /// </summary>
    public int EagerScheduledTaskPromotionThreshold { get; set; } = 2;

    /// <summary>
    /// Session-id prefix that marks a scheduled-task execution. The
    /// <see cref="RockBot.Agent.ScheduledTaskHandler"/> uses
    /// <c>patrol/{taskName}</c>; if that convention changes, update this default.
    /// </summary>
    public string ScheduledTaskSessionPrefix { get; set; } = "patrol/";

    /// <summary>
    /// When true, the <see cref="WispDispatchCircuitBreaker"/> refuses to run a wisp
    /// whose exact definition has been dispatched more than
    /// <see cref="DispatchCircuitBreakerMaxPerWindow"/> times within
    /// <see cref="DispatchCircuitBreakerWindow"/>. Guards against runaway re-dispatch
    /// loops that the per-agent-loop repetitive-call detector cannot see (it is rebuilt
    /// per RunAsync and dies with the loop, so it never spans reprompts, scheduled
    /// re-fires, or message/A2A re-triggers).
    /// </summary>
    public bool DispatchCircuitBreakerEnabled { get; set; } = true;

    /// <summary>
    /// Rolling window over which identical wisp dispatches are counted by the
    /// <see cref="WispDispatchCircuitBreaker"/>.
    /// </summary>
    public TimeSpan DispatchCircuitBreakerWindow { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Maximum dispatches of the <em>same exact</em> wisp definition permitted within
    /// <see cref="DispatchCircuitBreakerWindow"/> before the breaker trips for that
    /// definition. Deliberately conservative: no legitimate workflow re-runs a byte-
    /// identical wisp this many times in a few minutes, so the breaker only ever fires
    /// on a genuine runaway. Keyed on the exact definition hash, so wisps that vary by
    /// date/id (different definition hash) are unaffected.
    /// </summary>
    public int DispatchCircuitBreakerMaxPerWindow { get; set; } = 30;

    /// <summary>
    /// How long a Direct MCP step waits for the MCP management tools to register
    /// (event-gated on the first <c>McpServersIndexed</c> message from the bridge)
    /// before treating their absence as a transient/<c>External</c> failure rather
    /// than <c>Structural</c>. A step that fires inside the startup/reconnect
    /// readiness window briefly waits and then proceeds once the tools appear.
    /// <see cref="TimeSpan.Zero"/> disables the wait (resolve once, then reclassify
    /// immediately).
    /// </summary>
    public TimeSpan McpReadinessWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How many elements a <c>for_each</c> step may iterate when it sets no <c>max_items</c>.
    /// A longer source list fails the step before any element runs (#779).
    /// </summary>
    public int ForEachDefaultMaxItems { get; set; } = 25;

    /// <summary>
    /// Hard ceiling on <c>max_items</c>. A larger value in a wisp definition is clamped to this.
    /// </summary>
    public int ForEachMaxItemsCeiling { get; set; } = 100;

    /// <summary>
    /// Hard ceiling on a <c>for_each</c> step's <c>concurrency</c> (which defaults to 1). The
    /// elements run inside one wisp, so a batch has at most
    /// <see cref="MaxConcurrentWisps"/> × this many element calls in flight.
    /// </summary>
    public int ForEachMaxConcurrency { get; set; } = 4;

    /// <summary>
    /// How many members of one <c>parallel</c> group (#901) run at once. Members past this wait
    /// for a slot. The members run inside one wisp, so a batch has at most
    /// <see cref="MaxConcurrentWisps"/> × this many member steps in flight.
    /// </summary>
    public int ParallelMaxConcurrency { get; set; } = 4;

    /// <summary>
    /// The longest a step's <c>save_as</c> entry may be kept in working memory, in minutes
    /// (<c>save_ttl_minutes</c>, #899). The default is a day.
    /// </summary>
    public int SaveAsMaxTtlMinutes { get; set; } = 1440;
}
