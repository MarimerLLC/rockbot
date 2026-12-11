namespace RockBot.Host;

/// <summary>
/// Reports an A2A task's InputRequired rounds to whoever dispatched it (#948), so a wisp step
/// waiting on an agent's question reads differently from one making progress. A wisp run sets a
/// handler on its async flow around each step; the dispatching code captures the current handler
/// and reports through it, so the round's progress lands on the step that dispatched it.
/// <para>
/// The handler flows with the async context, so dispatches from concurrent steps and from an LLM
/// step's tool loop report too. Handlers nest: the innermost one receives. Capture it where the
/// dispatch happens (<see cref="CurrentHandler"/>): a round may be handled on another flow later —
/// the queue transport answers from a subscriber's — where the dispatcher's context is gone.
/// </para>
/// </summary>
public static class A2AInputRequiredReport
{
    private static readonly AsyncLocal<Handler?> Current = new();

    /// <summary>The innermost handler on this async flow, if any.</summary>
    public static Handler? CurrentHandler => Current.Value;

    /// <summary>Sets the handler for the current async flow. Dispose to restore the previous one.</summary>
    public static IDisposable Begin(Handler? handler)
    {
        var previous = Current.Value;
        Current.Value = handler;
        return new Scope(previous);
    }

    /// <summary>
    /// A round's progress, as the dispatcher sees it.
    /// </summary>
    /// <param name="taskId">
    /// The A2A task the round belongs to: one step can have several tasks outstanding at once
    /// (parallel calls, for_each items), and their rounds are told apart by this.
    /// </param>
    /// <param name="targetAgent">The agent that asked for input.</param>
    /// <param name="round">The round's number within the task.</param>
    /// <param name="state">What the round is doing.</param>
    /// <param name="question">
    /// The agent's question, for <see cref="A2AInputRequiredState.Waiting"/> and
    /// <see cref="A2AInputRequiredState.QueuedBehindRound"/>; null otherwise. It came from a
    /// remote agent: show it truncated, as #933 truncates everything else.
    /// </param>
    public delegate void Handler(string taskId, string targetAgent, int round, A2AInputRequiredState state, string? question);

    private sealed class Scope(Handler? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

/// <summary>What an A2A InputRequired round is doing (#948).</summary>
public enum A2AInputRequiredState
{
    /// <summary>The agent asked its question; the round is answering it.</summary>
    Waiting,

    /// <summary>Another round on the session holds the round gate (#914); this one waits for it.</summary>
    QueuedBehindRound,

    /// <summary>The answer was generated and sent back; the agent carries on.</summary>
    Answered,

    /// <summary>The round stopped without an answer: cancelled or failed.</summary>
    Ended,
}
