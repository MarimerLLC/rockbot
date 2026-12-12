using System.Text.Json;
using A2A;
using MiniRockBot.Bridge.Mcp;

namespace MiniRockBot.Bridge.Operations;

/// <summary>
/// Messages to A2A agents. An answer at once (a message, or a task that already ended) goes back to
/// the caller; a task still working becomes an <c>a2a</c> operation, which the bridge polls with
/// <c>GetTask</c> on its own lifetime and takes up again after a restart, like an MCP task.
/// </summary>
internal sealed partial class TaskOperations
{
    /// <summary>Sends <paramref name="message"/>; the gate has passed it already.</summary>
    public async Task<McpCallResponse> SendA2AAsync(
        string agent, A2AAgentSettings settings, string message, string? session, string? run, string caller, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(message))
            return McpCallResponse.Fail("invalid-arguments", "A message to an agent needs its text: {\"message\": \"...\"}.");
        var background = !string.IsNullOrWhiteSpace(session);
        if (background && ReserveSlot(session!) is { } refusal)
            return McpCallResponse.Fail("too-many-operations",
                $"The message to {agent} was not sent: {refusal}. Wait for one to end, or cancel one (`rb ops list`, `rb ops cancel ID`).");
        try
        {
            var seconds = Math.Max(1, settings.TimeoutSeconds);
            var request = new SendMessageRequest
            {
                Message = new Message { Role = Role.User, MessageId = Guid.NewGuid().ToString("N"), Parts = [Part.FromText(message)] },
                // With a session to tell, a slow agent's task comes back working and is followed here.
                Configuration = new SendMessageConfiguration { ReturnImmediately = background },
            };
            SendMessageResponse response;
            try
            {
                response = await agents.Client(settings, TimeSpan.FromSeconds(seconds)).SendMessageAsync(request, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                return A2AFailure(agent, ex, seconds);
            }

            if (response.Message is { } answer)
                return Answered(Text(answer.Parts));
            var task = response.Task!;
            if (Ending(task) is { } ended)
                return ended.Status == OperationStatus.Completed
                    ? Answered(AnswerText(task))
                    : McpCallResponse.Fail("tool-error", $"A2A agent '{agent}' {ended.Reason}.");
            if (!background)
            {
                await TryCancelA2AAsync(agent, task.Id);
                return McpCallResponse.Fail("failed", task.Status.State is TaskState.InputRequired or TaskState.AuthRequired
                    ? $"A2A agent '{agent}' asked for input (\"{StatusText(task) ?? "no question given"}\"), and with no session to answer from, the bridge has cancelled its task."
                    : $"A2A agent '{agent}' is still working on it (task {task.Id}), and with no session to tell, the bridge has cancelled it.");
            }
            return await RecordA2AAsync(agent, settings, message, session!, run, caller, task);
        }
        finally
        {
            if (background)
                ReleaseSlot(session!);
        }
    }

    private async Task<McpCallResponse> RecordA2AAsync(
        string agent, A2AAgentSettings settings, string message, string session, string? run, string caller, AgentTask task)
    {
        try
        {
            var now = time.GetUtcNow();
            var op = new Operation(
                OperationStore.NewId(), OperationKinds.A2A, OperationStatus.Running, agent, "send", task.Id,
                JsonSerializer.Serialize(new { message, contextId = task.ContextId }), session, run, caller, now,
                now + TimeSpan.FromMinutes(Math.Max(0.01, settings.TaskTimeoutMinutes)), null, null, null, null, false, false);
            await store.AddAsync(op, CancellationToken.None);
            Launch(op, resumed: false);
            logger.LogInformation("A2A {Agent} works on a message as operation {Id} (task {TaskId}) for session {Session}", agent, op.Id, task.Id, session);
            return new McpCallResponse(false, null, [new McpContentItem("text",
                $"A2A agent {agent} works on it in the background as operation {op.Id}. Its answer comes to this session as an event " +
                $"when it ends (at the latest in {Minutes(op.Deadline - now)}). Don't send the same message again; " +
                $"`rb ops list` shows what is running and `rb ops cancel {op.Id}` stops it.")], op.Id);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not record A2A task {TaskId} of {Agent}; cancelling it", task.Id, agent);
            await TryCancelA2AAsync(agent, task.Id);
            return McpCallResponse.Fail("failed", $"The message to {agent} was cancelled: the bridge couldn't record its task. Try again later.");
        }
    }

