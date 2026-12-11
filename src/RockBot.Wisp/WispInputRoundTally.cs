using RockBot.Host;

namespace RockBot.Wisp;

/// <summary>
/// Counts the InputRequired rounds a wisp execution's agents asked for (#948), per execution
/// and independently of the UI: a round counts on its first report that is not
/// <see cref="A2AInputRequiredState.Answered"/>, so a round reported queued behind another and
/// then answered counts once. Thread-safe: parallel steps and for_each items report concurrently.
/// </summary>
internal sealed class WispInputRoundTally
{
    private readonly Lock _lock = new();
    private readonly HashSet<(string TaskId, int Round)> _rounds = [];

    /// <summary>How many distinct rounds the run's agents asked for.</summary>
    public int Count { get { lock (_lock) return _rounds.Count; } }

    /// <summary>Records one report of a round. Answered reports record nothing.</summary>
    public void Record(string taskId, int round, A2AInputRequiredState state)
    {
        if (state == A2AInputRequiredState.Answered)
            return;
        lock (_lock) _rounds.Add((taskId, round));
    }
}
