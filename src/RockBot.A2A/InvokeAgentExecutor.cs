using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RockBot.Host;
using RockBot.Messaging;
using RockBot.Tools;
using A2AV03 = A2A.V0_3;
using A2AV1 = A2A;

namespace RockBot.A2A;

/// <summary>
/// Publishes an <see cref="AgentTaskRequest"/> to a target agent and registers the
/// pending task in <see cref="A2ATaskTracker"/>. Returns the task ID immediately.
/// Supports both queue-based (RabbitMQ) and HTTP-based transport. HTTP transport is
/// used when the target agent's <see cref="AgentCard"/> has a non-empty <c>Url</c>.
/// Protocol version is detected from <see cref="AgentCard.ProtocolVersion"/>:
/// "1.0" uses the A2A v1 SDK, anything else (including null) uses v0.3.
///
/// For HTTP transport, non-terminal responses (Working, Submitted) trigger a
/// polling loop via GetTask with exponential backoff. InputRequired responses
/// trigger a trust-gated follow-up loop via <see cref="InputRequiredHandler"/>.
/// </summary>
internal sealed class InvokeAgentExecutor(
    IMessagePublisher publisher,
    A2ATaskTracker tracker,
    IAgentDirectory directory,
    A2AOptions options,
    AgentIdentity identity,
    IHttpClientFactory httpClientFactory,
    InputRequiredHandler inputRequiredHandler,
    ILogger<InvokeAgentExecutor> logger) : IToolExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    internal const int DefaultTimeoutMinutes = 5;

    /// <summary>The length of one <c>timeout_minutes</c> unit. Tests shorten it.</summary>
    internal TimeSpan TimeoutUnit { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>The background HTTP dispatch of the last call, for tests.</summary>
    internal Task HttpDispatch { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Answers an InputRequired round in place of <see cref="InputRequiredHandler"/>, for tests
    /// (the handler runs a full LLM turn).
    /// </summary>
    internal Func<InputRequiredContext, CancellationToken, Task<InputRequiredResponse>>? InputRequiredAnswerer { get; init; }

    /// <summary>
    /// Returns true when the agent card indicates A2A protocol v1.
    /// </summary>
    internal static bool IsV1(AgentCard? card) =>
        card?.ProtocolVersion is { } v &&
        (v.StartsWith("1.", StringComparison.Ordinal) || v == "1");

    public async Task<ToolInvokeResponse> ExecuteAsync(ToolInvokeRequest request, CancellationToken ct)
    {
        Dictionary<string, JsonElement> args;
        try
        {
            args = string.IsNullOrWhiteSpace(request.Arguments)
                ? []
                : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(request.Arguments) ?? [];
        }
        catch
        {
            return Error(request, "Invalid arguments JSON.");
        }

        if (!args.TryGetValue("agent_name", out var agentEl) || agentEl.ValueKind != JsonValueKind.String)
            return Error(request, "Missing required argument: agent_name");

        if (!args.TryGetValue("skill", out var skillEl) || skillEl.ValueKind != JsonValueKind.String)
            return Error(request, "Missing required argument: skill");

        if (!args.TryGetValue("message", out var messageEl) || messageEl.ValueKind != JsonValueKind.String)
            return Error(request, "Missing required argument: message");

        var agentName = agentEl.GetString()!;
        var skill = skillEl.GetString()!;
        var messageText = messageEl.GetString()!;
        // Below 1 would time the call out before it is sent (0 may also be meant as "no limit"):
        // use the default instead.
        int timeoutMinutes = args.TryGetValue("timeout_minutes", out var toEl) && toEl.TryGetInt32(out var to) && to >= 1
            ? to
            : DefaultTimeoutMinutes;

        // Optional structured-data payload. Spec requires data to be a JSON object;
        // reject other JSON shapes early so callers learn the contract instead of
        // silently dropping the value or failing downstream in the A2A SDK.
        string? dataJson = null;
        if (args.TryGetValue("data", out var dataEl) && dataEl.ValueKind != JsonValueKind.Null &&
            dataEl.ValueKind != JsonValueKind.Undefined)
        {
            dataEl = ToolArgumentJson.UnwrapStringified(dataEl);
            if (dataEl.ValueKind != JsonValueKind.Object)
                return Error(request, "Argument 'data' must be a JSON object.");
            dataJson = dataEl.GetRawText();
        }

        // Optional A2A message metadata — per-skill control parameters that some
        // agents advertise (e.g. SocialAgent's providerId/count/since). Only
        // primitives are allowed; objects/arrays would push outside the v1 metadata
        // contract and most receiving handlers can't interpret them. Values are
        // serialized to strings — receivers coerce to int/date/etc as needed.
        Dictionary<string, string>? metadata = null;
        if (args.TryGetValue("metadata", out var metaEl) && metaEl.ValueKind != JsonValueKind.Null &&
            metaEl.ValueKind != JsonValueKind.Undefined)
        {
            metaEl = ToolArgumentJson.UnwrapStringified(metaEl);
            if (metaEl.ValueKind != JsonValueKind.Object)
                return Error(request, "Argument 'metadata' must be a JSON object.");

            metadata = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var prop in metaEl.EnumerateObject())
            {
                var v = prop.Value;
                string? str = v.ValueKind switch
                {
                    JsonValueKind.String => v.GetString(),
                    JsonValueKind.Number => v.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => null
                };
                if (str is null)
                    return Error(request,
                        $"Argument 'metadata.{prop.Name}' must be a string, number, or boolean. " +
                        "Use 'data' for nested objects/arrays.");

                metadata[prop.Name] = str;
            }

            if (metadata.ContainsKey("skill"))
                return Error(request,
                    "Argument 'metadata.skill' is reserved — it's set automatically from the 'skill' parameter.");
        }

        // Reject self-invocation — the LLM sometimes uses its own identity name
        // instead of the target agent's name from the directory.
        if (agentName.Equals(identity.Name, StringComparison.OrdinalIgnoreCase))
            return Error(request,
                $"Cannot invoke yourself ('{agentName}'). " +
                $"Use list_known_agents to find the correct external agent name.");

        var taskId = Guid.NewGuid().ToString("N");
        var primarySessionId = request.SessionId ?? "unknown";

        // Inside a wisp the call waits for the agent's answer and returns it (see
        // A2AInlineResultContext); elsewhere it returns once dispatched and the answer arrives
        // later as a new turn.
        var inline = A2AInlineResultContext.IsActive;

        var parts = new List<AgentMessagePart>
        {
            new() { Kind = "text", Text = messageText }
        };
        if (dataJson is not null)
        {
            parts.Add(new AgentMessagePart
            {
                Kind = "data",
                Data = dataJson,
                MimeType = "application/json"
            });
        }

        var taskRequest = new AgentTaskRequest
        {
            TaskId = taskId,
            Skill = skill,
            Message = new AgentMessage
            {
                Role = "user",
                Parts = parts,
                Metadata = metadata
            }
        };

        // Prefer HTTP transport when the agent has a URL registered.
        var agentCard = directory.GetAgent(agentName);
        var protocol = !string.IsNullOrEmpty(agentCard?.Url) ? "http" : "queue";
        var a2aVersion = IsV1(agentCard) ? "1.0" : "0.3";

        var cts = new CancellationTokenSource(TimeoutUnit * timeoutMinutes);
        var pending = new PendingA2ATask
        {
            TaskId = taskId,
            TargetAgent = agentName,
            Skill = skill,
            PrimarySessionId = primarySessionId,
            StartedAt = DateTimeOffset.UtcNow,
            Cts = cts,
            Inline = inline,
            // #948: captured here, on the dispatching flow: an InputRequired round may be
            // answered on another flow later (the queue transport answers from a subscriber's).
            InputRequiredReporter = A2AInputRequiredReport.CurrentHandler
        };

        // Reject duplicate dispatch — if this session already has a pending A2A task whose
        // answer is still to arrive as a later turn, the LLM should wait for that result instead
        // of dispatching another. An inline call is exempt both ways: its caller is blocked until
        // the answer comes, so it can't be a re-dispatch by an LLM that got tired of waiting, and
        // a wisp shares its session with the run that spawned it and with sibling wisps.
        if (!tracker.TryTrack(pending))
        {
            cts.Dispose();
            return Error(request,
                "RockBot did not send this request: an agent task is already in progress for this session. " +
                "Wait for the pending result before invoking another agent.");
        }

        // The timeout watcher. The CTS is also cancelled by each terminal path, but only after
        // that path has removed the task, so a task still tracked when the token fires means the
        // timeout passed. Registered before dispatch: afterwards a fast answer could already have
        // disposed the CTS. An inline call drops the registration when it returns; for a
        // later-turn call it stays until the terminal path disposes the CTS.
        var onTimeout = cts.Token.Register(() => OnTimeout(pending, protocol, timeoutMinutes));
        using var inlineRegistration = inline ? onTimeout : default;

        // A wisp's abort cancels the tasks it dispatched by id: its session is the spawner's.
        A2ADispatchScope.Record(taskId);

        using var a2aActivity = A2ADiagnostics.Source.StartActivity("rockbot.a2a.invoke");
        a2aActivity?.SetTag("rockbot.a2a.target_agent", agentName);
        a2aActivity?.SetTag("rockbot.a2a.skill", skill);
        a2aActivity?.SetTag("rockbot.a2a.task_id", taskId);
        a2aActivity?.SetTag("rockbot.a2a.protocol", protocol);
        a2aActivity?.SetTag("rockbot.a2a.a2a_version", a2aVersion);
        a2aActivity?.SetTag("rockbot.a2a.session_id", primarySessionId);

        if (protocol == "http")
        {
            // DispatchHttpAsync catches all non-cancellation exceptions internally and
            // publishes an AgentTaskError to the result topic, so unobserved exceptions
            // will not be silently lost. A cancellation is reported by whoever cancelled:
            // a terminal path, the canceller, or the timeout watcher (OnTimeout).
            HttpDispatch = Task.Run(() => DispatchHttpAsync(agentCard!, agentName, taskRequest, taskId, pending, cts.Token),
                CancellationToken.None);
        }
        else
        {
            var replyTo = $"{options.CallerResultTopic}.{identity.Name}";
            var envelope = taskRequest.ToEnvelope<AgentTaskRequest>(
                source: identity.Name,
                correlationId: taskId,
                replyTo: replyTo);

            try
            {
                await publisher.PublishAsync($"{options.TaskTopic}.{agentName}", envelope, ct);
            }
            catch
            {
                // Nothing was sent, so nothing is pending: a tracked task would hold the
                // session's one-pending-task guard with no result ever coming to release it.
                // Disposing the CTS stops its timer, so no timeout is reported for it either.
                tracker.TryRemove(taskId, out _);
                cts.Dispose();
                throw;
            }
        }

        a2aActivity?.SetStatus(ActivityStatusCode.Ok);

        A2ADiagnostics.Requests.Add(1,
            new KeyValuePair<string, object?>("rockbot.a2a.target_agent", agentName),
            new KeyValuePair<string, object?>("rockbot.a2a.skill", skill));

        if (inline)
            return await AwaitInlineResultAsync(request, pending, timeoutMinutes, ct);

        return new ToolInvokeResponse
        {
            ToolCallId = request.ToolCallId,
            ToolName = request.ToolName,
            Content = $"Task dispatched to agent '{agentName}' with task_id: {taskId}. " +
                      $"The result will arrive asynchronously as a follow-up message. " +
                      $"STOP here — do not call invoke_agent again or take further action. " +
                      $"Present a brief status to the user and wait for the agent's response.",
            IsError = false
        };
    }

    /// <summary>
    /// Waits for an inline task's outcome and returns it as the tool result. The wording keeps
    /// three things apart for the caller: the agent answered (with a result or a failure of its
    /// own), RockBot stopped the call, and nobody answered in time.
    /// </summary>
    private async Task<ToolInvokeResponse> AwaitInlineResultAsync(
        ToolInvokeRequest request, PendingA2ATask pending, int timeoutMinutes, CancellationToken ct)
    {
        var agentName = pending.TargetAgent;

        A2ATaskOutcome outcome;
        try
        {
            outcome = await pending.Completion.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller gave up (its own run was cancelled): stop the task rather than leave it
            // running for a result nobody will read.
            await CancelAbandonedInlineTaskAsync(pending);
            throw;
        }

        logger.LogInformation(
            "A2A task {TaskId} to agent '{AgentName}' returned inline (outcome={Outcome})",
            pending.TaskId, agentName, outcome.Kind);

        switch (outcome.Kind)
        {
            case A2ATaskOutcomeKind.Completed:
                var content = string.IsNullOrEmpty(outcome.Text) ? "(no text output)" : outcome.Text;
                if (!string.IsNullOrWhiteSpace(outcome.DataJson))
                    content += $"\n\nStructured data ({outcome.DataMimeType ?? "application/json"}):\n{outcome.DataJson}";
                return new ToolInvokeResponse
                {
                    ToolCallId = request.ToolCallId,
                    ToolName = request.ToolName,
                    Content = content,
                    IsError = false
                };

            case A2ATaskOutcomeKind.RemoteFailed:
                return Error(request,
                    $"Agent '{agentName}' reported that the task failed: {outcome.Text ?? "(no details)"}");

            case A2ATaskOutcomeKind.RemoteCanceled:
                return Error(request,
                    $"Agent '{agentName}' reported that the task was canceled on its side: {outcome.Text ?? "(no details)"}");

            case A2ATaskOutcomeKind.TimedOut:
                return Error(request, TimeoutMessage(agentName, timeoutMinutes));

            case A2ATaskOutcomeKind.CancelledLocally:
                return Error(request,
                    $"RockBot cancelled this call to agent '{agentName}' before it finished ({outcome.Text ?? "no reason given"}). " +
                    "This is not a failure of the agent, which may never have received the request.");

            default:
                return Error(request,
                    $"Agent '{agentName}' returned an error" +
                    (string.IsNullOrEmpty(outcome.ErrorCode) ? "" : $" [{outcome.ErrorCode}]") +
                    $": {outcome.Text ?? "(no details)"}");
        }
    }

    internal static string TimeoutMessage(string agentName, int timeoutMinutes) =>
        $"No answer from agent '{agentName}' within {timeoutMinutes} minute(s), so RockBot stopped waiting. " +
        "The agent did not report a failure; it may be slow or unreachable.";

    /// <summary>
    /// Runs when the task's token is cancelled. Every terminal path removes the task before it
    /// cancels the token, so a task still tracked here has timed out. An inline caller is told
    /// directly; a later-turn caller gets an <see cref="AgentTaskError"/> with
    /// <see cref="AgentTaskError.Codes.Timeout"/> on its own result topic, which
    /// <see cref="A2ATaskErrorHandler"/> untracks and delivers like any other error (if the
    /// agent's answer wins the race, the error arrives untracked and is ignored). A queue agent
    /// is also asked to stop: nobody will read its answer.
    /// </summary>
    private void OnTimeout(PendingA2ATask pending, string protocol, int timeoutMinutes)
    {
        if (pending.Inline)
        {
            if (!tracker.TryRemove(pending.TaskId, out _))
                return;
            pending.Completion.TrySetResult(new A2ATaskOutcome(A2ATaskOutcomeKind.TimedOut));
        }
        else if (!tracker.TryGet(pending.TaskId, out _))
        {
            return;
        }

        logger.LogWarning(
            "A2A task {TaskId} to agent '{AgentName}' timed out after {TimeoutMinutes} minute(s)",
            pending.TaskId, pending.TargetAgent, timeoutMinutes);

        // Runs on the timer's thread (or inside Register for a timeout that has already passed):
        // publish off it.
        _ = Task.Run(async () =>
        {
            if (!pending.Inline)
                await PublishTimeoutErrorAsync(pending, timeoutMinutes);
            if (protocol == "queue")
                await PublishCancelAsync(pending);
        }, CancellationToken.None);
    }

    private async Task PublishTimeoutErrorAsync(PendingA2ATask pending, int timeoutMinutes)
    {
        try
        {
            var error = new AgentTaskError
            {
                TaskId = pending.TaskId,
                ContextId = pending.ContextId,
                Code = AgentTaskError.Codes.Timeout,
                Message = TimeoutMessage(pending.TargetAgent, timeoutMinutes),
                IsRetryable = true
            };
            var envelope = error.ToEnvelope<AgentTaskError>(
                source: pending.TargetAgent,
                correlationId: pending.TaskId);
            await publisher.PublishAsync(
                $"{options.CallerResultTopic}.{identity.Name}", envelope, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The session won't be told, but it mustn't stay blocked either.
            logger.LogWarning(ex,
                "Failed to publish the timeout of A2A task {TaskId} to agent '{Agent}' — untracking it unreported",
                pending.TaskId, pending.TargetAgent);
            tracker.TryRemove(pending.TaskId, out _);
        }
    }

    private async Task PublishCancelAsync(PendingA2ATask pending)
    {
        try
        {
            var cancelRequest = new AgentTaskCancelRequest { TaskId = pending.TaskId, ContextId = pending.ContextId };
            var envelope = cancelRequest.ToEnvelope<AgentTaskCancelRequest>(
                source: identity.Name,
                correlationId: pending.TaskId,
                replyTo: $"{options.CallerResultTopic}.{identity.Name}");
            await publisher.PublishAsync(
                $"{options.CancelTopic}.{pending.TargetAgent}", envelope, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to publish cancel for A2A task {TaskId} to agent '{Agent}' — local state dropped anyway",
                pending.TaskId, pending.TargetAgent);
        }
    }

    private async Task CancelAbandonedInlineTaskAsync(PendingA2ATask pending)
    {
        if (!tracker.TryRemove(pending.TaskId, out _))
            return;

        pending.Completion.TrySetResult(
            new A2ATaskOutcome(A2ATaskOutcomeKind.CancelledLocally, "the calling run was cancelled"));
        try
        {
            pending.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed by a concurrent terminal path — benign.
        }

        await PublishCancelAsync(pending);
    }

    private async Task DispatchHttpAsync(
        AgentCard agentCard,
        string agentName,
        AgentTaskRequest taskRequest,
        string taskId,
        PendingA2ATask pending,
        CancellationToken ct)
    {
        var replyTo = $"{options.CallerResultTopic}.{identity.Name}";

        try
        {
            var httpClient = httpClientFactory.CreateClient();

            // Attach auth header if configured on the agent card
            if (!string.IsNullOrEmpty(agentCard.AuthHeaderName) &&
                !string.IsNullOrEmpty(agentCard.AuthHeaderValueBase64))
            {
                var headerValue = System.Text.Encoding.UTF8.GetString(
                    Convert.FromBase64String(agentCard.AuthHeaderValueBase64));
                httpClient.DefaultRequestHeaders.TryAddWithoutValidation(
                    agentCard.AuthHeaderName, headerValue);
            }

            var endpoint = new Uri(agentCard.Url!.TrimEnd('/'));
            var useV1 = IsV1(agentCard);
            logger.LogInformation(
                "Dispatching task {TaskId} to A2A agent '{AgentName}' at {Endpoint} (protocol={Version})",
                taskId, agentName, endpoint, useV1 ? "v1" : "v0.3");

            using var httpActivity = A2ADiagnostics.Source.StartActivity("rockbot.a2a.http_dispatch");
            httpActivity?.SetTag("rockbot.a2a.target_agent", agentName);
            httpActivity?.SetTag("rockbot.a2a.task_id", taskId);
            httpActivity?.SetTag("rockbot.a2a.a2a_version", useV1 ? "1.0" : "0.3");
            httpActivity?.SetTag("rockbot.a2a.session_id", pending.PrimarySessionId);
            httpActivity?.SetTag("rockbot.a2a.correlation_id", taskId);
            var httpSw = Stopwatch.StartNew();

            var outboundParts = taskRequest.Message.Parts;

            AgentTaskResult? result;
            try
            {
                if (useV1)
                {
                    var a2aClient = new A2AV1.A2AClient(endpoint, httpClient);

                    if (agentCard.SupportsStreaming == true)
                    {
                        // A stream that fails is recovered round by round inside: re-attached to the
                        // agent's task once it has one, or sent once more without streaming if no
                        // event arrived. Re-sending from here would restart the whole conversation.
                        httpActivity?.SetTag("rockbot.a2a.transport", "streaming");
                        result = await DispatchV1StreamingAsync(
                            a2aClient, taskRequest, taskId, outboundParts, pending, httpActivity, ct);
                    }
                    else
                    {
                        httpActivity?.SetTag("rockbot.a2a.transport", "polling");
                        result = await DispatchV1Async(
                            a2aClient, taskRequest, taskId, outboundParts, pending, supportsStreaming: false, ct);
                    }
                }
                else
                {
                    result = await DispatchV03Async(httpClient, endpoint, taskRequest, taskId, outboundParts, pending, ct);
                }
            }
            finally
            {
                // On the dispatch span whatever the outcome, failures included.
                httpActivity?.SetTag("rockbot.a2a.remote_task_id", pending.RemoteTaskId);
            }

            httpSw.Stop();
            var latencyGrade = httpSw.Elapsed.TotalSeconds > 5 ? "slow" : "fast";
            httpActivity?.SetTag("rockbot.a2a.latency_grade", latencyGrade);
            httpActivity?.SetTag("rockbot.a2a.duration_ms", (long)httpSw.Elapsed.TotalMilliseconds);
            httpActivity?.SetTag("rockbot.a2a.context_id", pending.ContextId);
            A2ADiagnostics.Duration.Record(httpSw.Elapsed.TotalMilliseconds,
                new KeyValuePair<string, object?>("rockbot.a2a.target_agent", agentName),
                new KeyValuePair<string, object?>("rockbot.a2a.latency_grade", latencyGrade));

            if (result is null)
            {
                // The dispatch loops return null, rather than throw, when they see the token
                // already cancelled. That is our own cancel or timeout, which whoever cancelled
                // has already reported (the timeout watcher, OnTimeout, included): the agent
                // returned nothing because it wasn't asked, or wasn't waited for.
                if (ct.IsCancellationRequested)
                {
                    logger.LogInformation(
                        "A2A task {TaskId} to agent '{AgentName}' was cancelled before it produced a result",
                        taskId, agentName);
                    return;
                }

                logger.LogWarning("A2A agent '{AgentName}' returned no usable result for task {TaskId}",
                    agentName, taskId);

                var errorResult = new AgentTaskError
                {
                    TaskId = taskId,
                    Code = AgentTaskError.Codes.ExecutionFailed,
                    Message = "Agent returned an empty response."
                };
                var errorEnvelope = errorResult.ToEnvelope<AgentTaskError>(
                    source: agentName,
                    correlationId: taskId);
                await publisher.PublishAsync(replyTo, errorEnvelope, CancellationToken.None);
                return;
            }

            var resultEnvelope = result.ToEnvelope<AgentTaskResult>(
                source: agentName,
                correlationId: taskId);
            await publisher.PublishAsync(replyTo, resultEnvelope, CancellationToken.None);

            logger.LogInformation("A2A task {TaskId} completed (state={State})", taskId, result.State);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogInformation("A2A task {TaskId} to agent '{AgentName}' was cancelled", taskId, agentName);        }
        catch (A2AV03.A2AException a2aEx)
        {
            logger.LogError(a2aEx, "A2A v0.3 protocol error for task {TaskId} to agent '{AgentName}' (code={ErrorCode})",
                taskId, agentName, a2aEx.ErrorCode);

            var error = new AgentTaskError
            {
                TaskId = taskId,
                Code = AgentTaskError.Codes.ExecutionFailed,
                Message = $"A2A protocol error ({a2aEx.ErrorCode}): {a2aEx.Message}",
                IsRetryable = false
            };
            var errorEnvelope = error.ToEnvelope<AgentTaskError>(
                source: agentName,
                correlationId: taskId);
            await publisher.PublishAsync(replyTo, errorEnvelope, CancellationToken.None);
        }
        catch (A2AV1.A2AException a2aEx)
        {
            logger.LogError(a2aEx, "A2A v1 protocol error for task {TaskId} to agent '{AgentName}' (code={ErrorCode})",
                taskId, agentName, a2aEx.ErrorCode);

            var error = new AgentTaskError
            {
                TaskId = taskId,
                Code = AgentTaskError.Codes.ExecutionFailed,
                Message = $"A2A protocol error ({a2aEx.ErrorCode}): {a2aEx.Message}",
                IsRetryable = false
            };
            var errorEnvelope = error.ToEnvelope<AgentTaskError>(
                source: agentName,
                correlationId: taskId);
            await publisher.PublishAsync(replyTo, errorEnvelope, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "A2A dispatch failed for task {TaskId} to agent '{AgentName}'",
                taskId, agentName);

            var error = new AgentTaskError
            {
                TaskId = taskId,
                Code = AgentTaskError.Codes.ExecutionFailed,
                Message = $"A2A dispatch failed: {ex.Message}",
                IsRetryable = false
            };
            var errorEnvelope = error.ToEnvelope<AgentTaskError>(
                source: agentName,
                correlationId: taskId);
            await publisher.PublishAsync(replyTo, errorEnvelope, CancellationToken.None);
        }
    }

    // ── Shared InputRequired orchestration ───────────────────────────────────────

    /// <summary>
    /// Sends an outbound message (initial or follow-up) and returns once the task
    /// has left <see cref="AgentTaskState.Working"/>/<see cref="AgentTaskState.Submitted"/>.
    /// Each protocol-specific dispatch supplies its own implementation: v0.3 polls
    /// after Send, v1-polling delegates to subscribe-or-poll, v1-streaming consumes
    /// the SSE stream until a terminal or input-required event arrives.
    /// </summary>
    private delegate Task<AgentTaskResult?> SendAndWaitDelegate(
        IReadOnlyList<AgentMessagePart> parts,
        string? contextId,
        CancellationToken ct);

    /// <summary>
    /// Drives the multi-turn A2A InputRequired loop: send → wait for non-working
    /// result → on InputRequired, ask the handler for an answer, run repetition /
    /// max-rounds checks, and send a follow-up. Terminal results are returned
    /// as-is. The protocol-specific transport is abstracted via
    /// <paramref name="sendAndWait"/> — round counting, repetition detection,
    /// max-rounds enforcement, logging, and diagnostics live here so they cannot
    /// drift between v0.3, v1-polling, and v1-streaming.
    /// </summary>
    private async Task<AgentTaskResult?> RunInputRequiredLoopAsync(
        AgentTaskRequest taskRequest,
        IReadOnlyList<AgentMessagePart> initialParts,
        PendingA2ATask pending,
        SendAndWaitDelegate sendAndWait,
        CancellationToken ct)
    {
        var taskId = taskRequest.TaskId;
        var repetitionDetector = new InputRequiredRepetitionDetector(options.InputRequiredRepetitionThreshold);
        string? contextId = null;
        var parts = initialParts;

        while (!ct.IsCancellationRequested)
        {
            var result = await sendAndWait(parts, contextId, ct);
            if (result is null) return null;

            contextId ??= result.ContextId;
            pending.ContextId ??= contextId;

            // Terminal states — done
            if (result.State is AgentTaskState.Completed or AgentTaskState.Failed or AgentTaskState.Canceled)
                return result;

            // Anything other than InputRequired (or an unknown state) — return as-is.
            // This matches the previous "break + return result" semantics.
            if (result.State != AgentTaskState.InputRequired)
                return result;

            // ── InputRequired follow-up ──
            pending.InputRequiredRound++;
            if (pending.InputRequiredRound > options.MaxInputRequiredRounds)
            {
                logger.LogWarning(
                    "A2A task {TaskId} exceeded max InputRequired rounds ({Max})",
                    taskId, options.MaxInputRequiredRounds);
                A2ADiagnostics.InputRequiredBreaks.Add(1,
                    new KeyValuePair<string, object?>("rockbot.a2a.target_agent", pending.TargetAgent),
                    new KeyValuePair<string, object?>("rockbot.a2a.reason", "max_rounds"));
                return MakeLoopExceededResult(taskId, contextId, "max rounds exceeded");
            }

            var questionText = ExtractResultText(result);
            logger.LogInformation(
                "A2A task {TaskId} from '{AgentName}' requires input (round {Round})",
                taskId, pending.TargetAgent, pending.InputRequiredRound);

            var inputRequiredContext = new InputRequiredContext
            {
                TaskId = taskId,
                ContextId = contextId,
                TargetAgent = pending.TargetAgent,
                Skill = pending.Skill,
                QuestionText = questionText,
                PrimarySessionId = pending.PrimarySessionId,
                Round = pending.InputRequiredRound,
                Report = pending.InputRequiredReporter
            };
            var followUp = InputRequiredAnswerer is { } answer
                ? await answer(inputRequiredContext, ct)
                : await inputRequiredHandler.HandleAsync(inputRequiredContext, ct);

            if (repetitionDetector.Track(questionText, followUp.ResponseText))
            {
                logger.LogWarning(
                    "A2A task {TaskId} InputRequired loop stuck (repeated {Threshold}x)",
                    taskId, options.InputRequiredRepetitionThreshold);
                A2ADiagnostics.InputRequiredBreaks.Add(1,
                    new KeyValuePair<string, object?>("rockbot.a2a.target_agent", pending.TargetAgent),
                    new KeyValuePair<string, object?>("rockbot.a2a.reason", "repetition"));
                return MakeLoopExceededResult(taskId, contextId, "conversation stuck in a loop");
            }

            logger.LogInformation(
                "A2A InputRequired follow-up sent for task {TaskId} round {Round} (autonomous={Autonomous})",
                taskId, pending.InputRequiredRound, followUp.WasAutonomous);

            parts = TextOnlyParts(followUp.ResponseText);
        }

        return null;
    }

    // ── V0.3 dispatch ────────────────────────────────────────────────────────────

    private async Task<AgentTaskResult?> DispatchV03Async(
        HttpClient httpClient,
        Uri endpoint,
        AgentTaskRequest taskRequest,
        string taskId,
        IReadOnlyList<AgentMessagePart> initialParts,
        PendingA2ATask pending,
        CancellationToken ct)
    {
        var a2aClient = new A2AV03.A2AClient(endpoint, httpClient);

        return await RunInputRequiredLoopAsync(
            taskRequest, initialParts, pending,
            async (parts, contextId, c) =>
            {
                var sendParams = BuildV03SendParams(
                    MessageIdFor(pending), pending.RemoteTaskId, parts, contextId,
                    taskRequest.Skill, taskRequest.Message.Metadata);
                var a2aResponse = await a2aClient.SendMessageAsync(sendParams, c);
                if (a2aResponse is A2AV03.AgentTask agentTask)
                    NoteRemoteTaskId(pending, agentTask.Id);
                var result = MapV03Response(a2aResponse, taskId);

                if (result is { State: AgentTaskState.Working or AgentTaskState.Submitted })
                {
                    await PublishStatusUpdateAsync(result, pending.TargetAgent, taskId, c);
                    result = await PollV03UntilNonWorkingAsync(a2aClient, taskId, pending, c);
                }

                return result;
            },
            ct);
    }

    /// <summary>
    /// Builds a v0.3 <c>message/send</c>. <paramref name="remoteTaskId"/> is the agent's own task
    /// id, set when the message answers an InputRequired task so the agent continues that task
    /// rather than opening a new one.
    /// </summary>
    internal static A2AV03.MessageSendParams BuildV03SendParams(
        string messageId, string? remoteTaskId, IReadOnlyList<AgentMessagePart> parts, string? contextId,
        string skill, IReadOnlyDictionary<string, string>? extraMetadata = null)
    {
        return new A2AV03.MessageSendParams
        {
            Message = new A2AV03.AgentMessage
            {
                Role = A2AV03.MessageRole.User,
                MessageId = messageId,
                TaskId = remoteTaskId,
                ContextId = contextId,
                Parts = parts.Select(MapOutboundV03Part).ToList(),
                Metadata = BuildOutboundMetadata(skill, extraMetadata)
            }
        };
    }

    internal static A2AV03.Part MapOutboundV03Part(AgentMessagePart part)
    {
        if (string.Equals(part.Kind, "data", StringComparison.Ordinal) && part.Data is not null)
        {
            var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(part.Data)
                       ?? new Dictionary<string, JsonElement>();
            return new A2AV03.DataPart { Data = data };
        }

        return new A2AV03.TextPart { Text = part.Text ?? string.Empty };
    }

    private static IReadOnlyList<AgentMessagePart> TextOnlyParts(string text) =>
        [new AgentMessagePart { Kind = "text", Text = text }];

    private async Task<AgentTaskResult?> PollV03UntilNonWorkingAsync(
        A2AV03.A2AClient a2aClient,
        string taskId,
        PendingA2ATask pending,
        CancellationToken ct)
    {
        using var pollActivity = A2ADiagnostics.Source.StartActivity("rockbot.a2a.poll_loop");
        pollActivity?.SetTag("rockbot.a2a.task_id", taskId);
        pollActivity?.SetTag("rockbot.a2a.target_agent", pending.TargetAgent);
        pollActivity?.SetTag("rockbot.a2a.session_id", pending.PrimarySessionId);

        var remoteTaskId = RemoteTaskIdToFollow(pending);
        pollActivity?.SetTag("rockbot.a2a.remote_task_id", remoteTaskId);

        var delay = options.PollingInitialDelay;
        int attempt = 0;

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(delay, ct);
            attempt++;

            logger.LogInformation(
                "Polling task {TaskId} (agent task {RemoteTaskId}) to '{AgentName}' (attempt {Attempt}, delay {DelayMs}ms)",
                taskId, remoteTaskId, pending.TargetAgent, attempt, (long)delay.TotalMilliseconds);

            A2ADiagnostics.PollingAttempts.Add(1,
                new KeyValuePair<string, object?>("rockbot.a2a.target_agent", pending.TargetAgent));

            var task = await a2aClient.GetTaskAsync(remoteTaskId, ct);
            if (task is null)
            {
                delay = NextDelay(delay);
                continue;
            }

            NoteRemoteTaskId(pending, task.Id);
            var result = MapV03TaskResponse(task, taskId);
            if (result is null)
            {
                delay = NextDelay(delay);
                continue;
            }

            pending.ContextId ??= result.ContextId;

            if (result.State is AgentTaskState.Working or AgentTaskState.Submitted)
            {
                await PublishStatusUpdateAsync(result, pending.TargetAgent, taskId, ct);
                delay = NextDelay(delay);
                continue;
            }

            pollActivity?.SetTag("rockbot.a2a.total_polls", attempt);
            return result;
        }

        return null;
    }

    /// <summary>
    /// Maps an A2A v0.3 protocol SDK response to RockBot's internal <see cref="AgentTaskResult"/>.
    /// The V0.3 response is polymorphic: either an <see cref="A2AV03.AgentMessage"/>
    /// (immediate reply) or an <see cref="A2AV03.AgentTask"/> (task with status).
    /// </summary>
    internal static AgentTaskResult? MapV03Response(A2AV03.A2AResponse response, string taskId)
    {
        if (response is A2AV03.AgentMessage msg)
        {
            return new AgentTaskResult
            {
                TaskId = taskId,
                State = AgentTaskState.Completed,
                Message = MapV03Message(msg)
            };
        }

        if (response is A2AV03.AgentTask task)
        {
            return MapV03TaskResponse(task, taskId);
        }

        return null;
    }

    internal static AgentTaskResult? MapV03TaskResponse(A2AV03.AgentTask task, string taskId)
    {
        var state = task.Status.State switch
        {
            A2AV03.TaskState.Completed => AgentTaskState.Completed,
            A2AV03.TaskState.Failed => AgentTaskState.Failed,
            A2AV03.TaskState.Canceled => AgentTaskState.Canceled,
            A2AV03.TaskState.Working => AgentTaskState.Working,
            A2AV03.TaskState.InputRequired => AgentTaskState.InputRequired,
            A2AV03.TaskState.Submitted => AgentTaskState.Submitted,
            _ => AgentTaskState.Completed
        };

        return new AgentTaskResult
        {
            TaskId = taskId,
            ContextId = task.ContextId,
            State = state,
            Message = task.Status.Message is { } statusMsg ? MapV03Message(statusMsg) : null
        };
    }

    private static AgentMessage MapV03Message(A2AV03.AgentMessage msg) => new()
    {
        Role = msg.Role == A2AV03.MessageRole.Agent ? "assistant" : "user",
        Parts = msg.Parts.Select(p => new AgentMessagePart
        {
            Kind = p is A2AV03.TextPart ? "text" : "data",
            Text = p is A2AV03.TextPart tp ? tp.Text : null,
            Data = p is A2AV03.DataPart dp ? JsonSerializer.Serialize(dp.Data) : null
        }).ToList()
    };

    // ── V1 dispatch ──────────────────────────────────────────────────────────────

    private async Task<AgentTaskResult?> DispatchV1Async(
        A2AV1.A2AClient a2aClient,
        AgentTaskRequest taskRequest,
        string taskId,
        IReadOnlyList<AgentMessagePart> initialParts,
        PendingA2ATask pending,
        bool supportsStreaming,
        CancellationToken ct)
    {
        return await RunInputRequiredLoopAsync(
            taskRequest, initialParts, pending,
            (parts, contextId, c) =>
            {
                var sendRequest = BuildV1SendRequest(
                    MessageIdFor(pending), pending.RemoteTaskId, parts, contextId,
                    taskRequest.Skill, taskRequest.Message.Metadata);
                return SendV1AndWaitAsync(a2aClient, sendRequest, taskId, pending, supportsStreaming, c);
            },
            ct);
    }

    /// <summary>
    /// Sends one v1 message without streaming and, if the agent answers with a task that is still
    /// working, waits for it to leave Working/Submitted by the agent's own task id.
    /// </summary>
    private async Task<AgentTaskResult?> SendV1AndWaitAsync(
        A2AV1.A2AClient a2aClient,
        A2AV1.SendMessageRequest sendRequest,
        string taskId,
        PendingA2ATask pending,
        bool supportsStreaming,
        CancellationToken ct)
    {
        var a2aResponse = await a2aClient.SendMessageAsync(sendRequest, ct);
        if (a2aResponse.PayloadCase == A2AV1.SendMessageResponseCase.Task && a2aResponse.Task is { } agentTask)
            NoteRemoteTaskId(pending, agentTask.Id);
        var result = MapV1Response(a2aResponse, taskId);

        if (result is { State: AgentTaskState.Working or AgentTaskState.Submitted })
        {
            await PublishStatusUpdateAsync(result, pending.TargetAgent, taskId, ct);
            result = await WaitForNonWorkingV1Async(a2aClient, taskId, pending, supportsStreaming, ct);
        }

        return result;
    }

    // ── V1 streaming dispatch ───────────────────────────────────────────────────

    /// <summary>What happened to one streamed round.</summary>
    private sealed class StreamRound
    {
        /// <summary>Whether the stream has delivered any event from the agent.</summary>
        public bool AgentAnswered { get; set; }

        /// <summary>Why the stream itself failed, if it did.</summary>
        public Exception? Failure { get; set; }
    }

    /// <summary>
    /// Dispatches a v1 A2A task using streaming (<c>SendStreamingMessageAsync</c>).
    /// Consumes SSE events in real time, forwarding intermediate status updates to the
    /// internal bus. A stream that fails is recovered within its round: once the agent has
    /// answered, RockBot re-attaches to the agent's task (SubscribeToTask, then GetTask polling)
    /// rather than send the message again; if no event arrived, the round's message is sent once
    /// more without streaming. That re-send can reach an agent that did take the first copy but
    /// failed before its first event (a proxy timeout, say), which then sees the message twice.
    /// Earlier rounds are never re-sent.
    /// </summary>
    private async Task<AgentTaskResult?> DispatchV1StreamingAsync(
        A2AV1.A2AClient a2aClient,
        AgentTaskRequest taskRequest,
        string taskId,
        IReadOnlyList<AgentMessagePart> initialParts,
        PendingA2ATask pending,
        Activity? httpActivity,
        CancellationToken ct)
    {
        using var streamActivity = A2ADiagnostics.Source.StartActivity("rockbot.a2a.streaming_dispatch");
        streamActivity?.SetTag("rockbot.a2a.task_id", taskId);
        streamActivity?.SetTag("rockbot.a2a.target_agent", pending.TargetAgent);
        streamActivity?.SetTag("rockbot.a2a.session_id", pending.PrimarySessionId);

        return await RunInputRequiredLoopAsync(
            taskRequest, initialParts, pending,
            async (parts, contextId, c) =>
            {
                var sendRequest = BuildV1SendRequest(
                    MessageIdFor(pending), pending.RemoteTaskId, parts, contextId,
                    taskRequest.Skill, taskRequest.Message.Metadata);
                var round = new StreamRound();
                var result = await ConsumeV1StreamUntilNonWorkingAsync(a2aClient, sendRequest, taskId, pending, round, c);

                if (round.Failure is { } failure)
                {
                    httpActivity?.SetTag("rockbot.a2a.transport", "streaming-fallback");
                    streamActivity?.SetTag("rockbot.a2a.transport", "streaming-fallback");

                    if (round.AgentAnswered)
                    {
                        logger.LogWarning(failure,
                            "Stream for task {TaskId} to '{AgentName}' failed after the agent took the message; " +
                            "re-attaching to agent task {RemoteTaskId}",
                            taskId, pending.TargetAgent, pending.RemoteTaskId);
                        return await WaitForNonWorkingV1Async(a2aClient, taskId, pending, supportsStreaming: true, c);
                    }

                    logger.LogWarning(failure,
                        "Stream for task {TaskId} to '{AgentName}' failed before the agent answered; " +
                        "sending the message once more without streaming",
                        taskId, pending.TargetAgent);
                    return await SendV1AndWaitAsync(a2aClient, sendRequest, taskId, pending, supportsStreaming: true, c);
                }

                if (result is { State: AgentTaskState.Working or AgentTaskState.Submitted })
                    return await FollowAfterStreamEndedAsync(a2aClient, taskId, pending, result, c);

                return result;
            },
            ct);
    }

    /// <summary>
    /// The stream closed while the task was still running: follow it by the agent's id rather
    /// than report "working" as the answer. An agent that gave no task id, or that can't be
    /// followed (no SubscribeToTask or GetTask), still gets its last "working" result delivered,
    /// as before re-attaching existed.
    /// </summary>
    private async Task<AgentTaskResult?> FollowAfterStreamEndedAsync(
        A2AV1.A2AClient a2aClient,
        string taskId,
        PendingA2ATask pending,
        AgentTaskResult lastResult,
        CancellationToken ct)
    {
        if (pending.RemoteTaskId is null)
        {
            logger.LogWarning(
                "Stream for task {TaskId} to '{AgentName}' ended while still working, without the agent's task id; " +
                "delivering the last update",
                taskId, pending.TargetAgent);
            return lastResult;
        }

        logger.LogInformation(
            "Stream for task {TaskId} to '{AgentName}' ended while agent task {RemoteTaskId} was still working; re-attaching",
            taskId, pending.TargetAgent, pending.RemoteTaskId);
        try
        {
            // A subscription the agent refuses can end with no event at all: nothing learned.
            return await WaitForNonWorkingV1Async(a2aClient, taskId, pending, supportsStreaming: true, ct)
                   ?? lastResult;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Could not follow agent task {RemoteTaskId} for task {TaskId} to '{AgentName}' after its stream ended; " +
                "delivering the last update",
                pending.RemoteTaskId, taskId, pending.TargetAgent);
            return lastResult;
        }
    }

    /// <summary>
    /// Consumes a v1 SSE stream from <c>SendStreamingMessageAsync</c> until the task
    /// reaches a terminal state, transitions to <see cref="AgentTaskState.InputRequired"/>,
    /// or the stream ends. Working/Submitted updates are forwarded to the internal
    /// status topic. The InputRequired follow-up loop is handled one level up by
    /// <see cref="RunInputRequiredLoopAsync"/>.
    /// </summary>
    private async Task<AgentTaskResult?> ConsumeV1StreamUntilNonWorkingAsync(
        A2AV1.A2AClient a2aClient,
        A2AV1.SendMessageRequest sendRequest,
        string taskId,
        PendingA2ATask pending,
        StreamRound round,
        CancellationToken ct)
    {
        AgentTaskResult? lastResult = null;

        await using var events = a2aClient.SendStreamingMessageAsync(sendRequest, ct).GetAsyncEnumerator(ct);
        while (await NextStreamEventAsync(events, round, ct))
        {
            var evt = events.Current;
            round.AgentAnswered = true;
            A2ADiagnostics.StreamingEvents.Add(1,
                new KeyValuePair<string, object?>("rockbot.a2a.target_agent", pending.TargetAgent),
                new KeyValuePair<string, object?>("rockbot.a2a.event_type", evt.PayloadCase.ToString()));

            switch (evt.PayloadCase)
            {
                case A2AV1.StreamResponseCase.StatusUpdate when evt.StatusUpdate is { } su:
                    NoteRemoteTaskId(pending, su.TaskId);
                    lastResult = MapV1StatusUpdateEvent(su, taskId);
                    pending.ContextId ??= su.ContextId;

                    if (lastResult.State is AgentTaskState.Completed or AgentTaskState.Failed or AgentTaskState.Canceled
                        or AgentTaskState.InputRequired)
                        return lastResult;

                    if (lastResult.State is AgentTaskState.Working or AgentTaskState.Submitted)
                        await PublishStatusUpdateAsync(lastResult, pending.TargetAgent, taskId, ct);
                    break;

                case A2AV1.StreamResponseCase.Task when evt.Task is { } task:
                    NoteRemoteTaskId(pending, task.Id);
                    lastResult = MapV1TaskResponse(task, taskId);
                    pending.ContextId ??= task.ContextId;

                    if (lastResult is null) break;

                    if (lastResult.State is AgentTaskState.Completed or AgentTaskState.Failed or AgentTaskState.Canceled
                        or AgentTaskState.InputRequired)
                        return lastResult;

                    if (lastResult.State is AgentTaskState.Working or AgentTaskState.Submitted)
                        await PublishStatusUpdateAsync(lastResult, pending.TargetAgent, taskId, ct);
                    break;

                case A2AV1.StreamResponseCase.Message when evt.Message is { } msg:
                    return new AgentTaskResult
                    {
                        TaskId = taskId,
                        ContextId = pending.ContextId,
                        State = AgentTaskState.Completed,
                        Message = MapV1Message(msg)
                    };

                default:
                    logger.LogDebug("Ignoring streaming event with PayloadCase={PayloadCase} for task {TaskId}",
                        evt.PayloadCase, taskId);
                    break;
            }
        }

        return lastResult;
    }

    /// <summary>
    /// Reads the next stream event. A failure of the stream itself (connection, HTTP status,
    /// an error event, HttpClient's own timeout) is recorded on <paramref name="round"/> and ends
    /// the stream, so the caller can recover; failures while handling an event are not caught here.
    /// </summary>
    private static async ValueTask<bool> NextStreamEventAsync(
        IAsyncEnumerator<A2AV1.StreamResponse> events, StreamRound round, CancellationToken ct)
    {
        try
        {
            return await events.MoveNextAsync();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            round.Failure = ex;
            return false;
        }
    }

    /// <summary>
    /// Maps a streaming <see cref="A2AV1.TaskStatusUpdateEvent"/> to an <see cref="AgentTaskResult"/>.
    /// </summary>
    internal static AgentTaskResult MapV1StatusUpdateEvent(A2AV1.TaskStatusUpdateEvent statusUpdate, string taskId)
    {
        var state = statusUpdate.Status.State switch
        {
            A2AV1.TaskState.Completed => AgentTaskState.Completed,
            A2AV1.TaskState.Failed => AgentTaskState.Failed,
            A2AV1.TaskState.Canceled => AgentTaskState.Canceled,
            A2AV1.TaskState.Working => AgentTaskState.Working,
            A2AV1.TaskState.InputRequired => AgentTaskState.InputRequired,
            A2AV1.TaskState.Submitted => AgentTaskState.Submitted,
            A2AV1.TaskState.Rejected => AgentTaskState.Failed,
            A2AV1.TaskState.AuthRequired => AgentTaskState.InputRequired,
            _ => AgentTaskState.Completed
        };

        return new AgentTaskResult
        {
            TaskId = taskId,
            ContextId = statusUpdate.ContextId,
            State = state,
            Message = statusUpdate.Status.Message is { } msg ? MapV1Message(msg) : null
        };
    }

    /// <summary>
    /// Builds a v1 <c>SendMessage</c> request. <paramref name="remoteTaskId"/> is the agent's own
    /// task id, set when the message answers an InputRequired task so the agent continues that
    /// task rather than opening a new one.
    /// </summary>
    internal static A2AV1.SendMessageRequest BuildV1SendRequest(
        string messageId, string? remoteTaskId, IReadOnlyList<AgentMessagePart> parts, string? contextId,
        string skill, IReadOnlyDictionary<string, string>? extraMetadata = null)
    {
        // Per A2A spec, per-message metadata (skill, providerId, count, …) belongs
        // on Message.metadata, not SendMessageRequest.metadata. Receivers like
        // SocialAgent read Message.metadata for skill dispatch and per-skill params;
        // request-level metadata is at most a fallback for the skill key.
        return new A2AV1.SendMessageRequest
        {
            Message = new A2AV1.Message
            {
                Role = A2AV1.Role.User,
                MessageId = messageId,
                TaskId = remoteTaskId,
                ContextId = contextId,
                Parts = parts.Select(MapOutboundV1Part).ToList(),
                Metadata = BuildOutboundMetadata(skill, extraMetadata)
            }
        };
    }

    /// <summary>
    /// Builds the outbound A2A <c>Message.metadata</c> dict. Always includes
    /// <c>skill</c> (set from the tool argument). Caller-supplied metadata is
    /// serialized as JSON strings — receivers coerce to int/date/bool as needed.
    /// </summary>
    internal static Dictionary<string, JsonElement> BuildOutboundMetadata(
        string skill, IReadOnlyDictionary<string, string>? extraMetadata)
    {
        var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["skill"] = JsonSerializer.SerializeToElement(skill)
        };

        if (extraMetadata is null) return dict;

        foreach (var kvp in extraMetadata)
        {
            // Reserve "skill" — the executor already rejects this at the input
            // boundary, but defend in depth in case a future caller bypasses it.
            if (kvp.Key == "skill") continue;
            dict[kvp.Key] = JsonSerializer.SerializeToElement(kvp.Value);
        }

        return dict;
    }

    internal static A2AV1.Part MapOutboundV1Part(AgentMessagePart part)
    {
        if (string.Equals(part.Kind, "data", StringComparison.Ordinal) && part.Data is not null)
        {
            var element = JsonSerializer.Deserialize<JsonElement>(part.Data);
            var a2aPart = A2AV1.Part.FromData(element);
            if (!string.IsNullOrEmpty(part.MimeType))
                a2aPart.MediaType = part.MimeType;
            return a2aPart;
        }

        return new A2AV1.Part { Text = part.Text ?? string.Empty };
    }

    /// <summary>
    /// Waits for a v1 task to leave Working/Submitted. Prefers <c>SubscribeToTask</c>
    /// (SSE push) when the agent advertises streaming, falling back to <c>GetTask</c>
    /// polling if the subscription fails, closes before the task leaves Working/Submitted
    /// (or with no event at all), or streaming is unsupported.
    /// </summary>
    private async Task<AgentTaskResult?> WaitForNonWorkingV1Async(
        A2AV1.A2AClient a2aClient,
        string taskId,
        PendingA2ATask pending,
        bool supportsStreaming,
        CancellationToken ct)
    {
        var remoteTaskId = RemoteTaskIdToFollow(pending);

        if (supportsStreaming)
        {
            try
            {
                var subscribed = await SubscribeV1UntilNonWorkingAsync(a2aClient, taskId, remoteTaskId, pending, ct);
                if (subscribed is not null and not { State: AgentTaskState.Working or AgentTaskState.Submitted })
                    return subscribed;

                // A "working" result would be delivered as the answer (and untrack the task);
                // an empty one as an error. Neither is the outcome: keep following by polling.
                logger.LogInformation(
                    "Subscription to task {TaskId} (agent task {RemoteTaskId}) closed before the task finished; " +
                    "falling back to GetTask polling",
                    taskId, remoteTaskId);
                A2ADiagnostics.SubscribeFallbacks.Add(1,
                    new KeyValuePair<string, object?>("rockbot.a2a.target_agent", pending.TargetAgent));
            }
            // By token, not exception type: HttpClient's own timeout throws a TaskCanceledException.
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex,
                    "SubscribeToTask failed for task {TaskId} to '{AgentName}', falling back to GetTask polling",
                    taskId, pending.TargetAgent);
                A2ADiagnostics.SubscribeFallbacks.Add(1,
                    new KeyValuePair<string, object?>("rockbot.a2a.target_agent", pending.TargetAgent));
            }
        }

        return await PollV1UntilNonWorkingAsync(a2aClient, taskId, remoteTaskId, pending, ct);
    }

    /// <summary>
    /// Subscribes to an existing v1 task via <c>SubscribeToTaskAsync</c> and consumes
    /// SSE events until the task leaves Working/Submitted. Mirrors the event
    /// processing in <see cref="DispatchV1StreamingAsync"/>, but only for an
    /// already-created task (no initial SendMessage, no InputRequired follow-up
    /// here — that is handled one level up by the caller).
    /// </summary>
    private async Task<AgentTaskResult?> SubscribeV1UntilNonWorkingAsync(
        A2AV1.A2AClient a2aClient,
        string taskId,
        string remoteTaskId,
        PendingA2ATask pending,
        CancellationToken ct)
    {
        using var subActivity = A2ADiagnostics.Source.StartActivity("rockbot.a2a.subscribe_loop");
        subActivity?.SetTag("rockbot.a2a.task_id", taskId);
        subActivity?.SetTag("rockbot.a2a.remote_task_id", remoteTaskId);
        subActivity?.SetTag("rockbot.a2a.target_agent", pending.TargetAgent);
        subActivity?.SetTag("rockbot.a2a.session_id", pending.PrimarySessionId);

        logger.LogInformation(
            "Subscribing to task {TaskId} (agent task {RemoteTaskId}) updates from '{AgentName}' via SSE",
            taskId, remoteTaskId, pending.TargetAgent);

        var subscribeRequest = new A2AV1.SubscribeToTaskRequest { Id = remoteTaskId };
        AgentTaskResult? lastResult = null;
        int eventCount = 0;

        await foreach (var evt in a2aClient.SubscribeToTaskAsync(subscribeRequest, ct))
        {
            eventCount++;
            A2ADiagnostics.StreamingEvents.Add(1,
                new KeyValuePair<string, object?>("rockbot.a2a.target_agent", pending.TargetAgent),
                new KeyValuePair<string, object?>("rockbot.a2a.event_type", evt.PayloadCase.ToString()));

            switch (evt.PayloadCase)
            {
                case A2AV1.StreamResponseCase.StatusUpdate when evt.StatusUpdate is { } su:
                    NoteRemoteTaskId(pending, su.TaskId);
                    lastResult = MapV1StatusUpdateEvent(su, taskId);
                    pending.ContextId ??= su.ContextId;

                    if (lastResult.State is AgentTaskState.Completed or AgentTaskState.Failed or AgentTaskState.Canceled
                        or AgentTaskState.InputRequired)
                    {
                        subActivity?.SetTag("rockbot.a2a.total_events", eventCount);
                        return lastResult;
                    }

                    if (lastResult.State is AgentTaskState.Working or AgentTaskState.Submitted)
                        await PublishStatusUpdateAsync(lastResult, pending.TargetAgent, taskId, ct);
                    break;

                case A2AV1.StreamResponseCase.Task when evt.Task is { } task:
                    NoteRemoteTaskId(pending, task.Id);
                    lastResult = MapV1TaskResponse(task, taskId);
                    pending.ContextId ??= task.ContextId;

                    if (lastResult is null) break;

                    if (lastResult.State is AgentTaskState.Completed or AgentTaskState.Failed or AgentTaskState.Canceled
                        or AgentTaskState.InputRequired)
                    {
                        subActivity?.SetTag("rockbot.a2a.total_events", eventCount);
                        return lastResult;
                    }

                    if (lastResult.State is AgentTaskState.Working or AgentTaskState.Submitted)
                        await PublishStatusUpdateAsync(lastResult, pending.TargetAgent, taskId, ct);
                    break;

                case A2AV1.StreamResponseCase.Message when evt.Message is { } msg:
                    subActivity?.SetTag("rockbot.a2a.total_events", eventCount);
                    return new AgentTaskResult
                    {
                        TaskId = taskId,
                        ContextId = pending.ContextId,
                        State = AgentTaskState.Completed,
                        Message = MapV1Message(msg)
                    };

                default:
                    logger.LogDebug("Ignoring subscribe event with PayloadCase={PayloadCase} for task {TaskId}",
                        evt.PayloadCase, taskId);
                    break;
            }
        }

        subActivity?.SetTag("rockbot.a2a.total_events", eventCount);
        return lastResult;
    }

    private async Task<AgentTaskResult?> PollV1UntilNonWorkingAsync(
        A2AV1.A2AClient a2aClient,
        string taskId,
        string remoteTaskId,
        PendingA2ATask pending,
        CancellationToken ct)
    {
        using var pollActivity = A2ADiagnostics.Source.StartActivity("rockbot.a2a.poll_loop");
        pollActivity?.SetTag("rockbot.a2a.task_id", taskId);
        pollActivity?.SetTag("rockbot.a2a.remote_task_id", remoteTaskId);
        pollActivity?.SetTag("rockbot.a2a.target_agent", pending.TargetAgent);
        pollActivity?.SetTag("rockbot.a2a.session_id", pending.PrimarySessionId);

        var delay = options.PollingInitialDelay;
        int attempt = 0;

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(delay, ct);
            attempt++;

            logger.LogInformation(
                "Polling task {TaskId} (agent task {RemoteTaskId}) to '{AgentName}' (attempt {Attempt}, delay {DelayMs}ms)",
                taskId, remoteTaskId, pending.TargetAgent, attempt, (long)delay.TotalMilliseconds);

            A2ADiagnostics.PollingAttempts.Add(1,
                new KeyValuePair<string, object?>("rockbot.a2a.target_agent", pending.TargetAgent));

            var getRequest = new A2AV1.GetTaskRequest { Id = remoteTaskId };
            var task = await a2aClient.GetTaskAsync(getRequest, ct);
            if (task is null)
            {
                delay = NextDelay(delay);
                continue;
            }

            NoteRemoteTaskId(pending, task.Id);
            var result = MapV1TaskResponse(task, taskId);
            if (result is null)
            {
                delay = NextDelay(delay);
                continue;
            }

            pending.ContextId ??= result.ContextId;

            if (result.State is AgentTaskState.Working or AgentTaskState.Submitted)
            {
                await PublishStatusUpdateAsync(result, pending.TargetAgent, taskId, ct);
                delay = NextDelay(delay);
                continue;
            }

            pollActivity?.SetTag("rockbot.a2a.total_polls", attempt);
            return result;
        }

        return null;
    }

    /// <summary>
    /// Maps an A2A v1 protocol SDK response to RockBot's internal <see cref="AgentTaskResult"/>.
    /// The V1 response uses <see cref="A2AV1.SendMessageResponseCase"/> to discriminate
    /// between a <see cref="A2AV1.Message"/> and an <see cref="A2AV1.AgentTask"/>.
    /// </summary>
    internal static AgentTaskResult? MapV1Response(A2AV1.SendMessageResponse response, string taskId)
    {
        switch (response.PayloadCase)
        {
            case A2AV1.SendMessageResponseCase.Message when response.Message is { } msg:
                return new AgentTaskResult
                {
                    TaskId = taskId,
                    State = AgentTaskState.Completed,
                    Message = MapV1Message(msg)
                };

            case A2AV1.SendMessageResponseCase.Task when response.Task is { } task:
                return MapV1TaskResponse(task, taskId);

            default:
                return null;
        }
    }

    internal static AgentTaskResult? MapV1TaskResponse(A2AV1.AgentTask task, string taskId)
    {
        var state = task.Status.State switch
        {
            A2AV1.TaskState.Completed => AgentTaskState.Completed,
            A2AV1.TaskState.Failed => AgentTaskState.Failed,
            A2AV1.TaskState.Canceled => AgentTaskState.Canceled,
            A2AV1.TaskState.Working => AgentTaskState.Working,
            A2AV1.TaskState.InputRequired => AgentTaskState.InputRequired,
            A2AV1.TaskState.Submitted => AgentTaskState.Submitted,
            A2AV1.TaskState.Rejected => AgentTaskState.Failed,
            A2AV1.TaskState.AuthRequired => AgentTaskState.InputRequired,
            _ => AgentTaskState.Completed
        };

        return new AgentTaskResult
        {
            TaskId = taskId,
            ContextId = task.ContextId,
            State = state,
            Message = task.Status.Message is { } statusMsg ? MapV1Message(statusMsg) : null
        };
    }

    private static AgentMessage MapV1Message(A2AV1.Message msg) => new()
    {
        Role = msg.Role == A2AV1.Role.Agent ? "assistant" : "user",
        Parts = msg.Parts.Select(p => new AgentMessagePart
        {
            Kind = p.ContentCase == A2AV1.PartContentCase.Text ? "text" : "data",
            Text = p.ContentCase == A2AV1.PartContentCase.Text ? p.Text : null,
            Data = p.ContentCase == A2AV1.PartContentCase.Data ? JsonSerializer.Serialize(p.Data) : null
        }).ToList()
    };

    // ── Helpers ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// The message id for the next outbound message: RockBot's task id for the first message,
    /// a fresh id for each InputRequired answer (message ids must be unique).
    /// </summary>
    private static string MessageIdFor(PendingA2ATask pending) =>
        pending.InputRequiredRound == 0 ? pending.TaskId : Guid.NewGuid().ToString("N");

    /// <summary>
    /// Records the task id an HTTP agent reported. The agent assigns it, so it is what every
    /// later call about the task (GetTask, SubscribeToTask, an InputRequired answer) must carry.
    /// </summary>
    private void NoteRemoteTaskId(PendingA2ATask pending, string? remoteTaskId)
    {
        if (string.IsNullOrEmpty(remoteTaskId) || remoteTaskId == pending.RemoteTaskId)
            return;

        var previous = pending.RemoteTaskId;
        pending.RemoteTaskId = remoteTaskId;

        if (previous is null)
            logger.LogInformation(
                "Agent '{AgentName}' opened task {RemoteTaskId} for A2A task {TaskId}",
                pending.TargetAgent, remoteTaskId, pending.TaskId);
        else
            logger.LogWarning(
                "Agent '{AgentName}' moved A2A task {TaskId} from its task {PreviousTaskId} to {RemoteTaskId}",
                pending.TargetAgent, pending.TaskId, previous, remoteTaskId);
    }

    /// <summary>
    /// The task id to follow a still-working task by: the agent's own. An agent that reports a
    /// task as working without ever giving its id breaks the protocol; RockBot's id is the only
    /// guess left, which works for an agent that adopted the message id as its task id.
    /// </summary>
    private string RemoteTaskIdToFollow(PendingA2ATask pending)
    {
        if (pending.RemoteTaskId is { } remoteTaskId)
            return remoteTaskId;

        logger.LogWarning(
            "Agent '{AgentName}' reported A2A task {TaskId} as unfinished without giving its own task id; " +
            "following it up with RockBot's id",
            pending.TargetAgent, pending.TaskId);
        return pending.TaskId;
    }

    private async Task PublishStatusUpdateAsync(
        AgentTaskResult result, string agentName, string correlationId, CancellationToken ct)
    {
        var statusUpdate = new AgentTaskStatusUpdate
        {
            TaskId = result.TaskId,
            ContextId = result.ContextId,
            State = result.State,
            Message = result.Message
        };
        var envelope = statusUpdate.ToEnvelope<AgentTaskStatusUpdate>(
            source: agentName,
            correlationId: correlationId);
        await publisher.PublishAsync(options.StatusTopic, envelope, ct);
    }

    private TimeSpan NextDelay(TimeSpan current) =>
        TimeSpan.FromMilliseconds(
            Math.Min(current.TotalMilliseconds * 2, options.PollingMaxDelay.TotalMilliseconds));

    private static string ExtractResultText(AgentTaskResult result) =>
        result.Message?.Parts.FirstOrDefault(p => p.Kind == "text")?.Text ?? "(no message)";

    private static AgentTaskResult MakeLoopExceededResult(string taskId, string? contextId, string reason) =>
        new()
        {
            TaskId = taskId,
            ContextId = contextId,
            State = AgentTaskState.Failed,
            Message = new AgentMessage
            {
                Role = "assistant",
                Parts = [new AgentMessagePart
                {
                    Kind = "text",
                    Text = $"The multi-turn conversation was terminated: {reason}. " +
                           "Consider breaking the request into smaller parts or providing more specific instructions."
                }]
            }
        };

    private static ToolInvokeResponse Error(ToolInvokeRequest req, string msg) =>
        new() { ToolCallId = req.ToolCallId, ToolName = req.ToolName, Content = msg, IsError = true };
}
