using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RockBot.Host;

/// <summary>
/// The one answer to "does this call change something?" (#884). Wraps the MCP servers' own tool
/// annotations (<see cref="IToolEffectHints"/>, #872), the operator's
/// <see cref="ConsequentialActionGateOptions.ConsequentialTools"/> and
/// <see cref="ConsequentialActionGateOptions.ExternalTools"/>, and the name heuristic
/// (<see cref="ToolSideEffects"/>), so the action gate, the completion evaluator, tier escalation,
/// the fetch registry, the session-work registry and the wisp paths all agree about the same call.
/// </summary>
/// <remarks>
/// The rule, in order:
/// <list type="number">
///   <item>a call matching <see cref="ConsequentialActionGateOptions.ConsequentialTools"/> is a change;</item>
///   <item>an MCP call whose tool declares its effect explicitly follows that declaration, in both
///   directions, whatever its name says;</item>
///   <item>everything else is judged by the name heuristic, as before.</item>
/// </list>
/// <see cref="Heuristic"/> has no hints and no options: it gives exactly the static
/// <see cref="ToolSideEffects"/> / <see cref="ConsequentialActions"/> answers, and is what a caller
/// constructed without one falls back to.
/// </remarks>
public sealed class ToolEffectClassifier
{
    private readonly IToolEffectHints? _hints;
    private readonly IOptions<AgentHostOptions>? _options;

    /// <summary>The name heuristic alone: no annotations, no operator overrides.</summary>
    public static ToolEffectClassifier Heuristic { get; } = new(hints: null, options: null);

    /// <summary>Creates a classifier over <paramref name="hints"/> and the gate options in <paramref name="options"/>.</summary>
    public ToolEffectClassifier(IToolEffectHints? hints, IOptions<AgentHostOptions>? options)
    {
        _hints = hints;
        _options = options;
    }

    /// <summary>The annotations this classifier consults, or null.</summary>
    public IToolEffectHints? Hints => _hints;

    private ConsequentialActionGateOptions? GateOptions => _options?.Value.ConsequentialActionGate;

    /// <summary>
    /// True when a call to <paramref name="toolName"/> with <paramref name="arguments"/> (a
    /// <c>key=value</c> summary or JSON, may be null) changes something outside the agent's own state.
    /// </summary>
    public bool IsSideEffecting(string toolName, string? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;
        return Explicit(toolName, arguments) ?? ToolSideEffects.IsSideEffecting(toolName, arguments);
    }

