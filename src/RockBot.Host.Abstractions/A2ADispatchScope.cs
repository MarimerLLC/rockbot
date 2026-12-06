using System.Collections.Concurrent;

namespace RockBot.Host;

/// <summary>
/// Records the A2A tasks dispatched inside a scope, such as one wisp run. <c>invoke_agent</c>
/// tracks a task under the request's session, which for a wisp is the session that spawned it
/// (shared with the parent's own calls and with sibling wisps), so the session can't say which
/// tasks a wisp dispatched. Its abort cancels exactly the ids recorded here instead.
/// <para>
/// The scope flows with the async context, so dispatches from concurrent steps and from an LLM
/// step's tool loop are recorded too. Scopes nest: the innermost one records.
/// </para>
/// </summary>
public static class A2ADispatchScope
{
    private static readonly AsyncLocal<Recorder?> Current = new();

    /// <summary>Starts recording in the current async flow. Dispose to stop.</summary>
    public static Recorder Begin()
    {
        var recorder = new Recorder(Current.Value);
        Current.Value = recorder;
        return recorder;
    }

    /// <summary>Records a dispatched task in the current scope, if there is one.</summary>
    public static void Record(string taskId) => Current.Value?.Add(taskId);

    /// <summary>The task ids dispatched while a scope was current.</summary>
    public sealed class Recorder : IDisposable
    {
        private readonly Recorder? _previous;
        private readonly ConcurrentQueue<string> _taskIds = new();

        internal Recorder(Recorder? previous) => _previous = previous;

        /// <summary>The ids recorded so far, in dispatch order.</summary>
        public IReadOnlyList<string> TaskIds => _taskIds.ToArray();

        internal void Add(string taskId)
        {
            if (!string.IsNullOrEmpty(taskId))
                _taskIds.Enqueue(taskId);
        }

        public void Dispose() => Current.Value = _previous;
    }
}
