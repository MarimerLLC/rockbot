using RockBot.Messaging;

namespace RockBot.Host;

/// <summary>
/// A topic subscription paired with its dispatch concurrency and, optionally, the
/// per-subscription queue options (retention, dead-lettering) it is subscribed with.
/// </summary>
/// <param name="Topic">The topic pattern (with wildcards).</param>
/// <param name="DispatchConcurrency">Maximum concurrent in-flight handler invocations
/// for this subscription. Default 1 (sequential, preserves ordering). Bump only for
/// re-entrant handlers where cross-message coordination would otherwise deadlock the
/// consumer (e.g. the subagent-result consolidation gate).</param>
/// <param name="Options">Queue options for this subscription, such as retention for a
/// shared fan-out topic. Null subscribes with the defaults. <see cref="DispatchConcurrency"/>
/// always wins over <see cref="SubscriptionOptions.DispatchConcurrency"/>.</param>
public sealed record TopicSubscription(
    string Topic,
    int DispatchConcurrency = 1,
    SubscriptionOptions? Options = null);

/// <summary>
/// Which shape of image pricing a provider uses. These are genuinely different models, not
/// different constants, which is why the estimate selects between them rather than trying to
/// express one in the other's numbers.
/// </summary>
public enum ImageCostMode
{
    /// <summary>
    /// Cost is proportional to the image's area in fixed-size patches, capped at a patch
    /// budget and multiplied by a per-model factor. The GPT-5 family (and the 4.1-mini/nano
    /// and o-series models) price this way. This is the default.
    /// </summary>
    Patched,

    /// <summary>
    /// The image is scaled into a bounded box, divided into tiles, and charged a flat base
    /// plus a fixed cost per tile. The GPT-4o and GPT-4.1 families price this way.
    /// </summary>
    Tiled,
}

/// <summary>
/// How the context-size estimate prices an image, in provider tokens.
///
/// <para>The defaults describe the <see cref="ImageCostMode.Patched"/> model the deployed
/// GPT-5-family tiers use: divide the image into 32-pixel patches, cap the count at 1,536
/// (the provider scales the image down to fit rather than charging beyond it), and multiply
/// by a per-model factor — 1.0 for a full model, 1.62 for a <c>-mini</c>, 2.46 for a
/// <c>-nano</c>. A deployment on a GPT-4o-family model sets <see cref="Mode"/> to
/// <see cref="ImageCostMode.Tiled"/> and gets the tile constants below, whose defaults
/// reproduce that family's published worked examples (1024×1024 → 765 tokens;
/// 2048×4096 → 1,105).</para>
///
/// <para>Only the properties belonging to the selected <see cref="Mode"/> are read. Values are
/// clamped to workable minimums at use time, so a mistyped setting degrades the estimate
/// rather than dividing by zero inside the trim loop.</para>
/// </summary>
public sealed class ImageCostOptions
{
    /// <summary>
    /// Which pricing shape to apply. Defaults to <see cref="ImageCostMode.Patched"/>, matching
    /// the GPT-5-family tiers. Set to <see cref="ImageCostMode.Tiled"/> for a GPT-4o-family
    /// model, which prices images in a different shape entirely.
    /// </summary>
    public ImageCostMode Mode { get; set; } = ImageCostMode.Patched;

    // ── Patched mode ────────────────────────────────────────────────────────

    /// <summary>Edge length of one patch, in pixels. Defaults to 32.</summary>
    public int PatchSize { get; set; } = 32;

    /// <summary>
    /// Most patches an image can be charged. Beyond this the provider scales the image down to
    /// fit, so the cost stops rising. Defaults to 1,536.
    /// </summary>
    public int MaxPatches { get; set; } = 1_536;

    /// <summary>
    /// Per-model factor applied to the patch count. Defaults to 1.0 (a full model). Set 1.62
    /// for a <c>-mini</c> tier or 2.46 for a <c>-nano</c>, which charge more per patch.
    /// </summary>
    public double Multiplier { get; set; } = 1.0;