    /// <summary>Polls one A2A task until it ends, then records and delivers the ending.</summary>
    private async Task ObserveA2AAsync(Running running, CancellationTokenSource deadline, bool resumed)
    {
        var op = running.Op;
        var ct = running.Cts.Token;
        var delay = PollDelay(null);
        var failures = 0;
        var limit = Math.Max(1, options.CurrentValue.TaskPollFailureLimit);
        var pollNow = resumed;
        try
        {
            while (true)
            {
                if (!pollNow)
                    await Task.Delay(delay, time, ct);
                pollNow = false;
                var settings = agents.Settings(op.Server);
                if (settings is null || settings.Problem() is not null)
                {
                    await EndAsync(running, OperationStatus.Lost, settings is null
                        ? $"its A2A agent \"{op.Server}\" is no longer configured"
                        : $"its A2A agent \"{op.Server}\" can't be used: {settings.Problem()}");
                    return;
                }
                AgentTask task;
                try
                {
                    task = await agents.Client(settings, TimeSpan.FromSeconds(Math.Max(1, settings.TimeoutSeconds)))
                        .GetTaskAsync(new GetTaskRequest { Id = op.Remote }, ct);
                    failures = 0;
                }
                catch (A2AException ex) when (ex.ErrorCode == A2AErrorCode.TaskNotFound)
                {
                    await EndAsync(running, OperationStatus.Lost, "the agent no longer has it (it may have restarted, or kept the task only for a limited time)");
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning("Checking operation {Id} on A2A {Agent} failed ({Failures}/{Limit}): {Error}", op.Id, op.Server, failures + 1, limit, ex.Message);
                    if (++failures >= limit)
                    {
                        await EndAsync(running, OperationStatus.Lost, $"its A2A agent \"{op.Server}\" kept failing to report on it");
                        return;
                    }
                    delay = Backoff(delay);
                    continue;
                }

                if (task.Status.State is TaskState.InputRequired or TaskState.AuthRequired)
                {
                    // Not answered yet (stage 4.2): the agent would wait for nobody.
                    await TryCancelA2AAsync(op.Server, op.Remote);
                    await EndAsync(running, OperationStatus.Failed,
                        $"asked for input, which mini-rockbot can't give it yet: \"{StatusText(task) ?? "(no question given)"}\"");
                    return;
                }
                if (Ending(task) is { } ended)
                {
                    await EndAsync(running, ended.Status, ended.Status == OperationStatus.Cancelled ? running.CancelReason ?? ended.Reason : ended.Reason,
                        ended.Status == OperationStatus.Completed ? Answered(AnswerText(task)) : null);
                    return;
                }
                // Still working: look less often the longer it takes.
                delay = Backoff(delay);
            }
        }
        catch (OperationCanceledException) when (running.Cts.IsCancellationRequested)
        {
            if (running.CancelReason is null && lifetime.ApplicationStopping.IsCancellationRequested)
            {
                // The bridge is stopping: the task goes on at the agent, and the next start follows it again.
                _running.TryRemove(op.Id, out _);
                return;
            }
            var timedOut = running.CancelReason is null && deadline.IsCancellationRequested;
            await TryCancelA2AAsync(op.Server, op.Remote);
            await EndAsync(running, timedOut ? OperationStatus.TimedOut : OperationStatus.Cancelled,
                timedOut ? $"it didn't finish by its deadline ({Minutes(op.Deadline - op.Created)})" : running.CancelReason);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Operation {Id} (A2A {Agent}) failed in the bridge", op.Id, op.Server);
            await TryCancelA2AAsync(op.Server, op.Remote);
            await EndAsync(running, OperationStatus.Lost, $"the bridge lost track of it ({ex.Message})");
        }
        finally
        {
            deadline.Dispose();
        }
    }

    /// <summary>How a task ended, or null while it hasn't.</summary>
    private static (string Status, string? Reason)? Ending(AgentTask task) => task.Status.State switch
    {
        TaskState.Completed => (OperationStatus.Completed, null),
        TaskState.Failed => (OperationStatus.Failed, $"failed: {StatusText(task) ?? "it gave no reason"}"),
        TaskState.Rejected => (OperationStatus.Failed, $"refused it: {StatusText(task) ?? "it gave no reason"}"),
        TaskState.Canceled => (OperationStatus.Cancelled, "the agent cancelled it"),
        _ => null,
    };

    private static McpCallResponse Answered(string text) => new(false, null, [new McpContentItem("text", text)]);

    private static string? StatusText(AgentTask task) =>
        task.Status.Message is { } message && Text(message.Parts) is { Length: > 0 } text ? text : null;

    /// <summary>A finished task's answer: its artifacts, then its last status message.</summary>
    private static string AnswerText(AgentTask task)
    {
        var parts = (task.Artifacts ?? []).Select(a => Text(a.Parts)).Append(StatusText(task) ?? "").Where(t => t.Length > 0).ToList();
        return parts.Count > 0 ? string.Join("\n\n", parts) : "(the agent finished without saying anything)";
    }

    private static string Text(IEnumerable<Part>? parts) =>
        string.Join("\n", (parts ?? []).Select(p =>
            p.Text
            ?? (p.Data is { } data ? data.GetRawText()
            : p.Url is { } url ? $"[file {p.Filename} {p.MediaType} at {url}]"
            : p.Raw is { } raw ? $"[file {p.Filename} {p.MediaType}, {raw.Length} bytes, not shown]"
            : "(an empty part)"))).Trim();

    private static McpCallResponse A2AFailure(string agent, Exception ex, int seconds) => ex switch
    {
        OperationCanceledException or TimeoutException => McpCallResponse.Fail("timeout",
            $"A2A agent '{agent}' did not answer within {seconds} seconds. It may have received the message: check before sending it again."),
        A2AException a2a => McpCallResponse.Fail("rejected", $"A2A agent '{agent}' refused the message: {a2a.Message}"),
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden } http => McpCallResponse.Fail("auth",
            $"A2A agent '{agent}' refused the bridge's credentials (HTTP {(int)http.StatusCode!}). The user must fix its configuration; sending again will not help."),
        _ => McpCallResponse.Fail("unavailable", $"A2A agent '{agent}' could not be reached: {ex.Message}"),
    };

    /// <summary>Best effort: asks the agent to stop the task.</summary>
    private async Task TryCancelA2AAsync(string agent, string taskId)
    {
        if (agents.Settings(agent) is not { } settings || settings.Problem() is not null)
            return;
        try
        {
            using var timeout = new CancellationTokenSource(CancelTimeout);
            await agents.Client(settings, CancelTimeout).CancelTaskAsync(new CancelTaskRequest { Id = taskId }, timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not ask A2A {Agent} to cancel task {TaskId}: {Error}", agent, taskId, ex.Message);
        }
    }
}
