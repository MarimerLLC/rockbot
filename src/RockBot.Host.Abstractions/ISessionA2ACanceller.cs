namespace RockBot.Host;

/// <summary>
/// Cancels in-flight A2A tasks. Cross-assembly seam: wisp code doesn't reference RockBot.A2A
/// directly, but a wisp that fails locally after dispatching an A2A task needs to cancel the
/// remote work so the target agent doesn't run duplicate work when the LLM retries.
///
/// Implementations cancel the local <c>CancellationTokenSource</c>, drop the
/// task from the tracker (so any late result is ignored cleanly), and publish
/// an <c>AgentTaskCancelRequest</c> to the target agent's cancel topic.
/// Each method returns the number of tasks cancelled.
/// </summary>
public interface ISessionA2ACanceller
{
    /// <summary>Cancels every in-flight task dispatched with the given <c>PrimarySessionId</c>.</summary>
    Task<int> CancelForSessionAsync(string sessionId, string reason, CancellationToken ct);

    /// <summary>
    /// Cancels the given tasks that are still in flight; ids already finished or unknown are
    /// passed over. A wisp uses this with the ids its <see cref="A2ADispatchScope"/> recorded,
    /// because its tasks are tracked under the spawning session along with others.
    /// </summary>
    Task<int> CancelTasksAsync(IReadOnlyCollection<string> taskIds, string reason, CancellationToken ct);
}
