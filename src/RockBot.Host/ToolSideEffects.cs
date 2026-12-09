using System.Text.Json;
using System.Text.RegularExpressions;

namespace RockBot.Host;

/// <summary>
/// Conservative name-based classification of whether a tool call changes something outside the
/// agent's own scratch state — a file, a calendar, a mailbox, an MCP server's data — by the verb in
/// the tool's name. This is the name heuristic alone: callers go through
/// <see cref="ToolEffectClassifier"/> (#884), which prefers an MCP tool's explicit
/// <c>readOnlyHint</c> / <c>destructiveHint</c> (#872) and the operator's
/// <see cref="ConsequentialActionGateOptions.ConsequentialTools"/>, and falls back to this.
/// </summary>
/// <remarks>
/// Rules, in order:
/// <list type="number">
///   <item>Generic proxies are unwrapped: <c>mcp_invoke_tool</c> is classified by its
///   <c>tool_name</c> argument, a typed wrapper <c>{server}__{tool}</c> by its tool part.</item>
///   <item>The agent's own bookkeeping (plan, working memory, long-term memory, progress
///   reports, session settings, the MCP hand-back answer) and delegation never count — they change
///   nothing the user asked for, and counting them would run the evaluator (or escalate the tier)
///   on every turn that saves a memory.</item>
///   <item>A name whose first word is a read verb (<c>get</c>, <c>list</c>, <c>search</c>, …) is
///   read-only, so <c>get_file_base64</c> or <c>list_completed</c> do not count.</item>
///   <item>Otherwise the call is side-effecting when any word of the name is a write verb
///   (<c>write</c>, <c>edit</c>, <c>update</c>, <c>delete</c>, <c>upload</c>, <c>send</c>, …).</item>
/// </list>
/// Unknown names with no write verb are treated as read-only: the gate errs toward not spending
/// an evaluator call or a tier escalation, and other triggers still cover a turn that claims work
/// it didn't do.
/// </remarks>
public static partial class ToolSideEffects
{
    /// <summary>The generic MCP proxy whose real target is in its <c>tool_name</c> argument.</summary>
    public const string McpInvokeToolName = "mcp_invoke_tool";

    private const string TypedToolSeparator = "__";

