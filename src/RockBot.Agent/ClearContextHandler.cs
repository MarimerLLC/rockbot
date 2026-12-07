using Microsoft.Extensions.Logging;
using RockBot.Host;
using RockBot.Memory;
using RockBot.Messaging;
using RockBot.Skills;
using RockBot.UserProxy;

namespace RockBot.Agent;

/// <summary>
/// Handles <see cref="ClearContextRequest"/> by clearing conversation memory
/// for the session. Long-term memory and conversation logs are preserved.
/// </summary>
internal sealed class ClearContextHandler(
    IConversationMemory conversationMemory,
    ISessionTracker sessionTracker,
    SessionClientCapabilityStore clientCapabilityStore,
    ReplyAttachmentBuffer attachmentBuffer,
    SessionOriginStore originStore,
    InjectedMemoryTracker injectedMemoryTracker,
    IMessagePublisher publisher,
    AgentIdentity agent,
    ILogger<ClearContextHandler> logger,
    SessionTierHistory? tierHistory = null,
    SessionClearTimes? clearTimes = null,
    SkillIndexTracker? skillIndexTracker = null,
    SkillRecallTracker? skillRecallTracker = null) : IMessageHandler<ClearContextRequest>
{
    public async Task HandleAsync(ClearContextRequest message, MessageHandlerContext context)
    {
        var ct = context.CancellationToken;

        // Cancel any in-flight work for this session
        var handle = sessionTracker.BeginSession(message.SessionId, ct);
        sessionTracker.EndSession(message.SessionId, handle.Generation);

        // Clear conversation memory (ephemeral turns only — logs are preserved)
        await conversationMemory.ClearAsync(message.SessionId, ct);

        // A thread's history includes the broadcast sessions' stored replies (#809). They are every
        // thread's, so they stay; this thread's history leaves out the ones from before now.
        clearTimes?.Set(message.SessionId, DateTimeOffset.UtcNow);

        // Forget which memories have been injected. Recalled memories live in context for a
        // single turn and are never persisted into history, so leaving this set behind would
        // start the fresh session with no history AND every previously-recalled memory
        // suppressed — the agent would be unable to recall anything it had already seen.
        injectedMemoryTracker.Clear(message.SessionId);

        // The same holds for skills: the index and recalled skill bodies were in the history just
        // wiped, so the fresh session must be able to receive them again (#909).
        skillIndexTracker?.Clear(message.SessionId);
        skillRecallTracker?.Clear(message.SessionId);

        // Drop the cached client capabilities so the next inbound UserMessage re-establishes
        // them from scratch — important if the user returns on a different client.
        clientCapabilityStore.Clear(message.SessionId);

        // Drop any attachments staged but not yet drained for this session, so a cleared context
        // can't replay an old turn's images onto a future reply.
        attachmentBuffer.Clear(message.SessionId);

        // Drop the cached origin so the next turn re-anchors fresh background work.
        originStore.Clear(message.SessionId);

        // A fresh context starts a fresh thread — don't inherit the old thread's tier (#663).
        tierHistory?.Clear(message.SessionId);

        logger.LogInformation("Cleared conversation context for session {SessionId}", message.SessionId);

        var reply = new AgentReply
        {
            Source = UserProxy.ReplySource.Primary,
            Content = "Context cleared — starting fresh.",
            SessionId = message.SessionId,
            AgentName = agent.Name,
            IsFinal = true
        };
        var envelope = reply.ToEnvelope<AgentReply>(source: agent.Name);
        await publisher.PublishAsync($"{UserProxyTopics.UserResponse}.{agent.Name}", envelope, ct);
    }
}
