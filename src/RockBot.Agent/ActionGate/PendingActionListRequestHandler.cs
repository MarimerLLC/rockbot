using Microsoft.Extensions.Logging;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.UserProxy;

namespace RockBot.Agent.ActionGate;

/// <summary>
/// Answers <see cref="PendingActionListRequest"/> (#871) with the agent's pending actions, newest
/// first — and, when asked, those settled in the last day. Deterministic; no model call.
/// </summary>
internal sealed class PendingActionListRequestHandler(
    PendingActionStore store,
    PendingActionExecutors executors,
    IMessagePublisher publisher,
    ILogger<PendingActionListRequestHandler> logger) : IMessageHandler<PendingActionListRequest>
{
    public async Task HandleAsync(PendingActionListRequest message, MessageHandlerContext context)
    {
        var replyTo = context.Envelope.ReplyTo;
        if (string.IsNullOrEmpty(replyTo))
        {
            logger.LogWarning("PendingActionListRequest received with no replyTo — ignoring");
            return;
        }

        var now = store.Time.GetUtcNow();
        var actions = (await store.ListAsync(context.CancellationToken))
            .Where(a => message.IncludeSettled || (!PendingActionState.IsSettled(a.State) && a.ExpiresAt > now))
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => executors.NoticeFor(a))
            .ToList();

        await publisher.PublishAsync(replyTo,
            new PendingActionListResponse { Actions = actions }.ToEnvelope<PendingActionListResponse>(
                source: context.Agent.Name, correlationId: context.Envelope.CorrelationId),
            context.CancellationToken);
    }
}
