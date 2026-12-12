using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using MiniRockBot.Kernel.Store;
using MiniRockBot.Kernel.Workspace;

namespace MiniRockBot.Kernel;

/// <summary>
/// The one model loop: call the model, run the tools it asks for, repeat until it answers
/// without a tool call or a cap ends the run. Every message is stored as it happens, so a
/// restart loses at most the step in flight.
/// </summary>
public sealed class AgentLoop(
    KernelStore store,
    IModelCatalog models,
    ToolSet tools,
    PromptBuilder prompts,
    WorkspaceContextLoader workspace,
    KernelOptions options,
    ILogger<AgentLoop> logger,
    TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionGates = new();

    /// <summary>
    /// Runs one turn for <paramref name="sessionId"/> on <paramref name="userText"/>. One turn per
    /// session at a time; a second caller waits for the first.
    /// </summary>
    public async Task RunAsync(string sessionId, string userText, Func<TurnEvent, ValueTask> emit, CancellationToken ct)
    {
        var session = await store.GetSessionAsync(sessionId, ct)
            ?? throw new InvalidOperationException($"No session '{sessionId}'.");

        // Never removed; stage 1.3 replaces these gates with the inbox serializer.
        var gate = _sessionGates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await RunLockedAsync(session, userText, Serialized(session.Id, emit, ct), ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Wraps a listener so it gets one event at a time (parallel tool calls report concurrently)
    /// and so a failing listener, such as a client that went away, never stops the run.
    /// </summary>
    private Func<TurnEvent, ValueTask> Serialized(string sessionId, Func<TurnEvent, ValueTask> emit, CancellationToken ct)
    {
        var one = new SemaphoreSlim(1, 1);
        var broken = false;
        return async e =>
        {
            await one.WaitAsync();
            try
            {
                if (!broken)
                    await emit(e);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                broken = true;
                logger.LogWarning(ex, "A listener for session {SessionId} failed; the run continues without it", sessionId);
            }
            finally
            {
                one.Release();
            }
        };
    }

    private async Task RunLockedAsync(SessionInfo session, string userText, Func<TurnEvent, ValueTask> emit, CancellationToken ct)
    {
        var runId = Guid.NewGuid().ToString("N");
        await emit(new RunStarted(session.Id, runId));

        var model = models.Find(session.Model);
        if (model is null)
        {
            await emit(new RunFailed(session.Id, runId, $"No model is configured with the alias '{session.Model}'."));
            return;
        }

        await store.AppendMessagesAsync(session.Id, [new ChatMessage(ChatRole.User, userText)], ct);

        try
        {
            var stopReason = await LoopAsync(session, runId, model, emit, ct);
            await emit(new RunFinished(session.Id, runId, stopReason));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Run {RunId} in session {SessionId} failed", runId, session.Id);
            await emit(new RunFailed(session.Id, runId, ex.Message));
        }
    }

    private async Task<string?> LoopAsync(
        SessionInfo session, string runId, ModelEntry model, Func<TurnEvent, ValueTask> emit, CancellationToken ct)
    {
        var chatOptions = tools.Functions.Count == 0 ? null : new ChatOptions { Tools = [.. tools.Functions] };

        for (var iteration = 0; ; iteration++)
        {
            if (iteration >= options.MaxIterationsPerRun)
                return $"The run reached its limit of {options.MaxIterationsPerRun} model calls.";

            var history = await store.GetMessagesAsync(session.Id, ct: ct);
            var messages = prompts.Build(session, history, await workspace.LoadAsync(ct), _time.GetUtcNow());

            var response = await StreamAsync(session, runId, model, messages, chatOptions, emit, ct);
            await store.AppendMessagesAsync(session.Id, response.Messages, ct);

            var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            if (calls.Count == 0)
                return null;

            var results = await Task.WhenAll(calls.Select(call => InvokeAsync(session, runId, call, emit, ct)));
            await store.AppendMessagesAsync(session.Id, [new ChatMessage(ChatRole.Tool, [.. results])], ct);
        }
    }

    private static async Task<ChatResponse> StreamAsync(
        SessionInfo session, string runId, ModelEntry model, List<ChatMessage> messages, ChatOptions? chatOptions,
        Func<TurnEvent, ValueTask> emit, CancellationToken ct)
    {
        var updates = new List<ChatResponseUpdate>();
        string? textId = null;

        try
        {
            await foreach (var update in model.Client.GetStreamingResponseAsync(messages, chatOptions, ct))
            {
                updates.Add(update);
                var text = update.Text;
                if (string.IsNullOrEmpty(text))
                    continue;
                if (textId is null)
                {
                    textId = Guid.NewGuid().ToString("N");
                    await emit(new TextStarted(session.Id, runId, textId));
                }
                await emit(new TextDelta(session.Id, runId, textId, text));
            }
        }
        finally
        {
            // A stream that fails part-way still closes the message it opened.
            if (textId is not null)
                await emit(new TextEnded(session.Id, runId, textId));
        }

        return updates.ToChatResponse();
    }

    private async Task<AIContent> InvokeAsync(
        SessionInfo session, string runId, FunctionCallContent call, Func<TurnEvent, ValueTask> emit, CancellationToken ct)
    {
        var argumentsJson = JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions);
        await emit(new ToolCallStarted(session.Id, runId, call.CallId, call.Name, argumentsJson));

        string result;
        var function = tools.Find(call.Name);
        if (function is null)
        {
            result = $"Error: there is no tool named '{call.Name}'.";
        }
        else
        {
            try
            {
                var arguments = new AIFunctionArguments(call.Arguments)
                {
                    Context = new Dictionary<object, object?> { [ToolSet.SessionKey] = session },
                };
                var value = await function.InvokeAsync(arguments, ct);
                result = value switch
                {
                    null => "",
                    string s => s,
                    JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() ?? "",
                    _ => JsonSerializer.Serialize(value, AIJsonUtilities.DefaultOptions),
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Tool {Tool} failed in session {SessionId}", call.Name, session.Id);
                result = $"Error: {ex.Message}";
            }
        }

        await emit(new ToolCallFinished(session.Id, runId, call.CallId, result));
        return new FunctionResultContent(call.CallId, result);
    }
}
