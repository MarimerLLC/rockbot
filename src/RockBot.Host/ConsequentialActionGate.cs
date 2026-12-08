using System.Text.RegularExpressions;
using RockBot.Llm;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace RockBot.Host;

/// <summary>
/// What started an <see cref="AgentLoopRunner.RunAsync"/> run, for the consequential-action gate
/// (#685). Only runs that trace back to a user's chat message need that message to have asked for
/// an external change; automation the user configured keeps acting on its own.
/// </summary>
public enum RunOrigin
{
    /// <summary>Not stated by the caller and not nested in another run. External changes are allowed (pre-#685 behaviour).</summary>
    Unknown,
    /// <summary>A user's chat message (<c>UserMessageHandler</c>), or the synthesis turn relaying work spawned from one.</summary>
    UserTurn,
    /// <summary>A subagent spawned from a user turn. It inherits that turn's <see cref="UserRequestKind"/>.</summary>
    SubagentOfUserTurn,
    /// <summary>A schedule or patrol the user configured. External changes are allowed.</summary>
    Scheduled,
    /// <summary>A task another agent sent in over A2A. External changes are allowed.</summary>
    A2A,
    /// <summary>Internal background work (dream passes and similar). External changes are allowed.</summary>
    Background,
}

/// <summary>
/// The run's origin and, for runs that trace back to a user message, whether that message asked
/// for anything (#685). Bound to the async flow by <see cref="AgentLoopRunner.RunAsync"/> through
/// <see cref="ActionGateContext"/>, so wisps, workers and subagents started from the run inherit it.
/// </summary>
/// <param name="Origin">What started the run.</param>
/// <param name="UserAskedFor">For <see cref="RunOrigin.UserTurn"/> / <see cref="RunOrigin.SubagentOfUserTurn"/>:
/// the classification of the originating user request. Null on a scope a caller passes in means
/// "classify the run's own user message" (<see cref="CompletionEvalTriggers.ClassifyUserRequest"/>).</param>
public sealed record ActionGateScope(RunOrigin Origin, UserRequestKind? UserAskedFor = null)
{
    /// <summary>A user chat turn; <see cref="AgentLoopRunner.RunAsync"/> classifies its latest user message.</summary>
    public static ActionGateScope ForUserTurn { get; } = new(RunOrigin.UserTurn);

    /// <summary>
    /// A turn run for a message the user sent themselves (<see cref="DirectUserMessage"/>), as
    /// opposed to a turn that relays a result, answers a form, or re-answers on feedback.
    /// </summary>
    public static ActionGateScope ForUserMessage { get; } = new(RunOrigin.UserTurn) { DirectUserMessage = true };

    /// <summary>A schedule or patrol run.</summary>
    public static ActionGateScope ForSchedule { get; } = new(RunOrigin.Scheduled);

    /// <summary>A task received from another agent over A2A.</summary>
    public static ActionGateScope ForA2AInbound { get; } = new(RunOrigin.A2A);

    /// <summary>Neither stated nor inherited: external changes are allowed.</summary>
    public static ActionGateScope Unknown { get; } = new(RunOrigin.Unknown);

    /// <summary>
    /// The user message behind the run and the gate's decisions about it, for the decision model
    /// (<see cref="IDecisionService"/>). Set by <see cref="AgentLoopRunner.RunAsync"/>; shared
    /// with subagents through <see cref="ForSubagent"/>. Null when the message is unknown.
    /// </summary>
    public ActionGateRequest? Request { get; init; }

    /// <summary>
    /// True only for a run started by a message the user sent themselves (#853). A relayed turn
    /// (a watch update, a background task's result, a late reply) carries <see cref="RunOrigin.UserTurn"/>
    /// too, so the origin alone can't tell them apart. What only the user may set, such as a
    /// watch's standing instructions, asks for <see cref="IsDirectUserTurn"/>.
    /// </summary>
    public bool DirectUserMessage { get; init; }

    /// <summary>A user turn started by the user's own message (<see cref="DirectUserMessage"/>).</summary>
    public bool IsDirectUserTurn => Origin == RunOrigin.UserTurn && DirectUserMessage;

    /// <summary>
    /// The session the run serves (#871): the conversation for a user turn, the patrol's or task's
    /// own session id otherwise. Set by <see cref="AgentLoopRunner.RunAsync"/> when the caller left
    /// it unset; subagents keep their parent's through <see cref="ForSubagent"/>, so a call a subagent
    /// queues for approval reports back to the user's conversation.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// What the run is, in words, when its origin and session don't say (#896): <c>watch calendar/…</c>
    /// for a turn relaying a resource watch's update. Shown as a notification's source. Subagents
    /// keep their parent's through <see cref="ForSubagent"/>.
    /// </summary>
    public string? RunLabel { get; init; }

    /// <summary>True when an external change needs the originating user message to have asked for it.</summary>
    public bool RequiresUserInstruction => Origin is RunOrigin.UserTurn or RunOrigin.SubagentOfUserTurn;

    /// <summary>True when the run may change external systems.</summary>
    public bool AllowsExternalChanges => !RequiresUserInstruction || UserAskedFor != UserRequestKind.InformationOnly;