    // ── Tiled mode ──────────────────────────────────────────────────────────

    /// <summary>Flat cost charged for an image whatever its size. Defaults to 85.</summary>
    public int BaseTokens { get; set; } = 85;

    /// <summary>Cost of each tile the scaled image divides into. Defaults to 170.</summary>
    public int TokensPerTile { get; set; } = 170;

    /// <summary>Edge length of one tile, in pixels. Defaults to 512.</summary>
    public int TileSize { get; set; } = 512;

    /// <summary>The image is first scaled down to fit inside this square. Defaults to 2048.</summary>
    public int MaxDimension { get; set; } = 2048;

    /// <summary>
    /// It is then scaled down until its shortest side is at most this. Scaling is down-only —
    /// an image smaller than a single tile costs one tile, not a scaled-up grid. Defaults to 768.
    /// </summary>
    public int ShortestSide { get; set; } = 768;
}

/// <summary>
/// Configuration options for the agent host.
/// </summary>
public sealed class AgentHostOptions
{
    /// <summary>
    /// Topics the agent subscribes to, paired with their dispatch concurrency.
    /// </summary>
    public List<TopicSubscription> Topics { get; } = [];

    /// <summary>
    /// How often a user turn sends a <c>RunHeartbeat</c> to a proxy that asked for run events
    /// (#795). The proxy reports the agent lost after about three intervals of silence. Defaults
    /// to 15 seconds.
    /// </summary>
    public int RunHeartbeatIntervalSeconds { get; set; } = 15;

    /// <summary>
    /// Default maximum number of tool-calling round-trips per request.
    /// Individual models may override this via <c>ModelBehavior.MaxToolIterationsOverride</c>.
    /// Defaults to 50.
    /// </summary>
    public int MaxToolIterations { get; set; } = 50;

    /// <summary>
    /// Whether to inject the reasoning-scaffolding system message (iteration budget plus
    /// "think through what steps are needed to fully complete the request") ahead of the
    /// final user message, and to attach the task-list tools that go with it.
    /// <para>
    /// Defaults to <c>true</c>, which suits task-completing agents. Set to <c>false</c> for
    /// conversational or creative agents — companions, storytelling, interactive fiction — where
    /// framing a reply as a task to be "fully completed" pushes the model toward
    /// summarising and wrapping up rather than staying in the moment.
    /// </para>
    /// <para>
    /// Callers that pass an explicit value to <c>AgentLoopRunner.RunAsync</c> still win;
    /// this only supplies the default. Workers, for example, always opt out.
    /// </para>
    /// </summary>
    public bool EnableReasoningScaffolding { get; set; } = true;

    /// <summary>
    /// Whether skills participate in prompt assembly: the once-per-session skill index, the
    /// per-turn BM25 skill recall, and the startup seeding of a starter skill per registered
    /// tool-skill provider. Defaults to <c>true</c>.
    /// <para>
    /// Set to <c>false</c> for conversational or creative agents. Skill bodies describe tool
    /// workflows — subagents, wisps, scheduling, service search — and injecting several
    /// thousand tokens of them ahead of every turn buries the agent's persona and reframes
    /// the conversation as a task to be executed with tools. Deleting the skill files is not
    /// sufficient on its own, because the starter-skill seeder recreates them on each
    /// startup; this flag turns off both the seeding and the injection.
    /// </para>
    /// </summary>
    public bool EnableSkillInjection { get; set; } = true;

    /// <summary>
    /// Whether the per-turn service-search hint block (candidate A2A agents and MCP servers
    /// matched against the user's message) is injected. Defaults to <c>true</c>.
    /// <para>
    /// Set to <c>false</c> for conversational or creative agents, where a system message
    /// listing available services and telling the model to call <c>search_known_services</c>
    /// reliably surfaces as an out-of-character menu of capabilities.
    /// </para>
    /// </summary>
    public bool EnableServiceHints { get; set; } = true;