    /// <summary>
    /// What the operator or the tool itself says about a call, before any name heuristic: true for
    /// a <see cref="ConsequentialActionGateOptions.ConsequentialTools"/> match or an MCP tool that
    /// declares it writes, false for one that declares itself read-only, null when neither says.
    /// For callers with their own fallback rule (<see cref="RunFetchRegistry"/>).
    /// </summary>
    public bool? Explicit(string toolName, string? arguments)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return null;
        if (MatchesConsequentialTools(toolName, arguments)) return true;
        return Declared(toolName, arguments) is { } effect ? effect != ToolEffect.ReadOnly : null;
    }

    /// <summary>As <see cref="Explicit(string, string?)"/> for structured <paramref name="arguments"/>.</summary>
    public bool? Explicit(string toolName, IEnumerable<KeyValuePair<string, object?>>? arguments) =>
        _hints is null && GateOptions is null ? null : Explicit(toolName, TargetSummary(toolName, arguments));

    /// <summary>
    /// True when <paramref name="call"/> changed something outside the agent's own state, or tried
    /// to; a batch tool counts when any call it made (<see cref="LoopToolCall.Nested"/>) does.
    /// </summary>
    public bool IsSideEffecting(LoopToolCall call) =>
        IsSideEffecting(call.Name, call.Arguments)
        || (call.Nested?.Any(IsSideEffecting) ?? false);

    /// <summary>
    /// As <see cref="IsSideEffecting(string, string?)"/> for structured <paramref name="arguments"/>.
    /// <paramref name="effectiveName"/> is the name that was classified: the inner tool for
    /// <c>mcp_invoke_tool</c>, the tool part of a typed wrapper.
    /// </summary>
    public bool IsSideEffecting(string toolName, IEnumerable<KeyValuePair<string, object?>>? arguments,
        out string effectiveName)
    {
        var heuristic = ToolSideEffects.IsSideEffecting(toolName, arguments, out effectiveName);
        return Explicit(toolName, arguments) ?? heuristic;
    }

    /// <summary>
    /// True when the call is a consequential action (#685): a change outside the agent, which the
    /// action gate decides on. See <see cref="ConsequentialActions.IsConsequential(string, string?, IReadOnlyCollection{string}?, IToolEffectHints?, IReadOnlyCollection{string}?)"/>.
    /// </summary>
    public bool IsConsequential(string toolName, string? arguments) =>
        ConsequentialActions.IsConsequential(toolName, arguments, GateOptions?.ExternalTools, _hints,
            GateOptions?.ConsequentialTools);

    /// <summary>True when <paramref name="call"/> succeeded and was a consequential action.</summary>
    public bool IsSucceededConsequential(LoopToolCall call) =>
        call.Succeeded && IsConsequential(call.Name, call.Arguments);

    /// <summary>
    /// True when a relayed subagent call (<see cref="SubagentToolCallSummary"/>) succeeded and was a
    /// consequential action: what <see cref="ConsequentialActions.IsSucceededConsequential(SubagentToolCallSummary)"/>
    /// counts (MCP and automation changes), plus a state-changing call to a tool the operator lists
    /// in <see cref="ConsequentialActionGateOptions.ExternalTools"/> or
    /// <see cref="ConsequentialActionGateOptions.ConsequentialTools"/>, as for the agent's own calls.
    /// </summary>
    public bool IsSucceededConsequential(SubagentToolCallSummary call)
    {
        if (ConsequentialActions.IsSucceededConsequential(call)) return true;
        if (!call.Succeeded || !call.ChangesState || string.IsNullOrWhiteSpace(call.Name)) return false;

        var called = ConsequentialActions.RelayedCalledName(call);
        return (GateOptions?.ExternalTools is { Count: > 0 } external
                && external.Contains(called, StringComparer.OrdinalIgnoreCase))
               || MatchesConsequentialTools(called, call.Arguments);
    }

    /// <summary>
    /// True only when a call to MCP tool <paramref name="tool"/> (on <paramref name="server"/>, when
    /// known) is known to only read, for checks nobody reviews (#848). The name must read as a read
    /// (<see cref="ToolSideEffects.IsKnownReadOnlyName"/>); annotations and the operator's list can
    /// only take that away. A <see cref="ConsequentialActionGateOptions.ConsequentialTools"/> match or
    /// a tool that declares it writes is never a known read, but a <c>readOnlyHint: true</c> on a tool
    /// named as a write does not make it one: MCP annotations are hints from the server, and nobody
    /// reviews what runs here.
    /// </summary>
    public bool IsKnownReadOnly(string? server, string tool)
    {
        if (string.IsNullOrWhiteSpace(tool) || !ToolSideEffects.IsKnownReadOnlyName(tool)) return false;

        var (name, arguments) = string.IsNullOrWhiteSpace(server)
            ? (tool, (string?)null)
            : (ToolSideEffects.McpInvokeToolName, $"server_name={server}, tool_name={tool}");

        if (MatchesConsequentialTools(name, arguments)) return false;
        return Declared(name, arguments) is not ({ } effect and not ToolEffect.ReadOnly);
    }

    /// <summary>The effect an MCP call's tool declares explicitly, or null.</summary>
    public ToolEffect? Declared(string toolName, string? arguments) =>
        _hints is not null && ConsequentialActions.IsMcpCall(toolName) ? _hints.Lookup(toolName, arguments) : null;

    private bool MatchesConsequentialTools(string toolName, string? arguments) =>
        GateOptions?.ConsequentialTools is { Count: > 0 } patterns
        && ConsequentialActions.MatchesConsequentialTools(toolName, arguments, patterns,
            ConsequentialActions.IsMcpCall(toolName) ? _hints?.Resolve(toolName, arguments) : null);

    /// <summary>
    /// A <c>key=value</c> summary naming an <c>mcp_invoke_tool</c> call's target, which is all the
    /// hints and the globs read; null for any other call.
    /// </summary>
    private static string? TargetSummary(string toolName, IEnumerable<KeyValuePair<string, object?>>? arguments)
    {
        if (!string.Equals(toolName, ToolSideEffects.McpInvokeToolName, StringComparison.OrdinalIgnoreCase)
            || arguments is null)
            return null;

        string? server = null, tool = null;
        foreach (var (key, value) in arguments)
        {
            if (string.Equals(key, "server_name", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "serverName", StringComparison.OrdinalIgnoreCase))
                server = AsString(value);
            else if (string.Equals(key, "tool_name", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(key, "toolName", StringComparison.OrdinalIgnoreCase))
                tool = AsString(value);
        }

        return $"server_name={server}, tool_name={tool}";
    }

    private static string? AsString(object? value) => value switch
    {
        null => null,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        _ => value.ToString(),
    };
}