    /// <summary>The scope a subagent spawned from this run runs under.</summary>
    public ActionGateScope ForSubagent() =>
        Origin == RunOrigin.UserTurn ? this with { Origin = RunOrigin.SubagentOfUserTurn, DirectUserMessage = false } : this;

    /// <summary>The <c>origin=</c> value logged and carried on <see cref="SubagentResultMessage.RunOrigin"/>.</summary>
    public static string LogName(RunOrigin origin) => origin switch
    {
        RunOrigin.UserTurn => "user-turn",
        RunOrigin.SubagentOfUserTurn => "subagent-of-user-turn",
        RunOrigin.Scheduled => "scheduled",
        RunOrigin.A2A => "a2a",
        RunOrigin.Background => "background",
        _ => "unknown",
    };

    /// <summary>Parses a value written by <see cref="LogName(RunOrigin)"/>; null when blank or unknown.</summary>
    public static RunOrigin? ParseOrigin(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "user-turn" => RunOrigin.UserTurn,
        "subagent-of-user-turn" => RunOrigin.SubagentOfUserTurn,
        "scheduled" => RunOrigin.Scheduled,
        "a2a" => RunOrigin.A2A,
        "background" => RunOrigin.Background,
        "unknown" => RunOrigin.Unknown,
        _ => null,
    };

    /// <summary>Parses a value written by <see cref="CompletionEvalTriggers.LogName(UserRequestKind)"/>; null when blank or unknown.</summary>
    public static UserRequestKind? ParseUserAskedFor(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "instruction" => UserRequestKind.Instruction,
        "information-only" => UserRequestKind.InformationOnly,
        _ => null,
    };

    /// <summary>
    /// The scope a turn relaying one piece of deferred work runs under, from the origin and
    /// request kind the work carried (a background MCP task's result, a late reply): the
    /// originating run's scope, folded back into the primary's user turn as
    /// <see cref="FromRelayedResults"/> does. Null when no origin was carried — the run then keeps
    /// the pre-#685 behaviour.
    /// </summary>
    public static ActionGateScope? FromRelayed(string? runOrigin, string? userAskedFor)
    {
        if (ParseOrigin(runOrigin) is not { } origin)
            return null;

        if (origin is not (RunOrigin.UserTurn or RunOrigin.SubagentOfUserTurn))
            return new ActionGateScope(origin);

        return new ActionGateScope(RunOrigin.UserTurn,
            ParseUserAskedFor(userAskedFor) == UserRequestKind.InformationOnly
                ? UserRequestKind.InformationOnly
                : UserRequestKind.Instruction);
    }

    /// <summary>
    /// The scope a synthesis turn relaying <paramref name="results"/> runs under: the scope each
    /// subagent ran under, folded back into the primary's user turn. Null when no result carries
    /// one (results from an older build) — the run then keeps the pre-#685 behaviour. When
    /// siblings disagree, an instruction wins.
    /// </summary>
    public static ActionGateScope? FromRelayedResults(IReadOnlyList<SubagentResultMessage> results)
    {
        var scopes = results
            .Select(r => (Origin: ParseOrigin(r.RunOrigin), AskedFor: ParseUserAskedFor(r.UserAskedFor)))
            .Where(s => s.Origin is not null)
            .ToList();
        if (scopes.Count == 0) return null;

        var userTurn = scopes.Where(s => s.Origin is RunOrigin.UserTurn or RunOrigin.SubagentOfUserTurn).ToList();
        if (userTurn.Count < scopes.Count)
        {
            // At least one sibling came from configured automation; it keeps acting as before.
            var other = scopes.First(s => s.Origin is not (RunOrigin.UserTurn or RunOrigin.SubagentOfUserTurn));
            return new ActionGateScope(other.Origin!.Value);
        }

        var askedFor = userTurn.Any(s => s.AskedFor != UserRequestKind.InformationOnly)
            ? UserRequestKind.Instruction
            : UserRequestKind.InformationOnly;
        return new ActionGateScope(RunOrigin.UserTurn, askedFor);
    }
}

/// <summary>Configuration of the consequential-action gate (#685), under <c>AgentHost:ConsequentialActionGate</c>.</summary>
public sealed class ConsequentialActionGateOptions
{
    /// <summary>
    /// When false, the gate never refuses a call (env: <c>AgentHost__ConsequentialActionGate__Enabled</c>).
    /// Default true.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Native (non-MCP) tool names that change systems outside the agent and should be gated like
    /// MCP writes. Empty by default: every native tool in this repo writes only to the agent's own
    /// state (files on its volume, memory, skills, rules, plan).
    /// </summary>
    public List<string> ExternalTools { get; set; } = [];

    /// <summary>
    /// What the gate does when the decision model (<see cref="IDecisionService"/>, purpose
    /// <see cref="DecisionPurposes.ActionGate"/>) is asked but can't answer: true (default) allows
    /// the call, false refuses it as the regex alone would. The regex has already said no, so this
    /// only decides who gets the benefit of the doubt. The threshold is
    /// <c>DecisionModel:Uses:ActionGate:Threshold</c> (default 0.5).
    /// </summary>
    public bool AllowOnDecisionFailure { get; set; } = true;