    /// <summary>
    /// Sampling temperature applied to every agent LLM call. Null (the default) leaves the
    /// provider default in place. Raise it for creative work, lower it for deterministic
    /// task execution.
    /// </summary>
    public float? Temperature { get; set; }

    /// <summary>
    /// Penalty applied to tokens in proportion to how often they have already appeared,
    /// discouraging verbatim repetition. Null (the default) leaves the provider default —
    /// which for most OpenAI-compatible endpoints is 0, i.e. no penalty at all.
    /// <para>
    /// Worth setting for conversational and creative agents. With no penalty a model that
    /// lands on a serviceable closing line will reuse it every turn, and once the phrase is
    /// in the history it reinforces itself. Typical useful range is 0.3–0.8; values above
    /// ~1.0 start to distort vocabulary.
    /// </para>
    /// </summary>
    public float? FrequencyPenalty { get; set; }

    /// <summary>
    /// Penalty applied to tokens that have appeared at all, regardless of count, pushing the
    /// model toward introducing new subject matter. Null (the default) leaves the provider
    /// default. Useful alongside <see cref="FrequencyPenalty"/> for agents that should keep
    /// moving to new material rather than restating the current situation.
    /// </summary>
    public float? PresencePenalty { get; set; }

    /// <summary>
    /// Multiplicative penalty applied to the logit of every token that has already appeared
    /// anywhere in the context. Null (the default) omits the field entirely, leaving provider
    /// behaviour unchanged. 1.0 is the neutral value; useful settings sit around 1.05–1.15.
    /// <para>
    /// This is NOT interchangeable with <see cref="FrequencyPenalty"/>, and it is the only
    /// one of the two that stops a model replaying a whole previous reply word for word.
    /// Frequency penalty is additive and scales with a token's count, so across a long
    /// verbatim copy it barely shifts the distribution — measured against a real looped
    /// conversation, values of 0.5, 1.0 and 1.5 all reproduced the previous reply exactly,
    /// while a repetition penalty of 1.1 broke the loop immediately. Character-voice and other
    /// long-form conversational finetunes are especially prone to this: once an identical
    /// reply sits in the history two or three times it dominates the probability mass, and
    /// temperature alone cannot escape it.
    /// </para>
    /// <para>
    /// Sent as the non-standard <c>repetition_penalty</c> body field, which
    /// <c>Microsoft.Extensions.AI</c>'s <c>ChatOptions</c> has no slot for, so it is injected
    /// by a client pipeline policy rather than through <c>ChatOptions</c>. Endpoints that do
    /// not recognise the field generally ignore it. Above roughly 1.2 output degrades into
    /// incoherence, so raise it in small steps.
    /// </para>
    /// </summary>
    public float? RepetitionPenalty { get; set; }

    /// <summary>
    /// Cap on tokens generated per reply. Null (the default) leaves the provider default,
    /// which on some hosts is low enough to truncate long replies mid-sentence. Raise it for
    /// agents that are expected to produce long-form prose.
    /// </summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>
    /// Whether a failed turn's error text ("Sorry, I encountered an error: ...") is recorded
    /// in conversation memory as an assistant turn. Defaults to <c>true</c>, preserving the
    /// existing behaviour of keeping the transcript faithful to what the user saw.
    /// <para>
    /// Set to <c>false</c> for conversational or creative agents. A transient transport
    /// failure is not something the agent said, and persisting it puts HTTP status text into
    /// the model's own context on every later turn — which degrades continuity and, for
    /// smaller models, can leave verbatim repetition of an earlier reply as the
    /// highest-probability continuation. The user still sees the error; it just is not
    /// written into history.
    /// </para>
    /// </summary>
    public bool PersistErrorTurns { get; set; } = true;

