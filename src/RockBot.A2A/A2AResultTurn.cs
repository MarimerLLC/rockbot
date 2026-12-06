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
/// </summary>
internal static class A2AResultTurn
{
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
                await using var slot = workSerializer is null ? null : await workSerializer.AcquireForUserAsync(holder, ct);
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