    /// <summary>
    /// How long a call queued for the user's approval (#871) waits before it expires undecided
    /// (env: <c>AgentHost__ConsequentialActionGate__PendingTtlHours</c>). Default 24.
    /// </summary>
    public double PendingTtlHours { get; set; } = 24;

    /// <summary>
    /// Tools that are always consequential, whatever their name or annotations say (#872): globs
    /// (<c>*</c> wildcard, case-insensitive) matched against the effective tool name
    /// (<c>browser_task</c>) or <c>{server}/{tool}</c> (<c>foragent/browser_task</c>). For a tool
    /// that changes the world under a name with no write verb, on a server that doesn't annotate
    /// it. A matched call then follows the action rules (#871) like any other consequential call.
    /// Env: <c>AgentHost__ConsequentialActionGate__ConsequentialTools__0=foragent/browser_task</c>.
    /// </summary>
    public List<string> ConsequentialTools { get; set; } = [];

    /// <summary>
    /// Push notifications for calls waiting for approval (#881), under
    /// <c>AgentHost:ConsequentialActionGate:Push</c>. Off by default.
    /// </summary>
    public ApprovalPushOptions Push { get; set; } = new();
}

/// <summary>
/// Push notifications for calls waiting for the user's approval (#881): an ntfy topic gets one
/// message per burst of new pending actions from runs no user started (scheduled, patrol, A2A,
/// background), so an approval doesn't sit unseen until it expires. The message carries only the
/// deterministic summary, where the call came from, when it expires and a link; never the
/// arguments or a credential. Configured under <c>AgentHost:ConsequentialActionGate:Push</c>.
/// </summary>
public sealed class ApprovalPushOptions
{
    /// <summary>The origins that push when no <see cref="Origins"/> are configured.</summary>
    public static readonly IReadOnlyList<string> DefaultOrigins = ["scheduled", "a2a", "background", "unknown"];

    /// <summary>Off by default (env: <c>AgentHost__ConsequentialActionGate__Push__Enabled</c>).</summary>
    public bool Enabled { get; set; }

    /// <summary>The ntfy server's base URL. Default <c>https://ntfy.sh</c>; a self-hosted server keeps summaries in the cluster.</summary>
    public string Server { get; set; } = "https://ntfy.sh";

    /// <summary>The ntfy topic. Required: with none, pushing stays off and a warning is logged.</summary>
    public string? Topic { get; set; }

    /// <summary>
    /// The ntfy access token, sent as a bearer token. Set it only from a Kubernetes Secret, an
    /// environment variable or user-secrets (<c>AgentHost__ConsequentialActionGate__Push__Token</c>),
    /// never in a config file. Null publishes anonymously.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>
    /// The run origins (<see cref="ActionGateScope.LogName"/>) whose pending actions push. Null or
    /// empty uses <see cref="DefaultOrigins"/>: every run no user started. Add <c>user-turn</c> and
    /// <c>subagent-of-user-turn</c> to push for chat approvals too.
    /// </summary>
    /// <remarks>Null rather than a filled list: the binder appends configured items to a list's initial ones.</remarks>
    public List<string>? Origins { get; set; }

    /// <summary>
    /// The address the user opens RockBot at (the Blazor app), e.g. <c>https://rockbot.example.com</c>.
    /// The notification links to <c>{LinkUrl}/?approvals=1</c>, which opens the approvals list.
    /// Null sends no link.
    /// </summary>
    public string? LinkUrl { get; set; }

    /// <summary>
    /// How long to wait after a new pending action for more to join it, in seconds (default 60),
    /// so a patrol run that queues several actions sends one notification.
    /// </summary>
    public double BatchWindowSeconds { get; set; } = 60;

    /// <summary>
    /// Start of quiet hours, <c>HH:mm</c> in the user's time zone. With <see cref="QuietHoursEnd"/>,
    /// notifications due inside quiet hours wait until they end (and are dropped if the actions
    /// were decided or expired meanwhile). Null: no quiet hours.
    /// </summary>
    public string? QuietHoursStart { get; set; }

    /// <summary>End of quiet hours, <c>HH:mm</c> in the user's time zone.</summary>
    public string? QuietHoursEnd { get; set; }

    /// <summary>
    /// Send one reminder this many minutes before an undecided action expires. 0 (default): no reminder.
    /// </summary>
    public double ReminderBeforeExpiryMinutes { get; set; }

    /// <summary>
    /// What each action's line says: <c>summary</c> (default), the deterministic summary with
    /// argument values (<c>create_event on calendar: title=Lunch, start=…</c>); or <c>shape</c>,
    /// the argument names only (<c>create_event on calendar (title, start)</c>), for a public server.
    /// </summary>
    public string Detail { get; set; } = "summary";

    /// <summary>ntfy message priority, 1 (min) to 5 (urgent). 0 leaves the server's default (3).</summary>
    public int Priority { get; set; }

    /// <summary>The origins that push: <see cref="Origins"/>, or <see cref="DefaultOrigins"/> when none are set.</summary>
    public IReadOnlyList<string> EffectiveOrigins => Origins is { Count: > 0 } origins ? origins : DefaultOrigins;
}