    /// <summary>
    /// The agent's own bookkeeping tools. They write, but only to the agent's scratch, memory or
    /// session state — never to an artifact the user is waiting on.
    /// </summary>
    private static readonly HashSet<string> BookkeepingTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "plan_set", "plan_update",
        // The plan tools' retired names (#921, aliases dropped in #931): a stray call now fails as
        // an unknown tool, but it must not count as a write and escalate the turn.
        "task_create", "task_update",
        "report_progress", "feedback",
        "save_to_working_memory", "edit_working_memory", "delete_from_working_memory",
        "save_memory", "edit_memory", "edit_memory_tags", "delete_memory", "update_memory_importance", "memory",
        "resume_memory_consolidation",
        "set_timezone",
        "cancel_subagent", "spawn_workers",
        "mcp_answer",
    };

    /// <summary>
    /// Tools that start work whose result arrives later. Not side-effecting themselves; the
    /// evaluator skips the spawning loop and checks the synthesis turn instead.
    /// </summary>
    private static readonly HashSet<string> DelegationTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "spawn_subagent", "invoke_agent",
    };

    private static readonly HashSet<string> ReadVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "get", "list", "search", "read", "find", "fetch", "query", "describe", "lookup", "look",
        "check", "view", "browse", "analyze", "analyse", "inspect", "count", "show", "preview",
        "download", "export", "peek", "stat", "resolve", "validate", "estimate", "current",
        "summarize", "summarise", "explain", "whoami", "ping", "status", "info", "scan", "load",
        "recall", "retrieve", "render", "convert", "translate", "compare", "diff", "test",
    };

    private static readonly HashSet<string> WriteVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "write", "edit", "update", "create", "delete", "remove", "move", "rename", "copy",
        "upload", "send", "post", "put", "patch", "set", "add", "insert", "append", "save",
        "cancel", "schedule", "reschedule", "publish", "reply", "forward", "share", "unshare",
        "trash", "untrash", "archive", "unarchive", "apply", "modify", "replace", "merge",
        "commit", "push", "deploy", "respond", "accept", "decline", "mark", "label", "unlabel",
        "assign", "unassign", "complete", "uncomplete", "restore", "register", "unregister",
        "import", "reset", "drop", "truncate", "overwrite", "upsert", "attach", "submit", "book",
        "invite", "promote", "draft", "rewrite", "revise", "execute", "run", "clear", "approve",
        "reject", "transfer", "pay", "purchase", "order", "enable", "disable", "start", "stop",
        "restart", "kill", "purge", "revoke", "grant", "subscribe", "unsubscribe", "tag", "untag",
        "close", "install", "uninstall", "store", "change", "dismiss",
    };

    /// <summary>
    /// Reads of the agent's own memory, working memory, skills and tool guides. Nearly every
    /// turn opens with some of these (briefing queue, active plans), so they say nothing about
    /// whether the thread is doing real work. Compared in snake_case, so the PascalCase names
    /// some paths log match too.
    /// </summary>
    private static readonly HashSet<string> ContextReadTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "search_memory", "search_working_memory", "get_from_working_memory",
        "list_skills", "get_skill", "get_skill_resource",
        "list_tool_guides", "get_tool_guide",
    };

    /// <summary>
    /// Instant lookups that answer a one-line question ("what time is it in Tokyo?") without
    /// touching anything the user is working on. A turn that only uses these is small talk, so
    /// it should not keep the thread on Balanced (#729). Compared in snake_case.
    /// </summary>
    private static readonly HashSet<string> TrivialUtilityTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "convert_time", "get_agent_name", "ping",
    };

    /// <summary>
    /// True when <paramref name="call"/> is work on the user's behalf rather than the agent's
    /// own context loading, bookkeeping or an instant utility lookup (<c>convert_time</c>):
    /// any external call (MCP, web, files, scripts), read or
    /// write, and delegation. A user turn that made one keeps the session's tier at Balanced for
    /// the next few turns (#729), even when the turn itself was routed Balanced and so never
    /// escalated mid-turn.
    /// </summary>
    public static bool IsThreadWork(LoopToolCall call)
    {
        if (string.IsNullOrWhiteSpace(call.Name)) return false;
        var name = string.Join('_', SplitWords(call.Name));

        // spawn_workers is bookkeeping for side effects — its workers' calls run in their own
        // loops and are judged there — but it hands real work to them, and those calls never
        // reach this turn's ledger. Without this a turn whose only work is a worker batch
        // would record Low and the thread would decay mid-task.
        if (string.Equals(name, SpawnWorkersToolName, StringComparison.OrdinalIgnoreCase)) return true;

        return !IsBookkeeping(name) && !ContextReadTools.Contains(name) && !TrivialUtilityTools.Contains(name);
    }

    private const string SpawnWorkersToolName = "spawn_workers";

    /// <summary>True when the call is one the agent uses to delegate (<c>spawn_subagent</c>, <c>invoke_agent</c>).</summary>
    public static bool IsDelegation(string toolName) => DelegationTools.Contains(toolName);

    /// <summary>
    /// True when a call to <paramref name="toolName"/> made on the current flow hands work off and
    /// its result arrives later: a delegation tool, except <c>invoke_agent</c> where agent calls
    /// return their answer inline (<see cref="A2AInlineResultContext"/>: a wisp, a subagent run, #916).
    /// </summary>
    public static bool DelegatesLater(string toolName) =>
        IsDelegation(toolName)
        && !(A2AInlineResultContext.IsActive
             && string.Equals(toolName, InvokeAgentToolName, StringComparison.OrdinalIgnoreCase));

    /// <summary>The A2A caller tool.</summary>
    public const string InvokeAgentToolName = "invoke_agent";

    /// <summary>True when the call is the agent's own bookkeeping (plan, memory, progress).</summary>
    public static bool IsBookkeeping(string toolName) => BookkeepingTools.Contains(toolName);

    /// <summary>
    /// True when the local tool <paramref name="toolName"/> changes only the agent's own state: its
    /// per-run plan, working or long-term memory, progress reports, session settings. The
    /// completion evaluator is told these are never external changes (#763). The name is not
    /// unwrapped: a <c>plan_set</c> reached through <c>mcp_invoke_tool</c> or a typed
    /// <c>{server}__{tool}</c> wrapper runs on an MCP server and may change external data, so it
    /// never matches. Bookkeeping that reaches past the agent is excluded too: <c>spawn_workers</c>
    /// hands real work to workers, and <c>mcp_answer</c> delivers an answer to the MCP caller.
    /// </summary>
    public static bool IsAgentOwnStateName(string toolName) =>
        IsBookkeeping(toolName)
        && !string.Equals(toolName, SpawnWorkersToolName, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(toolName, McpAnswerToolName, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="call"/> is a local tool that changes only the agent's own state (#763); see <see cref="IsAgentOwnStateName"/>.</summary>
    public static bool IsAgentOwnState(LoopToolCall call) => IsAgentOwnStateName(call.Name);

    private const string McpAnswerToolName = "mcp_answer";

    /// <summary>
    /// True when <paramref name="call"/> changed something outside the agent's own state, or tried
    /// to. A batch tool such as <c>spawn_wisps</c> counts as changing state when any call it made
    /// on the agent's behalf (<see cref="LoopToolCall.Nested"/>, #686) does.
    /// </summary>
    public static bool IsSideEffecting(LoopToolCall call) =>
        IsSideEffecting(call.Name, call.Arguments)
        || (call.Nested?.Any(IsSideEffecting) ?? false);

    /// <summary>
    /// True when a call to <paramref name="toolName"/> with <paramref name="arguments"/> (a
    /// <c>key=value</c> summary or JSON, may be null) changed something outside the agent's own state.
    /// </summary>
    public static bool IsSideEffecting(string toolName, string? arguments = null)
        => IsSideEffectingName(EffectiveToolName(toolName, arguments));

    /// <summary>
    /// True when a call to <paramref name="toolName"/> with structured <paramref name="arguments"/>
    /// changes external state. <paramref name="effectiveName"/> is the name that was classified —
    /// the inner tool for <c>mcp_invoke_tool</c>, the tool part of a typed wrapper.
    /// </summary>
    public static bool IsSideEffecting(
        string toolName,
        IEnumerable<KeyValuePair<string, object?>>? arguments,
        out string effectiveName)
    {
        effectiveName = toolName;
        if (string.IsNullOrWhiteSpace(toolName))
            return false;

        if (string.Equals(toolName, McpInvokeToolName, StringComparison.OrdinalIgnoreCase))
        {
            var inner = arguments?.FirstOrDefault(a =>
                string.Equals(a.Key, "tool_name", StringComparison.OrdinalIgnoreCase)).Value;
            var innerName = inner switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
                _ => inner?.ToString(),
            };
            if (string.IsNullOrWhiteSpace(innerName))
                return false;
            effectiveName = innerName;
            return IsSideEffectingName(innerName);
        }

        effectiveName = EffectiveToolName(toolName, arguments: null);
        return IsSideEffectingName(effectiveName);
    }

    /// <summary>
    /// True only when <paramref name="toolName"/> (unwrapped from a typed <c>{server}__{tool}</c>
    /// name) starts with a read verb (<c>get</c>, <c>list</c>, <c>search</c>, …) and has no write
    /// verb after it. Stricter than <c>!IsSideEffectingName</c>, which lets an unknown name with no
    /// verb pass as read-only: use this where nobody reviews the call before it runs (#848).
    /// </summary>
    public static bool IsKnownReadOnlyName(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;
        var words = SplitWords(EffectiveToolName(toolName, null));
        return words.Count > 0 && ReadVerbs.Contains(words[0]) && !words.Skip(1).Any(WriteVerbs.Contains);
    }

    /// <summary>True when the tool name alone (already unwrapped) marks a side-effecting call.</summary>
    public static bool IsSideEffectingName(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;
        if (IsBookkeeping(toolName) || IsDelegation(toolName)) return false;

        var words = SplitWords(toolName);
        if (words.Count == 0) return false;
        if (ReadVerbs.Contains(words[0])) return false;
        return words.Any(WriteVerbs.Contains);
    }

    /// <summary>
    /// The name a call should be judged by: the <c>tool_name</c> argument of <c>mcp_invoke_tool</c>,
    /// the tool part of a typed <c>{server}__{tool}</c> wrapper, or the name itself.
    /// </summary>
    public static string EffectiveToolName(string toolName, string? arguments)
    {
        if (string.Equals(toolName, McpInvokeToolName, StringComparison.OrdinalIgnoreCase))
        {
            var match = arguments is null ? null : InnerToolNameRegex().Match(arguments);
            return match is { Success: true } ? match.Groups["name"].Value : string.Empty;
        }

        var sep = toolName.IndexOf(TypedToolSeparator, StringComparison.Ordinal);
        return sep >= 0 ? toolName[(sep + TypedToolSeparator.Length)..] : toolName;
    }

    /// <summary>
    /// The <c>server_name</c> argument of an <c>mcp_invoke_tool</c> call, from a <c>key=value</c>
    /// summary or JSON (<c>server_name</c> or <c>serverName</c>), or null when it isn't there.
    /// </summary>
    public static string? McpInvokeServerName(string? arguments) =>
        arguments is not null && ServerNameRegex().Match(arguments) is { Success: true } match
            ? match.Groups["name"].Value
            : null;

    /// <summary>
    /// The server and tool an <c>mcp_invoke_tool</c> call names in <paramref name="arguments"/>
    /// (a <c>key=value</c> summary or JSON), with the same tolerance the gate uses (#872). False
    /// when either is missing.
    /// </summary>
    public static bool TryParseMcpInvokeTarget(string? arguments, out string serverName, out string toolName)
    {
        serverName = McpInvokeServerName(arguments) ?? string.Empty;
        toolName = EffectiveToolName(McpInvokeToolName, arguments);
        return serverName.Length > 0 && toolName.Length > 0;
    }

    /// <summary>Splits <c>snake_case</c>, <c>kebab-case</c>, dotted and <c>camelCase</c> names into lower-case words.</summary>
    internal static List<string> SplitWords(string name)
    {
        var spaced = CamelBoundaryRegex().Replace(name, "$1 $2");
        return spaced
            .Split(['_', '-', '.', ' ', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.ToLowerInvariant())
            .ToList();
    }

    // Matches tool_name=foo (native args summary) and "tool_name":"foo" (JSON).
    [GeneratedRegex(@"tool_name""?\s*[:=]\s*""?(?<name>[A-Za-z0-9_.\-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InnerToolNameRegex();

    // Matches server_name=foo (native args summary) and "server_name":"foo" / "serverName":"foo" (JSON).
    [GeneratedRegex(@"server_?name""?\s*[:=]\s*""?(?<name>[A-Za-z0-9_.\-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServerNameRegex();

    [GeneratedRegex(@"([a-z0-9])([A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex CamelBoundaryRegex();
}