    /// <summary>
    /// Number of the most recent conversation turns replayed into the LLM context on each
    /// call. Defaults to 20.
    /// <para>
    /// Raise this for agents on large-context models where continuity matters more than
    /// prompt cost — a creative or long-running conversational agent loses the thread when
    /// the window is short. Values above
    /// <see cref="ConversationMemoryOptions.MaxTurnsPerSession"/> have no effect, because
    /// retention caps how many turns exist to replay.
    /// </para>
    /// </summary>
    public int MaxLlmContextTurns { get; set; } = 20;

    /// <summary>
    /// How many turns from outside the <see cref="MaxLlmContextTurns"/> window are quoted back
    /// into context when they match the incoming user message (#530). Once a session outgrows the
    /// window, a system message stands where the older turns would be: how many are hidden, and
    /// the best keyword matches among them. Set to 0 to keep only the marker. Default 3.
    /// </summary>
    public int OutOfWindowRecallMaxTurns { get; set; } = 3;

    /// <summary>
    /// Character budget for each turn quoted by out-of-window recall; longer turns keep their
    /// start and end. Set to 0 to quote turns in full. Default 800.
    /// </summary>
    public int OutOfWindowRecallMaxCharsPerTurn { get; set; } = 800;

    /// <summary>
    /// How many of the most recent history turns are replayed in full (#670). Older turns inside
    /// the <see cref="MaxLlmContextTurns"/> window keep only their start and end, up to
    /// <see cref="HistoryOlderTurnMaxChars"/>. Conversation memory always keeps the full text.
    /// Default 6.
    /// </summary>
    public int HistoryFullTurns { get; set; } = 6;

    /// <summary>
    /// Character budget for a history turn older than the last <see cref="HistoryFullTurns"/>
    /// (#670). Set to 0 to replay every turn in full. Default 2,000.
    /// </summary>
    public int HistoryOlderTurnMaxChars { get; set; } = 2_000;

    /// <summary>
    /// Character budget for a subagent result in history once the primary has relayed it to the
    /// user (#670). The relay turn holds the subagent's whole report — 15K chars has been seen —
    /// and the synthesized reply that follows repeats what mattered. The full report is kept in
    /// working memory (<c>subagent/{taskId}/output</c>, 24 hours) when it is longer than this.
    /// Set to 0 to replay relays in full. Default 1,200.
    /// </summary>
    public int RelayedSubagentTurnMaxChars { get; set; } = 1_200;

    /// <summary>
    /// When true (the default), interactive turns leave rarely used tool families — A2A, scheduling,
    /// wisps, workers, skill authoring, memory administration, MCP server administration — out of
    /// the tool list until the conversation loads them with <c>get_tool_guide</c> or calls one of
    /// their tools by name (#670; see <see cref="DeferredToolFamilies"/>). Set false
    /// (<c>AgentHost__DeferRareToolFamilies=false</c>) to send every tool on every request.
    /// </summary>
    public bool DeferRareToolFamilies { get; set; } = true;

    /// <summary>
    /// Maximum number of times the completion evaluator can re-prompt the agent when it
    /// determines the task is incomplete. Set to 0 to disable completion evaluation entirely.
    /// Individual models may override this via <c>ModelBehavior.MaxCompletionRepromptsOverride</c>.
    /// Defaults to 1.
    /// </summary>
    public int MaxCompletionReprompts { get; set; } = 1;

    /// <summary>
    /// Maximum number of proactive follow-up passes the agent can take after completing
    /// the user's request. A follow-up pass lets the agent take additional helpful actions
    /// within the context of the conversation (e.g. looking up a contact, cross-referencing
    /// calendar events) without being explicitly asked. Set to 0 to disable.
    /// Individual models may override this via <c>ModelBehavior.MaxFollowUpPassesOverride</c>.
    /// Defaults to 1.
    /// </summary>
    public int MaxFollowUpPasses { get; set; } = 1;

