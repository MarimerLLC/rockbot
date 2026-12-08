using System.Collections.Concurrent;

namespace RockBot.A2A;

/// <summary>
/// Thread-safe tracker of in-flight A2A tasks dispatched by the primary agent.
/// </summary>
internal sealed class A2ATaskTracker
{
    private readonly ConcurrentDictionary<string, PendingA2ATask> _tasks = new(StringComparer.Ordinal);
    private readonly Lock _trackLock = new();

    public void Track(PendingA2ATask task) =>
        _tasks[task.TaskId] = task;

    /// <summary>
    /// Tracks <paramref name="task"/> unless it would be a second task in its session whose answer
    /// arrives as a later turn. Check and add are one step, so two calls made at the same moment
    /// in one session can't both pass. An <see cref="PendingA2ATask.Inline"/> task is always
    /// tracked and never counts against another.
    /// </summary>
    /// <returns>False when the session already has such a task; nothing is tracked then.</returns>
    public bool TryTrack(PendingA2ATask task)
    {
        if (task.Inline)
        {
            Track(task);
            return true;
        }

        // Removal stays lock-free: it can only free the session, never make a check here wrong
        // in the direction that admits a second task.
        lock (_trackLock)
        {
            if (_tasks.Values.Any(t => !t.Inline &&
                    string.Equals(t.PrimarySessionId, task.PrimarySessionId, StringComparison.Ordinal)))
                return false;

            _tasks[task.TaskId] = task;
            return true;
        }
    }

    public bool TryRemove(string taskId, out PendingA2ATask? task) =>
        _tasks.TryRemove(taskId, out task);

    public bool TryGet(string taskId, out PendingA2ATask? task) =>
        _tasks.TryGetValue(taskId, out task);

    public IReadOnlyList<PendingA2ATask> ListActive() =>
        _tasks.Values.ToList();

    public IReadOnlyList<PendingA2ATask> ListBySession(string sessionId) =>
        _tasks.Values
            .Where(t => string.Equals(t.PrimarySessionId, sessionId, StringComparison.Ordinal))
            .ToList();
}
