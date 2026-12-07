namespace RockBot.A2A;

/// <summary>How an A2A task ended, as seen by the caller.</summary>
internal enum A2ATaskOutcomeKind
{
    /// <summary>The agent answered and reported the task completed.</summary>
    Completed,

    /// <summary>The agent answered and reported the task failed.</summary>
    RemoteFailed,

    /// <summary>The agent answered and reported the task canceled on its side.</summary>
    RemoteCanceled,

    /// <summary>The agent, or the transport to it, returned an error instead of a result.</summary>
    Error,

    /// <summary>RockBot cancelled the call. The agent did not fail; it may never have been asked.</summary>
    CancelledLocally,

    /// <summary>No answer arrived within the call's timeout and RockBot stopped waiting.</summary>
    TimedOut
}

/// <summary>
/// The terminal outcome of an A2A task, handed to an inline <c>invoke_agent</c> caller through
/// <see cref="PendingA2ATask.Completion"/>. <paramref name="Text"/> is the agent's text for an
/// answered task, the error message for <see cref="A2ATaskOutcomeKind.Error"/>, and the reason for
/// <see cref="A2ATaskOutcomeKind.CancelledLocally"/>.
/// </summary>
internal sealed record A2ATaskOutcome(
    A2ATaskOutcomeKind Kind,
    string? Text = null,
    string? DataJson = null,
    string? DataMimeType = null,
    string? ErrorCode = null)
{
    /// <summary>The outcome for a terminal result the agent returned.</summary>
    public static A2ATaskOutcome FromResult(AgentTaskResult result)
    {
        var text = result.Message?.Parts.FirstOrDefault(p => p.Kind == "text")?.Text;
        var data = result.Message?.Parts.FirstOrDefault(p => p.Kind == "data");
        var kind = result.State switch
        {
            AgentTaskState.Completed => A2ATaskOutcomeKind.Completed,
            AgentTaskState.Failed => A2ATaskOutcomeKind.RemoteFailed,
            AgentTaskState.Canceled => A2ATaskOutcomeKind.RemoteCanceled,
            // A stream that ended without a terminal state: there is no answer to use.
            _ => A2ATaskOutcomeKind.Error
        };
        return kind == A2ATaskOutcomeKind.Error
            ? new A2ATaskOutcome(kind, $"The agent stopped responding with the task still in state '{result.State}'.")
            : new A2ATaskOutcome(kind, text, data?.Data, data?.MimeType);
    }
}