    /// <summary>
    /// Maximum time to wait for a single LLM API call before aborting and treating
    /// it as a failure. Applies to all tiers. The evaluators (completion, follow-up)
    /// will fail-open on timeout; tool loops will propagate the error.
    /// Set to <see cref="TimeSpan.Zero"/> to disable (rely on HTTP-level NetworkTimeout only).
    /// Defaults to 90 seconds.
    /// </summary>
    public TimeSpan LlmCallTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// How long an overflow-trimmed tool result remains available in working memory
    /// for retrieval via <c>GetFromWorkingMemory</c>. Defaults to 60 minutes — long
    /// enough that the stash outlives a single agent run including completion
    /// re-prompts and follow-up passes.
    /// </summary>
    public int ToolResultStashTtlMinutes { get; set; } = 60;

    /// <summary>
    /// When true, a subagent or scheduled-task run that makes several direct calls a wisp could
    /// have made (three to one tool, or five in all) without using <c>spawn_wisps</c> gets one
    /// system note in a tool result saying so (#908). Defaults to true.
    /// </summary>
    public bool NudgeDirectCallsTowardWisps { get; set; } = true;

    /// <summary>
    /// Fraction of the surviving surface that goes to the head of the trimmed tool
    /// result (the tail gets the remainder). Default 0.6 — favors the head slightly
    /// because tools often lead with structured metadata, but keeps a meaningful tail
    /// for the final log lines / closing JSON / row counts that the old head-only
    /// trimmer used to discard. Clamped to [0.0, 1.0] at use time.
    /// </summary>
    public double ToolResultStashHeadTailRatio { get; set; } = 0.6;

    /// <summary>
    /// Soft context-size watermark in tokens. When the running message list exceeds
    /// this size before an LLM call, large tool results are trimmed into the WM stash
    /// proactively — without waiting for a provider-side context-overflow error.
    ///
    /// <para>The "tokens" are the context estimate's 4 chars per token, so the trim's char
    /// budget is <c>tokens × 4 × 0.9</c>. Billed tokens run nearer 2.3 chars each, so a full
    /// budget costs roughly 1.7× the configured figure in real input tokens.</para>
    ///
    /// <para><b>Sizing.</b> The budget must sit well above the content the trim can't cut —
    /// the system prompt, tool schemas and history, about 120,000 chars at the first call of
    /// a turn as of 2026-10. Once it fires, the trim steps the context down to
    /// <see cref="ToolResultStashTrimTargetRatio"/> of the budget, so that target needs to clear
    /// the baseline too. The former default of 30,000 (108,000 chars) was below the baseline
    /// itself: the trim could never reach its budget, never cut below its floor, and never
    /// touched <c>file_read</c> pages or the latest batch. Default 100,000: trims start at
    /// 360,000 chars (~155,000 billed tokens, inside every configured tier's window) and step
    /// down to 180,000, leaving ~60,000 chars of room above the baseline.</para>
    ///
    /// <para>The per-tool-result cap (<see cref="ToolResultMaxChars"/>) already prevents any
    /// single tool from bloating the loop, so the watermark catches cumulative growth across
    /// many results. Set to 0 to disable proactive trimming and fall back to the legacy
    /// behaviour (trim only after a 400 overflow has been observed).</para>
    /// </summary>
    public int ToolResultStashWatermarkTokens { get; set; } = 100_000;

    /// <summary>
    /// Per-tier override of <see cref="ToolResultStashWatermarkTokens"/>, for tiers whose
    /// models have far larger context windows than the global default assumes. A tier with
    /// no entry uses the global value. Env:
    /// <c>AgentHost__ToolResultStashWatermarkTokensByTier__High=120000</c>.
    /// </summary>
    public Dictionary<ModelTier, int> ToolResultStashWatermarkTokensByTier { get; set; } = [];

    /// <summary>
    /// Once the watermark trim fires, it keeps cutting until the context is down to this
    /// fraction of the watermark (#710). Each trim rewrites history the provider has cached,
    /// so it is done in one large step rather than a little on every iteration: the loop then
    /// appends onto an unchanged, cached prefix until the watermark is crossed again. Default
    /// 0.5. 1.0 restores trim-just-enough. Clamped to [0.05, 1.0] at use time.
    /// </summary>
    public double ToolResultStashTrimTargetRatio { get; set; } = 0.5;

