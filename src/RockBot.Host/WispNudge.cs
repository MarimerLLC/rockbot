namespace RockBot.Host;

/// <summary>
/// Watches one agent run for direct tool calls that a wisp could have made, and says so once (#908).
/// Directive text alone did not move the agent: asked for a reusable search-then-read digest, a
/// subagent made every call by hand and saved a prose skill. The note arrives in a tool result, at
/// the point the run is making such calls, and names the reusable form (a wisp with inputs, saved
/// with <c>promote_skill_asset</c>).
/// <para>
/// A run that calls <c>spawn_wisps</c> is never told: it already chose the wisp rung. Thread-safe:
/// the native path may invoke tools concurrently.
/// </para>
/// </summary>
public sealed class WispNudge
{
    /// <summary>Direct calls to one tool that mark a fan-out done by hand.</summary>
    public const int SameToolThreshold = 3;

    /// <summary>Direct wisp-callable calls of any kind that mark a pipeline done by hand.</summary>
    public const int TotalThreshold = 5;

    private const string SpawnWisps = "spawn_wisps";

    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private int _total;
    private bool _done;

    /// <summary>
    /// True for a tool a wisp step can call: a typed MCP tool (<c>server__tool</c>), the MCP proxy,
    /// a web gateway tool, or <c>invoke_agent</c> (an A2A step, #916; <see cref="Observe"/> counts
    /// it only where it returns inline). Built-in tools (memory, files, <c>convert_time</c>) are not.
    /// </summary>
    public static bool IsWispCallable(string toolName) =>
        toolName is "web_search" or "web_browse" or "mcp_invoke_tool" or "invoke_agent"
        || (toolName.Contains("__", StringComparison.Ordinal)
            && !toolName.EndsWith("-prompt", StringComparison.Ordinal));

    /// <summary>
    /// Records a finished call of the run's own loop and returns the note to append to its result,
    /// or null. The note is returned at most once per run.
    /// </summary>
    public string? Observe(string toolName)
    {
        if (string.IsNullOrEmpty(toolName)) return null;
        lock (_lock)
        {
            if (_done) return null;
            if (toolName == SpawnWisps)
            {
                _done = true;
                return null;
            }
            if (!IsWispCallable(toolName)) return null;
            // A dispatched invoke_agent (a scheduled run) was told to stop and wait; a note to
            // redo it in a wisp would dispatch the task twice. Only inline agent calls count.
            if (ToolSideEffects.DelegatesLater(toolName)) return null;

            _total++;
            var count = _counts[toolName] = _counts.GetValueOrDefault(toolName) + 1;
            if (count < SameToolThreshold && _total < TotalThreshold) return null;

            _done = true;
            return FormatNote(_total, _counts);
        }
    }

    /// <summary>The note for a run that has made <paramref name="total"/> direct wisp-callable calls.</summary>
    public static string FormatNote(int total, IReadOnlyDictionary<string, int> counts)
    {
        var tools = string.Join(", ", counts
            .OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal)
            .Select(c => c.Value > 1 ? $"{c.Key} ×{c.Value}" : c.Key));
        return
            $"\n\n[System note: this run has made {total} direct calls to tools a wisp can call ({tools}) " +
            "and has not used spawn_wisps. When you already know a set of calls, send them as one " +
            "spawn_wisps call instead of one at a time: the same call for each item of a list is " +
            "for_each, independent calls are a parallel group or separate definitions. A wisp costs " +
            "none of your iterations. If this task could come up again, or you were asked to make it " +
            "reusable, the reusable form is a wisp with the values that change in its inputs: run it " +
            "once, and when it succeeds save it with promote_skill_asset. A skill that only describes " +
            "the calls is not enough. Details: get_tool_guide(\"wisp\"). This note is shown once.]";
    }
}

/// <summary>
/// Ambient per-async-flow <see cref="WispNudge"/> of the running loop. Bound by
/// <see cref="AgentLoopRunner.RunAsync"/> on every run, to null unless the caller opted in, so a
/// nested run (a worker, a wisp's LLM step) never inherits its parent's.
/// </summary>
public static class WispNudgeContext
{
    private static readonly AsyncLocal<WispNudge?> Current = new();

    /// <summary>The nudge of the loop running on this async flow, or null.</summary>
    public static WispNudge? Value => Current.Value;

    /// <summary>Binds <paramref name="nudge"/> to the current async flow until the scope is disposed.</summary>
    public static IDisposable Set(WispNudge? nudge)
    {
        var previous = Current.Value;
        Current.Value = nudge;
        return new Scope(previous);
    }

    /// <summary>Records a finished tool call of the running loop; returns the note to append, or null.</summary>
    public static string? ObserveLoopCall(string toolName) => Current.Value?.Observe(toolName);

    private sealed class Scope(WispNudge? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