/// <summary>
/// Which tool calls are consequential actions (#685): calls that change something outside the
/// agent's own state, which an information-only user message must not cause.
/// </summary>
/// <remarks>
/// A call is consequential when <see cref="ToolSideEffects.IsSideEffecting(string, string?)"/>
/// says it writes AND either
/// <list type="bullet">
///   <item>it reaches an MCP server (<c>mcp_invoke_tool</c> or a typed <c>{server}__{tool}</c>
///   wrapper) — calendar, mail, todo, file-share and every other MCP server live outside the agent;</item>
///   <item>it creates or cancels one of the agent's schedules — automation that would later
///   run with <see cref="RunOrigin.Scheduled"/> and act without a request; or</item>
///   <item>it is listed in <see cref="ConsequentialActionGateOptions.ExternalTools"/>.</item>
/// </list>
/// The gate itself also consults the operator's <see cref="ConsequentialActionGateOptions.ConsequentialTools"/>
/// and an MCP tool's explicit <c>readOnlyHint</c> / <c>destructiveHint</c> (<see cref="IToolEffectHints"/>,
/// #872), which override the name heuristic in both directions.
/// Everything else is agent-local and always allowed: <c>file_*</c> on the agent's volume
/// (drafts/), working and long-term memory, the plan, skills, rules, progress reports,
/// scripts in the sandbox, and delegation itself (<c>spawn_subagent</c>, <c>spawn_wisps</c>,
/// <c>spawn_workers</c>, <c>invoke_agent</c>) — the gate applies to what the delegate does.
/// </remarks>
public static partial class ConsequentialActions
{
    /// <summary>Tools that create or cancel the agent's own scheduled automation.</summary>
    private static readonly HashSet<string> AutomationTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "create_schedule", "cancel_schedule",
        // #848: a gate decides whether a task's LLM turn runs at all.
        "set_schedule_gate",
    };

    private const string TypedToolSeparator = "__";

    /// <summary>True when the call goes to an MCP server.</summary>
    public static bool IsMcpCall(string toolName) =>
        string.Equals(toolName, ToolSideEffects.McpInvokeToolName, StringComparison.OrdinalIgnoreCase)
        || toolName.Contains(TypedToolSeparator, StringComparison.Ordinal);

    /// <summary>True when the call creates or cancels the agent's own scheduled automation.</summary>
    public static bool IsAutomationChange(string toolName) => AutomationTools.Contains(toolName);

    /// <summary>
    /// True when a call to <paramref name="toolName"/> with <paramref name="arguments"/> (a
    /// <c>key=value</c> summary or JSON) changes something outside the agent's own state.
    /// </summary>
    public static bool IsConsequential(string toolName, string? arguments,
        IReadOnlyCollection<string>? externalTools = null)
        => IsConsequential(toolName, arguments, externalTools, hints: null);

    /// <summary>
    /// As <see cref="IsConsequential(string, string?, IReadOnlyCollection{string}?)"/>, consulting
    /// first the operator's <paramref name="consequentialTools"/> override, then the tool's own
    /// declaration (<paramref name="hints"/>, #872), before the name heuristic:
    /// <list type="number">
    ///   <item>a call matching <paramref name="consequentialTools"/> is consequential;</item>
    ///   <item>an MCP call whose tool declares its effect explicitly is consequential unless it
    ///   declares itself read-only — whatever its name says, in either direction;</item>
    ///   <item>everything else is judged as before.</item>
    /// </list>
    /// </summary>
    public static bool IsConsequential(string toolName, string? arguments,
        IReadOnlyCollection<string>? externalTools, IToolEffectHints? hints,
        IReadOnlyCollection<string>? consequentialTools = null)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;

        if (consequentialTools is { Count: > 0 }
            && MatchesConsequentialTools(toolName, arguments, consequentialTools,
                IsMcpCall(toolName) ? hints?.Resolve(toolName, arguments) : null))
            return true;

        if (hints is not null && IsMcpCall(toolName) && hints.Lookup(toolName, arguments) is { } effect)
            return effect != ToolEffect.ReadOnly;

        if (!ToolSideEffects.IsSideEffecting(toolName, arguments)) return false;
        if (IsMcpCall(toolName) || IsAutomationChange(toolName)) return true;
        return externalTools is { Count: > 0 }
               && externalTools.Contains(toolName, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when the call matches one of the <see cref="ConsequentialActionGateOptions.ConsequentialTools"/>
    /// globs: by effective tool name, or, for an MCP call, by <c>{server}/{tool}</c>. A typed
    /// wrapper's name is sanitized (dots become dashes), so <paramref name="target"/> — the real
    /// server and tool, when <see cref="IToolEffectHints.Resolve"/> knows them — is matched too.
    /// </summary>
    public static bool MatchesConsequentialTools(string toolName, string? arguments, IEnumerable<string> patterns,
        (string Server, string Tool)? target = null)
    {
        var effective = ToolSideEffects.EffectiveToolName(toolName, arguments);
        if (string.IsNullOrEmpty(effective)) effective = toolName;

        var names = new List<string>(4) { effective };
        if (IsMcpCall(toolName) && ServerOf(toolName, arguments) is { } server)
            names.Add($"{server}/{effective}");
        if (target is { } real)
        {
            names.Add(real.Tool);
            names.Add($"{real.Server}/{real.Tool}");
        }

        foreach (var pattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(pattern)) continue;
            if (names.Any(name => ActionRuleGlob.IsMatch(pattern, name))) return true;
        }

        return false;
    }

    /// <summary>The MCP server a call reaches, when it says: a typed wrapper's prefix or <c>mcp_invoke_tool</c>'s <c>server_name</c>.</summary>
    private static string? ServerOf(string toolName, string? arguments)
    {
        var sep = toolName.IndexOf(TypedToolSeparator, StringComparison.Ordinal);
        if (sep > 0) return toolName[..sep];
        return string.Equals(toolName, ToolSideEffects.McpInvokeToolName, StringComparison.OrdinalIgnoreCase)
            ? ToolSideEffects.McpInvokeServerName(arguments)
            : null;
    }

    /// <summary>True when <paramref name="call"/> succeeded and changed something outside the agent.</summary>
    public static bool IsSucceededConsequential(LoopToolCall call) =>
        call.Succeeded && IsConsequential(call.Name, call.Arguments);

    /// <summary>
    /// True when a relayed subagent call (<see cref="SubagentToolCallSummary"/>, whose name shows
    /// a generic proxy's target as <c>mcp_invoke_tool → create_event</c>) succeeded and changed
    /// something outside the agent.
    /// </summary>
    public static bool IsSucceededConsequential(SubagentToolCallSummary call)
    {
        if (!call.Succeeded || !call.ChangesState || string.IsNullOrWhiteSpace(call.Name)) return false;
        var called = RelayedCalledName(call);
        return IsMcpCall(called) || IsAutomationChange(called);
    }

    /// <summary>
    /// The tool a relayed call called: its display name before the arrow, so
    /// <c>mcp_invoke_tool → create_event</c> gives <c>mcp_invoke_tool</c>.
    /// </summary>
    public static string RelayedCalledName(SubagentToolCallSummary call)
    {
        var name = call.Name.Trim();
        var arrow = name.IndexOf('→');
        return (arrow >= 0 ? name[..arrow] : name).Trim();
    }

    /// <summary>
    /// The system a consequential call would change: the MCP server (the <c>server_name</c>
    /// argument, or the server part of a typed wrapper), "your schedules", or a generic phrase.
    /// </summary>
    public static string DescribeTarget(string toolName, string? arguments)
    {
        if (IsAutomationChange(toolName))
            return AutomationTarget;

        return ServerOf(toolName, arguments) ?? UnknownTarget;
    }

    /// <summary>What <see cref="DescribeTarget"/> returns for a change to the agent's own scheduled automation.</summary>
    /// <remarks>
    /// Stored with every pending action and compared by value, and a rule's server glob may match it,
    /// so the text keeps its wording from before schedules were renamed (#922).
    /// </remarks>
    public const string AutomationTarget = "the agent's scheduled tasks (automation that would later act without the user)";

    /// <summary>What <see cref="DescribeTarget"/> returns when the call names no MCP server.</summary>
    public const string UnknownTarget = "an external system";

    /// <summary>True when <paramref name="target"/>, from <see cref="DescribeTarget"/>, is an MCP server's name rather than a fixed phrase.</summary>
    public static bool IsServerTarget(string? target) =>
        !string.IsNullOrWhiteSpace(target)
        && !string.Equals(target, AutomationTarget, StringComparison.Ordinal)
        && !string.Equals(target, UnknownTarget, StringComparison.Ordinal);

    /// <summary>The name a consequential call is reported under: the generic proxy's target when it has one.</summary>
    public static string DisplayName(string toolName, string? arguments)
    {
        var effective = ToolSideEffects.EffectiveToolName(toolName, arguments);
        return string.Equals(toolName, ToolSideEffects.McpInvokeToolName, StringComparison.OrdinalIgnoreCase)
               && !string.IsNullOrEmpty(effective)
            ? $"{effective} (via {toolName})"
            : toolName;
    }

    /// <summary>The tool result a refused call returns instead of running (#685).</summary>
    /// <remarks>
    /// The refusal names RockBot as the one refusing: models read "would change todo but the user
    /// did not ask" as the todo service refusing, and told the user the service had blocked them.
    /// </remarks>
    public static string BuildRefusal(string toolName, string? arguments)
    {
        var target = DescribeTarget(toolName, arguments);
        return $"Not run: {DisplayName(toolName, arguments)} would change {target} but the user did not ask for that. " +
               $"RockBot's own action gate stopped this call before it reached {target}; {target} did not refuse it. " +
               "The gate did not read the user's latest message as a request for this change. " +
               "Propose it to the user in one sentence (what, when, where) and wait for them to ask. " +
               "Do not retry this call or route it through another tool.";
    }

    /// <summary>True when <paramref name="result"/> is a refusal built by <see cref="BuildRefusal"/>.</summary>
    public static bool IsRefusal(string? result) =>
        result is not null && result.StartsWith("Not run: ", StringComparison.Ordinal)
                           && result.Contains("but the user did not ask for that", StringComparison.Ordinal);

    private const string PendingPrefix = "Awaiting the user's approval: ";

    /// <summary>
    /// The tool result a call queued for the user's approval returns instead of running (#871). Like
    /// the refusal, it names RockBot's gate as the one holding the call, so the model doesn't tell
    /// the user the target service refused it.
    /// </summary>
    public static string BuildPendingResult(string toolName, string? arguments, PendingActionTicket ticket,
        PendingActionReason reason)
    {
        var target = DescribeTarget(toolName, arguments);
        var why = reason == PendingActionReason.Rule
            ? "An action rule the user set requires their approval for this change."
            : "The gate did not read the user's latest message as a request for this change.";
        var queued = ticket.Reused ? "This exact call was already queued" : "RockBot's action gate queued this exact call";
        return $"{PendingPrefix}{DisplayName(toolName, arguments)} would change {target}. {why} " +
               $"{queued} for the user's approval (approval id {ticket.Id}); it has not run yet, and {target} did not refuse it. " +
               "The user sees an approval card with Approve and Reject; if they approve, RockBot runs the call exactly as queued and reports the result. " +
               "Tell the user in one sentence what is waiting for their OK (what, when, where). " +
               "Do not retry this call, change it, or route it through another tool.";
    }

    /// <summary>True when <paramref name="result"/> was built by <see cref="BuildPendingResult"/>.</summary>
    public static bool IsPendingApproval(string? result) =>
        result is not null && result.StartsWith(PendingPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The tool result when a rule requires approval but the call can't be queued (#871): no approval
    /// queue in this host, or the dispatch site couldn't supply the exact arguments to replay.
    /// </summary>
    public static string BuildApprovalUnavailable(string toolName, string? arguments, string? ruleId)
    {
        var target = DescribeTarget(toolName, arguments);
        return $"Not run: {DisplayName(toolName, arguments)} would change {target}, and an action rule the user set (rule '{ruleId}') requires their approval first, which RockBot can't queue for this call. " +
               $"RockBot's own action gate stopped this call before it reached {target}; {target} did not refuse it. " +
               "Propose it to the user in one sentence (what, when, where) and wait for them to approve. " +
               "Do not retry this call or route it through another tool.";
    }
    /// <summary>The tool result a call refused by a <c>never</c> autonomy rule returns (#871).</summary>
    public static string BuildRuleRefusal(string toolName, string? arguments, string ruleId)
    {
        var target = DescribeTarget(toolName, arguments);
        return $"Not run: {DisplayName(toolName, arguments)} would change {target}, and an action rule the user set (rule '{ruleId}') forbids that. " +
               $"RockBot's own action gate stopped this call before it reached {target}; {target} did not refuse it. " +
               "Tell the user the rule blocked it; only the user can change the rule. " +
               "Do not retry this call or route it through another tool.";
    }
}