    /// <summary>
    /// Size, in characters, that the watermark trim cuts an older tool result down to while
    /// working toward <see cref="ToolResultStashTrimTargetRatio"/>. Results can go below it
    /// (to 200 chars) only when the hard budget can't be met otherwise. Default 1,000.
    /// </summary>
    public int ToolResultTrimFloorChars { get; set; } = ToolResultTrimmer.DefaultFloorChars;

    /// <summary>
    /// The watermark in effect for <paramref name="tier"/>: its
    /// <see cref="ToolResultStashWatermarkTokensByTier"/> entry, else the global value.
    /// </summary>
    public int ResolveToolResultStashWatermarkTokens(ModelTier tier) =>
        ToolResultStashWatermarkTokensByTier.TryGetValue(tier, out var tokens)
            ? tokens
            : ToolResultStashWatermarkTokens;

    /// <summary>
    /// Per-tool-result hard cap in characters. Any single tool result longer than this
    /// is immediately stashed in working memory and replaced in-context with a
    /// head + elision marker + tail surface (same mechanism as the watermark trimmer,
    /// applied per-call instead of per-context). This catches the common case where one
    /// tool — typically an MCP schema dump or a long search result — singlehandedly
    /// bloats a subagent run without crossing the global watermark.
    /// Default 8,000 chars (≈2,000 tokens). Set to 0 to disable per-call capping and
    /// rely solely on the watermark.
    /// Explicit working-memory retrievals (<see cref="StashExemptTools"/>) and tools that
    /// page their own output (<see cref="SelfPagingTools"/>, i.e. <c>file_read</c>, which has
    /// its own <c>FileSystem:FileReadMaxChars</c> budget) are not capped.
    /// </summary>
    public int ToolResultMaxChars { get; set; } = 8_000;

    /// <summary>
    /// How the context-size estimate prices an image, in provider tokens. Defaults to the
    /// patch model the deployed GPT-5-family tiers use; override under
    /// <c>AgentHost:ImageCost</c> (env: <c>AgentHost__ImageCost__Mode</c>,
    /// <c>AgentHost__ImageCost__Multiplier</c> and friends) for a provider that prices images
    /// differently. See <see cref="ImageCostOptions"/>.
    /// </summary>
    public ImageCostOptions ImageCost { get; } = new();

    /// <summary>
    /// How many tool-call iterations a BM25-recalled skill body stays in context
    /// without being referenced (via a follow-up <c>get_skill</c>) before it's unloaded.
    /// Bodies are ~3,000 chars each and remain visible to the model for the entire inner
    /// loop even when no longer relevant; unloading them after this many idle iterations
    /// keeps the loop lean. Subagent character is unaffected — the model can re-fetch
    /// the body at any time by calling <c>get_skill</c> again.
    /// Default 5. Set to 0 to disable aging and leave all skill bodies in context.
    /// </summary>
    public int SkillBodyUnloadAfterIterations { get; set; } = 5;

    /// <summary>
    /// The consequential-action gate (#685): in a run whose originating user message asked for
    /// nothing, tool calls that would change an external system (MCP writes, the agent's scheduled
    /// tasks) are refused and the model is told to propose them instead. Configure under
    /// <c>AgentHost:ConsequentialActionGate</c> (env: <c>AgentHost__ConsequentialActionGate__Enabled</c>).
    /// </summary>
    public ConsequentialActionGateOptions ConsequentialActionGate { get; } = new();

    /// <summary>
    /// User notifications (#896): the <c>notify_user</c> tool, its channels and guardrails.
    /// Configure under <c>AgentHost:Notifications</c>. See <see cref="NotificationOptions"/>.
    /// </summary>
    public NotificationOptions Notifications { get; } = new();
}
