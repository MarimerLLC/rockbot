namespace RockBot.Host;

/// <summary>
/// Plans that a user's turn left open because it handed the work to a subagent, one per
/// conversation, until the run relaying the subagent's results takes it over (#893). That run
/// shows the plan under the original turn's id, so it stays on show while the subagent works and
/// is checked off, or taken away, when the results come back.
///
/// A newer user turn in the conversation supersedes the plan: from then on the relaying run's
/// list stays private, so it can't replace or clear the newer turn's plan.
/// Held in memory only; a restart drops plans in flight.
/// </summary>
public sealed class TaskListHandOffs
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, HandedOffTaskList> _byThread = new(StringComparer.Ordinal);

    /// <summary>Records a plan the turn on <see cref="HandedOffTaskList.ThreadId"/> left open.</summary>
    internal void HandOff(HandedOffTaskList plan)
    {
        lock (_gate) _byThread[plan.ThreadId] = plan;
    }

    /// <summary>The conversation's open plan, if a turn handed one off and nothing superseded it.</summary>
    internal HandedOffTaskList? Find(string threadId)
    {
        lock (_gate) return _byThread.GetValueOrDefault(threadId);
    }

    /// <summary>A user's turn started on <paramref name="threadId"/>: any plan handed off before it is over.</summary>
    internal void Supersede(string threadId)
    {
        lock (_gate) _byThread.Remove(threadId);
    }

    /// <summary>Whether <paramref name="plan"/> is still its conversation's open plan.</summary>
    internal bool IsCurrent(HandedOffTaskList plan)
    {
        lock (_gate) return _byThread.TryGetValue(plan.ThreadId, out var current) && ReferenceEquals(current, plan);
    }

    /// <summary>The run that took <paramref name="plan"/> over is done with it.</summary>
    internal void Release(HandedOffTaskList plan)
    {
        lock (_gate)
        {
            if (_byThread.TryGetValue(plan.ThreadId, out var current) && ReferenceEquals(current, plan))
                _byThread.Remove(plan.ThreadId);
        }
    }
}

/// <summary>
/// A plan left open by the turn <paramref name="RunId"/> on <paramref name="ThreadId"/>, as it stood
/// when that turn ended.
/// </summary>
internal sealed record HandedOffTaskList(string ThreadId, string RunId, IReadOnlyList<AgentTaskList.TaskItem> Items);