/// <summary>
/// Decides whether a tool call may run (#685). Consulted by every tool dispatch site — the native
/// <see cref="RockBotFunctionInvokingChatClient"/>, the text-based loop in
/// <see cref="AgentLoopRunner"/>, and wisp direct steps — through <see cref="ActionGateContext.Check"/>.
/// </summary>
public interface IConsequentialActionGate
{
    /// <summary>
    /// Null when the call may run; otherwise the tool result to return instead of running it.
    /// </summary>
    /// <param name="toolName">The tool name as called.</param>
    /// <param name="arguments">A <c>key=value</c> summary or JSON of the arguments; may be null.</param>
    /// <param name="scope">The run's scope; null allows the call.</param>
    /// <param name="cancellationToken">Cancels a decision-model call.</param>
    ValueTask<string?> CheckAsync(string toolName, string? arguments, ActionGateScope? scope,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="CheckAsync(string, string?, ActionGateScope?, CancellationToken)"/>, with the exact
    /// arguments a call queued for approval (#871) would replay. Gates that don't queue ignore them.
    /// </summary>
    ValueTask<string?> CheckAsync(GateCall call, ActionGateScope? scope, CancellationToken cancellationToken = default) =>
        CheckAsync(call.ToolName, call.Arguments, scope, cancellationToken);
}

/// <summary>
/// The default <see cref="IConsequentialActionGate"/>. For each consequential call
/// (<see cref="ConsequentialActions.IsConsequential"/>) it looks up the autonomy level (#871): the
/// most specific user-set rule (<see cref="IActionRuleSource"/>), else the origin's default —
/// <c>if-asked</c> for runs that trace back to a user message, <c>auto</c> for schedules,
/// patrol, A2A tasks and background work (#685's behaviour).
/// <list type="bullet">
///   <item><c>auto</c> runs the call.</item>
///   <item><c>if-asked</c> runs it when the originating user message asked for the change; otherwise
///   it is held for approval. A run with no user message holds it.</item>
///   <item><c>ask</c> always holds it for approval.</item>
///   <item><c>never</c> refuses it.</item>
/// </list>
/// A held call is queued for the user's approval (<see cref="IPendingActionQueue"/>) with its exact
/// arguments, and the tool result says so. Without a queue, or for a call whose exact arguments the
/// dispatch site can't supply, the call is refused as in #685.
/// </summary>
/// <remarks>
/// The information-only reading comes from a regex verb list, which misses requests it has no verb
/// for ("mark them complete now" was refused in 0.16.14-preview.2). Before holding a call back, the
/// gate asks the decision model (<see cref="IDecisionService"/>), when one is configured, whether the
/// user asked for this change. The answer is cached per run and effective tool name, so a turn
/// that completes five todos asks once.
/// </remarks>
public sealed class ConsequentialActionGate(
    IOptions<AgentHostOptions> options,
    ILogger<ConsequentialActionGate>? logger = null,
    IDecisionService? decisions = null,
    IActionRuleSource? rules = null,
    IPendingActionQueue? pendingActions = null,
    IToolEffectHints? effectHints = null,
    ToolEffectClassifier? toolEffects = null) : IConsequentialActionGate
{
    private const double DefaultThreshold = 0.5;

    // #884: the same classification the evaluator, tier escalation and the registries use.
    private readonly ToolEffectClassifier _toolEffects = toolEffects ?? new ToolEffectClassifier(effectHints, options);

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private readonly IDecisionService _decisions = decisions ?? NullDecisionService.Instance;

    /// <inheritdoc />
    public ValueTask<string?> CheckAsync(string toolName, string? arguments, ActionGateScope? scope,
        CancellationToken cancellationToken = default) =>
        CheckAsync(new GateCall(toolName, arguments), scope, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<string?> CheckAsync(GateCall call, ActionGateScope? scope,
        CancellationToken cancellationToken = default)
    {
        var (toolName, arguments) = (call.ToolName, call.Arguments);
        var gateOptions = options.Value.ConsequentialActionGate;
        if (!gateOptions.Enabled || scope is null)
            return null;
        if (!_toolEffects.IsConsequential(toolName, arguments))
            return null;

        var effective = ToolSideEffects.EffectiveToolName(toolName, arguments);
        if (string.IsNullOrEmpty(effective)) effective = toolName;
        var display = ConsequentialActions.DisplayName(toolName, arguments);
        var target = ConsequentialActions.DescribeTarget(toolName, arguments);
        var ruleSet = rules is null ? ActionRuleSet.Empty : await rules.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var (level, rule) = ruleSet.Resolve(effective, target, scope.Origin);
        var origin = ActionGateScope.LogName(scope.Origin);

        PendingActionReason reason;
        switch (level)
        {
            case ActionAutonomyLevel.Auto:
                return null;

            case ActionAutonomyLevel.Never:
                _logger.LogInformation("Consequential action refused by rule {Rule}: {Tool} (origin={Origin})",
                    rule?.Id, display, origin);
                HostDiagnostics.ActionGateNever.Add(1,
                    new KeyValuePair<string, object?>("rockbot.tool.name", effective),
                    new KeyValuePair<string, object?>("rockbot.action_gate.origin", origin));
                return ConsequentialActions.BuildRuleRefusal(toolName, arguments, rule?.Id ?? "never");

            case ActionAutonomyLevel.IfAsked when scope.RequiresUserInstruction:
                if (scope.UserAskedFor != UserRequestKind.InformationOnly)
                    return null;
                // A request with no user words (a relayed approval's turn, #871) gets no second opinion.
                if (scope.Request is { } request && !string.IsNullOrWhiteSpace(request.UserRequest)
                    && _decisions.IsEnabled(DecisionPurposes.ActionGate))
                {
                    var asked = await request.Decisions.GetOrAdd(effective,
                        _ => AskDecisionModelAsync(request, toolName, arguments, display, gateOptions.AllowOnDecisionFailure,
                            cancellationToken)).ConfigureAwait(false);
                    if (asked) return null;
                }
                // Even under an if-asked rule, approval is needed only because the message didn't ask.
                reason = PendingActionReason.NotAsked;
                break;

            default:
                // ask, or if-asked on a run no user message started: nobody asked, so ask.
                reason = PendingActionReason.Rule;
                break;
        }

        // The exact arguments are only built now that the call is held (#871): most calls never get here.
        var argumentsJson = pendingActions is not null ? call.ResolveArgumentsJson() : null;
        var pending = argumentsJson is not null
            ? new PendingActionRequest
            {
                ToolName = toolName,
                EffectiveToolName = effective,
                DisplayName = display,
                Target = target,
                ArgumentsJson = argumentsJson,
                Origin = scope.Origin,
                UserAskedFor = scope.UserAskedFor,
                SessionId = scope.SessionId,
                RunSessionId = ToolCallSessionContext.SessionId,
                Reason = reason,
                RuleId = rule?.Id,
            }
            : null;

        // A call that can't succeed as it stands (a required argument left out) goes back to the
        // model to fix now, before it reaches the user: approving it would only run it to fail.
        // The corrected call comes through the gate again and is queued then.
        if (pending is not null)
        {
            string? invalid = null;
            try
            {
                invalid = await pendingActions!.ValidateAsync(pending, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not check {Tool} before queuing it; queuing it unchecked", display);
            }
            if (invalid is not null)
            {
                _logger.LogInformation("Not queuing {Tool} for approval: the call is invalid as it stands", display);
                return invalid;
            }
        }

        _logger.LogInformation(
            "Consequential action gated: {Tool} (originating request: {UserAskedFor}, origin={Origin}, level={Level}, rule={Rule})",
            display, CompletionEvalTriggers.LogName(scope.UserAskedFor ?? UserRequestKind.Instruction),
            origin, ActionAutonomyLevels.Name(level), rule?.Id ?? "(default)");
        HostDiagnostics.ConsequentialActionGated.Add(1,
            new KeyValuePair<string, object?>("rockbot.tool.name", effective),
            new KeyValuePair<string, object?>("rockbot.action_gate.origin", origin));

        if (pending is not null)
        {
            PendingActionTicket? ticket = null;
            try
            {
                ticket = await pendingActions!.EnqueueAsync(pending, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not queue {Tool} for approval; refusing it instead", display);
            }

            if (ticket is not null)
                return ConsequentialActions.BuildPendingResult(toolName, arguments, ticket, reason);
        }

        return reason == PendingActionReason.Rule
            ? ConsequentialActions.BuildApprovalUnavailable(toolName, arguments, rule?.Id)
            : ConsequentialActions.BuildRefusal(toolName, arguments);
    }

    private async Task<bool> AskDecisionModelAsync(ActionGateRequest request, string toolName, string? arguments,
        string display, bool allowOnFailure, CancellationToken cancellationToken)
    {
        var query = new UserIntentQuery(request.UserRequest, request.PreviousAgentMessage, display,
            ConsequentialActions.DescribeTarget(toolName, arguments), arguments);
        var result = await _decisions.DecideAsync(query.ToDecisionRequest(), cancellationToken).ConfigureAwait(false);
        var probability = result?.Probability(UserIntentQuery.QuestionName);
        var threshold = _decisions.ThresholdFor(DecisionPurposes.ActionGate, DefaultThreshold);

        string outcome;
        bool asked;
        if (probability is null)
        {
            asked = allowOnFailure;
            outcome = asked ? "allowed-on-failure" : "refused-on-failure";
            _logger.LogWarning("Decision model unavailable for {Tool}; {Outcome}", display, outcome);
        }
        else
        {
            asked = probability.Value >= threshold;
            outcome = asked ? "allowed" : "refused";
            _logger.LogInformation(
                "Decision model: user asked for {Tool}? p={Probability:0.000} threshold={Threshold:0.00} → {Outcome}",
                display, probability.Value, threshold, outcome);
        }

        HostDiagnostics.ConsequentialActionDecisions.Add(1,
            new KeyValuePair<string, object?>("rockbot.tool.name", ToolSideEffects.EffectiveToolName(toolName, arguments)),
            new KeyValuePair<string, object?>("rockbot.action_gate.decision", outcome));
        return asked;
    }
}

/// <summary>
/// Ambient per-async-flow scope and gate of the running loop (#685). Set by
/// <see cref="AgentLoopRunner.RunAsync"/>; read at every tool dispatch site, which is how the
/// singleton function-invoking client and wisp executor reach per-run state. Wisps and workers run
/// inside their parent's tool call and inherit it; <c>SubagentManager</c> captures it at spawn.
/// </summary>
public static class ActionGateContext
{
    private sealed record State(ActionGateScope Scope, IConsequentialActionGate Gate);

    private static readonly AsyncLocal<State?> Current = new();

    /// <summary>The scope of the loop running on this async flow, or null outside a loop.</summary>
    public static ActionGateScope? Scope => Current.Value?.Scope;

    /// <summary>Binds <paramref name="scope"/> and <paramref name="gate"/> to the current async flow until disposed.</summary>
    public static IDisposable Set(ActionGateScope scope, IConsequentialActionGate gate)
    {
        var previous = Current.Value;
        Current.Value = new State(scope, gate);
        return new Restore(previous);
    }

    /// <summary>
    /// Null when the call may run (or no loop is running on this flow); otherwise the refusal to
    /// return as the tool result instead of running it.
    /// </summary>
    public static ValueTask<string?> CheckAsync(string toolName, string? arguments,
        CancellationToken cancellationToken = default) =>
        Current.Value is { } state
            ? state.Gate.CheckAsync(toolName, arguments, state.Scope, cancellationToken)
            : ValueTask.FromResult<string?>(null);

    /// <summary>
    /// As <see cref="CheckAsync(string, string?, CancellationToken)"/>, with the call's exact
    /// arguments, so a call the gate holds back can be queued for the user's approval (#871).
    /// </summary>
    public static ValueTask<string?> CheckAsync(GateCall call, CancellationToken cancellationToken = default) =>
        Current.Value is { } state
            ? state.Gate.CheckAsync(call, state.Scope, cancellationToken)
            : ValueTask.FromResult<string?>(null);

    /// <summary>
    /// The exact JSON a registry or wrapper executor would receive for <paramref name="arguments"/>:
    /// serialized the way <c>RegistryToolFunction</c> does, <c>{}</c> when there are none (#871).
    /// </summary>
    public static string SerializeArguments(IEnumerable<KeyValuePair<string, object?>>? arguments)
    {
        var dict = arguments?.ToDictionary(k => k.Key, k => k.Value);
        return dict is { Count: > 0 } ? System.Text.Json.JsonSerializer.Serialize(dict) : "{}";
    }

    private sealed class Restore(State? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
