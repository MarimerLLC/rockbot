using Microsoft.Extensions.Logging;
using RockBot.Host;

namespace RockBot.A2A;

/// <summary>
/// Starts the turn that tells the user about an A2A result, error or status change, after the
/// session's turn in progress has replied.
/// <para>
/// A result can arrive while the turn that dispatched the task is still running:
/// <c>invoke_agent</c> returns at once and the peer may answer within a second. A turn started
/// beside it saw the user's request with no reply yet and acted on the request again (a second
/// dispatch of the same task, 2026-12-06). Waiting on <see cref="IAgentWorkSerializer"/>, the slot
/// a user turn holds until its reply is published, puts the result turn after that reply, as the
/// MCP task-result and late-notification handlers already do.
/// </para>
/// <para>
/// The wait runs off the message consumer, so a long user turn doesn't hold up results for
/// other sessions. Failures are logged here; a handler that must always reply catches its own.
/// </para>
/// <para>
/// The delivery runs after the handler has returned and its message scope has been
/// disposed, using services the handler resolved from that scope. That is safe while no scoped
/// service in the graph is disposable (checked 2026-12-06; <c>McpTaskResultHandler</c> relies on
/// the same). A scoped disposable added later needs a scope of its own here.
/// </para>
/// </summary>
internal static class A2AResultTurn
{
    /// <summary>
    /// Records the reply turn, best effort: the reply is published whether or not the
    /// conversation store takes it, since the task is no longer tracked and can't be retried.
    /// </summary>
    public static async Task RecordReplyTurnAsync(
        IConversationMemory conversationMemory, string sessionId, ConversationTurn turn,
        string taskId, ILogger logger, CancellationToken ct)
    {
        try
        {
            await conversationMemory.AddTurnAsync(sessionId, turn, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not record the reply to A2A task {TaskId}; publishing it anyway", taskId);
        }
    }

    public static Task StartAfterTurnInProgress(
        IAgentWorkSerializer? workSerializer,
        string holder,
        string taskId,
        ILogger logger,
        CancellationToken ct,
        Func<CancellationToken, Task> deliver) =>
        Task.Run(async () =>
        {
            try
            {
                // Without preempting: a scheduled task that holds the slot finishes first rather
                // than being cut short by a result or a status update.
                await using var slot = workSerializer is null ? null : await workSerializer.AcquireWithoutPreemptingAsync(holder, ct);
                await deliver(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                logger.LogInformation("{Holder} for A2A task {TaskId} not delivered: the agent is stopping", holder, taskId);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to deliver {Holder} for A2A task {TaskId}", holder, taskId);
            }
        }, CancellationToken.None);
}
