using Microsoft.Extensions.AI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RockBot.Host;
using RockBot.Llm;
using RockBot.Memory;
using RockBot.Messaging;
using RockBot.Skills;
using RockBot.Tools;
using RockBot.UserProxy;

namespace RockBot.A2A;

/// <summary>
/// Handles <see cref="AgentTaskError"/> messages from external agents.
/// Folds the error into the primary agent's LLM conversation.
/// </summary>
internal sealed class A2ATaskErrorHandler(
    AgentLoopRunner agentLoopRunner,
    AgentContextBuilder agentContextBuilder,
    ILlmClient llmClient,
    IMessagePublisher publisher,
    AgentIdentity agent,
    IWorkingMemory workingMemory,
    MemoryTools memoryTools,
    ISkillStore skillStore,
    IToolRegistry toolRegistry,
    RulesTools rulesTools,
    ToolGuideTools toolGuideTools,
    IConversationMemory conversationMemory,
    A2ATaskTracker tracker,
    AgentNameHolder agentNameHolder,
    SessionClientCapabilityStore clientCapabilityStore,
    SessionOriginStore originStore,
    A2ALateReplyFolder lateReplyFolder,
    ILogger<A2ATaskErrorHandler> logger,
    IMcpSkillSurface? mcpSkillSurface = null,
    IAgentWorkSerializer? workSerializer = null,
    IHostApplicationLifetime? lifetime = null) : IMessageHandler<AgentTaskError>
{
    private string DisplayName => agentNameHolder.DisplayName ?? agent.Name;

    /// <summary>
    /// True only when an A2A task originated from the primary agent's user session.
    /// Subagent and wisp sessions are not user-facing; their A2A errors flow back to
    /// the calling loop rather than producing user bubbles.
    /// </summary>
    private static bool IsUserSession(string primarySessionId) =>
        primarySessionId.StartsWith("session/", StringComparison.OrdinalIgnoreCase) &&
        !primarySessionId.StartsWith("session/subagent-", StringComparison.OrdinalIgnoreCase);

    public async Task HandleAsync(AgentTaskError error, MessageHandlerContext context)
    {
        var ct = context.CancellationToken;
        var correlationId = context.Envelope.CorrelationId;

        if (string.IsNullOrWhiteSpace(correlationId) || !tracker.TryRemove(correlationId, out var pending) || pending is null)
        {
            logger.LogDebug("Received AgentTaskError with correlationId={CorrelationId} — not tracked, ignoring", correlationId);
            return;
        }

        pending.Cts.Cancel();
        pending.Cts.Dispose();

        // Raised by RockBot when it stopped waiting (InvokeAgentExecutor's timeout watcher), not by
        // the agent: worded so the agent isn't blamed for a failure it didn't report.
        var timedOut = error.Code == AgentTaskError.Codes.Timeout;

        var a2aDurationMs = (DateTimeOffset.UtcNow - pending.StartedAt).TotalMilliseconds;
        A2ADiagnostics.Failures.Add(1,
            new KeyValuePair<string, object?>("rockbot.a2a.target_agent", pending.TargetAgent),
            new KeyValuePair<string, object?>("rockbot.a2a.status", timedOut ? "timeout" : "error"));
        A2ADiagnostics.Duration.Record(a2aDurationMs,
            new KeyValuePair<string, object?>("rockbot.a2a.target_agent", pending.TargetAgent),
            new KeyValuePair<string, object?>("rockbot.a2a.status", timedOut ? "timeout" : "error"));

        logger.LogWarning(
            "A2A task error for task {TaskId} from agent '{TargetAgent}' in session {SessionId}: [{Code}] {Message}",
            error.TaskId, pending.TargetAgent, pending.PrimarySessionId, error.Code, error.Message);

        // The invoke_agent call is waiting for this and returns it as its tool result.
        if (pending.Inline)
        {
            pending.Completion.TrySetResult(
                new A2ATaskOutcome(A2ATaskOutcomeKind.Error, error.Message, ErrorCode: error.Code));
            return;
        }

        // Only the primary agent talks to the user. When the failed A2A invocation came
        // from a subagent or wisp, the calling loop will surface the failure in its own
        // output — emitting a separate user-facing bubble here would bypass the primary
        // agent and show transport-layer noise to the user.
        if (!IsUserSession(pending.PrimarySessionId))
        {
            // Fold back to the primary if the originating subagent has already exited;
            // otherwise the calling loop surfaces the failure in its own output.
            var errorText = timedOut
                ? $"A2A peer '{pending.TargetAgent}' did not answer task {error.TaskId} in time: " +
                  $"[{error.Code}] {error.Message}"
                : $"A2A peer '{pending.TargetAgent}' failed task {error.TaskId}: " +
                  $"[{error.Code}] {error.Message}";
            await lateReplyFolder.TryFoldBackAsync(pending, error.TaskId, NotificationKind.Error, errorText, ct);
            logger.LogInformation(
                "A2A task error for {TaskId} originated from non-user session {SessionId} — " +
                "skipping synthesis and bubble publish (caller will surface the error)",
                error.TaskId, pending.PrimarySessionId);
            return;
        }

        // PrimarySessionId is the full WM session namespace (e.g. "session/blazor-session").
        // Strip the prefix for conversation memory and context builder consistency.
        var sessionNamespace = pending.PrimarySessionId;
        const string SessionPrefix = "session/";
        var rawSessionId = sessionNamespace.StartsWith(SessionPrefix, StringComparison.OrdinalIgnoreCase)
            ? sessionNamespace[SessionPrefix.Length..]
            : sessionNamespace;

        var syntheticUserTurn = timedOut
            ? $"[Agent '{pending.TargetAgent}' did not answer task {error.TaskId} in time (code={error.Code})]: {error.Message}"
            : $"[Agent '{pending.TargetAgent}' failed task {error.TaskId} (code={error.Code})]: {error.Message}";

        // After the turn in progress has replied, and off this topic's consumer (see A2AResultTurn).
        Delivery = A2AResultTurn.StartAfterTurnInProgress(
            workSerializer, "A2A task error", error.TaskId, logger,
            lifetime?.ApplicationStopping ?? CancellationToken.None,
            deliveryCt => DeliverErrorTurnAsync(error, pending, rawSessionId, sessionNamespace, syntheticUserTurn, deliveryCt));
    }

    /// <summary>The background delivery of the last error handled, for tests.</summary>
    internal Task Delivery { get; private set; } = Task.CompletedTask;

    private async Task DeliverErrorTurnAsync(
        AgentTaskError error, PendingA2ATask pending, string rawSessionId, string sessionNamespace,
        string syntheticUserTurn, CancellationToken ct)
    {
        string finalContent;
        try
        {
            // Inside the try: a conversation store that fails here must still let the error
            // reach the user as the fallback reply.
            await conversationMemory.AddTurnAsync(
                rawSessionId,
                new ConversationTurn("user", syntheticUserTurn, DateTimeOffset.UtcNow)
                {
                    AgentName = pending.TargetAgent,
                    Source = new ConversationTurnSource(UserProxy.ReplySourceKind.A2A),
                    Origin = originStore.Get(rawSessionId).ToTurnOrigin(),
                },
                ct);

            var chatMessages = await agentContextBuilder.BuildAsync(
                rawSessionId, syntheticUserTurn, ct,
                clientCapabilities: clientCapabilityStore.Get(rawSessionId));

            var sessionWorkingMemoryTools = new WorkingMemoryTools(workingMemory, sessionNamespace, logger);
            var sessionSkillTools = new SkillTools(skillStore, llmClient, logger, rawSessionId,
                mcpSkillSurface: mcpSkillSurface);
            var batchId = Guid.NewGuid().ToString("N")[..12];
            var registryTools = toolRegistry.BuildAgentToolFunctions(
                sessionNamespace, batchId, ToolProfiles.A2ASynthesis, logger: logger);

            var chatOptions = new ChatOptions
            {
                Tools = [..memoryTools.Tools, ..sessionWorkingMemoryTools.Tools, ..sessionSkillTools.Tools,
                         ..rulesTools.Tools, ..toolGuideTools.Tools, ..registryTools]
            };

            using var progressCtx = ToolProgressNotifier.SetContext(new ToolProgressContext
            {
                Source = UserProxy.ReplySource.A2A,
                SessionId = rawSessionId,
                AgentName = DisplayName,
                ReplyTo = $"{UserProxyTopics.UserResponse}.{agent.Name}"
            });

            finalContent = await agentLoopRunner.RunAsync(
                chatMessages, chatOptions, rawSessionId,
                enableFollowUp: false, cancellationToken: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The task is gone from the tracker, so this is the only report the user can get.
            logger.LogError(ex, "Could not compose a reply to A2A task error for task {TaskId}; sending the error as received",
                error.TaskId);
            finalContent = error.Code == AgentTaskError.Codes.Timeout
                ? $"{pending.TargetAgent} did not answer task {error.TaskId} in time ({error.Code}): {error.Message}"
                : $"{pending.TargetAgent} failed task {error.TaskId} ({error.Code}): {error.Message}";
        }

        var reply = new AgentReply
        {
            Source = UserProxy.ReplySource.A2A,
            Content = finalContent,
            SessionId = rawSessionId,
            AgentName = DisplayName,
            IsFinal = true,
            Origin = originStore.Get(rawSessionId),
            MessageId = ConversationTurn.NewId(),
        };
        await A2AResultTurn.RecordReplyTurnAsync(conversationMemory, rawSessionId,
            new ConversationTurn("assistant", finalContent, DateTimeOffset.UtcNow) { AgentName = agent.Name }.Matching(reply),
            error.TaskId, logger, ct);
        var envelope = reply.ToEnvelope<AgentReply>(source: agent.Name);
        await publisher.PublishAsync($"{UserProxyTopics.UserResponse}.{agent.Name}", envelope, ct);
    }
}
