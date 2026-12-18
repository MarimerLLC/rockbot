using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RockBot.Kernel.Store;
using RockBot.Kernel.Workspace;

namespace RockBot.Kernel;

/// <summary>
/// The one model loop: take the session's pending inputs, call the model, run the tools it asks
/// for, take inputs that arrived meanwhile, repeat until it answers without a tool call or a cap
/// ends the run. Every message is stored as it happens, and a run cut short by a restart is
/// resumed, so a restart loses at most the step in flight. One run per session at a time is the
/// caller's job (<see cref="SessionRunner"/>).
/// </summary>
public sealed class AgentLoop
{
    private readonly KernelStore _store;
    private readonly IModelCatalog _models;
    private readonly ToolSet _tools;
    private readonly PromptBuilder _prompts;
    private readonly WorkspaceContextLoader _workspace;
    private readonly Compactor _compactor;
    private readonly HistoryMirror _mirror;
    private readonly KernelOptions _options;
    private readonly ILogger<AgentLoop> _logger;
    private readonly TimeProvider _time;
    private readonly TimeZoneInfo _homeZone;

    public AgentLoop(
        KernelStore store, IModelCatalog models, ToolSet tools, PromptBuilder prompts, WorkspaceContextLoader workspace,
        Compactor compactor, HistoryMirror mirror, KernelOptions options, ILogger<AgentLoop> logger, TimeProvider? time = null)
    {
        _store = store;
        _models = models;
        _tools = tools;
        _prompts = prompts;
        _workspace = workspace;
        _compactor = compactor;
        _mirror = mirror;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _homeZone = TimeZoneInfo.FindSystemTimeZoneById(options.HomeTimeZone);
    }

    /// <summary>The message an inbox input becomes.</summary>
    public static ChatMessage Render(InboxItem item) => new(ChatRole.User, item.Kind switch
    {
        InputKinds.User or InputKinds.Task or InputKinds.UserTask => item.Payload,
        InputKinds.Schedule => $"[Scheduled job fired. Its instructions, saved when it was created:]\n{item.Payload}",
        _ => $"[Event: {item.Kind}]\n{item.Payload}",
    });

    /// <summary>
    /// Runs one turn for the session on its pending inputs (or, after a restart, on where the cut
    /// short run left off). Cancelling <paramref name="ct"/> leaves the run open, to resume.
    /// </summary>
    /// <param name="handOn">
    /// Receives the run's outcome before the run is closed, so an outcome a restart interrupts is
    /// handed on again by the resumed run rather than lost.
    /// </param>
    public async Task<TurnResult> RunTurnAsync(
        string sessionId, Func<TurnEvent, ValueTask> emit, CancellationToken ct, Func<TurnResult, Task>? handOn = null)
    {
        var session = await _store.GetSessionAsync(sessionId, ct)
            ?? throw new InvalidOperationException($"No session '{sessionId}'.");
        var runId = Guid.NewGuid().ToString("N");
        var kinds = new List<string>();
        emit = Serialized(sessionId, emit, ct);
        await _store.SetOpenRunAsync(sessionId, runId, ct);
        var metrics = KernelDiagnostics.StartRun(session, runId);
        var outcome = "cancelled";

        try
        {
            var result = await RunAsync(session, runId, emit, kinds, metrics, ct);
            outcome = result.Error is not null ? "failed" : result.StopReason is not null ? "stopped" : "completed";
            if (handOn is not null)
                await handOn(result);
            return result;
        }
        finally
        {
            metrics.End(outcome);
            if (!ct.IsCancellationRequested)
            {
                await _store.SetOpenRunAsync(sessionId, null, CancellationToken.None);
                await _mirror.SyncAsync(sessionId, CancellationToken.None);
            }
        }
    }

    private async Task<TurnResult> RunAsync(
        SessionInfo session, string runId, Func<TurnEvent, ValueTask> emit, List<string> kinds, KernelDiagnostics.RunMetrics metrics,
        CancellationToken ct)
    {
        var sessionId = session.Id;
        await emit(new RunStarted(sessionId, runId));
        if (await DeliverAsync(sessionId, runId, emit, kinds, ct) == 0 && await FinalAnswerAsync(sessionId, ct) is { } answer)
        {
            // A run cut short after its final answer was stored: no model call is left to make,
            // but the answer is handed on again, since a restart may have come before that.
            await emit(new RunFinished(sessionId, runId, null));
            return new TurnResult(runId, kinds, answer, null, null);
        }

        var model = _models.Find(session.Model);
        if (model is null)
        {
            var error = $"No model is configured with the alias '{session.Model}'.";
            await emit(new RunFailed(sessionId, runId, error));
            return new TurnResult(runId, kinds, null, null, error);
        }

        try
        {
            var (reply, stopReason) = await LoopAsync(sessionId, runId, model, emit, kinds, metrics, ct);
            await emit(new RunFinished(sessionId, runId, stopReason));
            return new TurnResult(runId, kinds, reply, stopReason, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Run {RunId} in session {SessionId} failed", runId, sessionId);
            await emit(new RunFailed(sessionId, runId, ex.Message));
            return new TurnResult(runId, kinds, null, null, ex.Message);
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
                _logger.LogWarning(ex, "A listener for session {SessionId} failed; the run continues without it", sessionId);
            }
            finally
            {
                one.Release();
            }
        };
    }

    private async Task<int> DeliverAsync(
        string sessionId, string runId, Func<TurnEvent, ValueTask> emit, List<string> kinds, CancellationToken ct)
    {
        var items = await _store.DeliverPendingAsync(sessionId, Render, ct);
        foreach (var item in items)
        {
            kinds.Add(item.Kind);
            await emit(new InputDelivered(sessionId, runId, item.Id));
        }
        return items.Count;
    }

    /// <summary>
    /// When the session's last message is a final answer (assistant, no tool call): what the model
    /// said since the last input, as <see cref="LoopAsync"/> would have returned it. Null otherwise.
    /// </summary>
    private async Task<string?> FinalAnswerAsync(string sessionId, CancellationToken ct)
    {
        var history = await _store.GetMessagesAsync(sessionId, ct: ct);
        if (history.Count == 0 || history[^1].Message.Role != ChatRole.Assistant
            || history[^1].Message.Contents.OfType<FunctionCallContent>().Any())
            return null;
        var said = new List<string>();
        for (var i = history.Count - 1; i >= 0 && history[i].Message.Role != ChatRole.User; i--)
        {
            if (history[i].Message.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(history[i].Message.Text))
                said.Insert(0, history[i].Message.Text.Trim());
        }
        return string.Join("\n\n", said);
    }

    /// <summary>
    /// Runs model steps to the end of the run: everything the model said in it, and the reason a
    /// cap stopped it. The text written beside tool calls counts: a run nobody watches reaches the
    /// user only as its outcome, and item 10 (local) wrote the report beside its last tool call.
    /// </summary>
    private async Task<(string? Reply, string? StopReason)> LoopAsync(
        string sessionId, string runId, ModelEntry model, Func<TurnEvent, ValueTask> emit, List<string> kinds,
        KernelDiagnostics.RunMetrics metrics, CancellationToken ct)
    {
        var chatOptions = _tools.Functions.Count == 0 ? null : new ChatOptions { Tools = [.. _tools.Functions] };
        var said = new List<string>();
        string? Said() => said.Count == 0 ? null : string.Join("\n\n", said);
        // The attachment bytes a run has loaded, so each is read from the database once per run.
        var looked = new Dictionary<long, StoredAttachment>();

        for (var iteration = 0; ; iteration++)
        {
            if (iteration >= _options.MaxIterationsPerRun)
                return (Said(), $"The run reached its limit of {_options.MaxIterationsPerRun} model calls.");
            if (await CapReachedAsync(runId, model, ct) is { } cap)
                return (Said(), cap);

            var (session, history, messages) = await BuildAsync(sessionId, model, looked, ct);
            var estimated = await _compactor.EstimateAsync(messages, ct);
            if (_compactor.IsDue(model, messages, estimated)
                && await TryCompactAsync(session, runId, model, history, messages[0], metrics, ct))
                (_, _, messages) = await BuildAsync(sessionId, model, looked, ct);

            ChatResponse response;
            using (var call = KernelDiagnostics.StartModelCall(model))
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                response = await StreamAsync(sessionId, runId, model, messages, chatOptions, emit, ct);
                await RecordUsageAsync(sessionId, runId, model, response, metrics, call, started, estimated);
            }
            await _store.AppendMessagesAsync(sessionId, response.Messages, ct);
            await _mirror.SyncAsync(sessionId, ct);

            if (!string.IsNullOrWhiteSpace(response.Text))
                said.Add(response.Text.Trim());
            var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            if (calls.Count == 0)
                return (Said(), null);

            var results = await Task.WhenAll(calls.Select(call => InvokeAsync(sessionId, runId, call, kinds, emit, metrics, ct)));
            await _store.AppendMessagesAsync(sessionId, [new ChatMessage(ChatRole.Tool, [.. results])], ct);
            // Inputs that arrived while the model and tools worked join this run here.
            await DeliverAsync(sessionId, runId, emit, kinds, ct);
        }
    }

    internal async Task<(SessionInfo Session, IReadOnlyList<StoredMessage> History, List<ChatMessage> Messages)> BuildAsync(
        string sessionId, ModelEntry model, Dictionary<long, StoredAttachment> looked, CancellationToken ct)
    {
        var session = (await _store.GetSessionAsync(sessionId, ct))!;
        var history = await _store.GetMessagesAsync(sessionId, ct: ct);
        var workspace = await _workspace.LoadAsync(ct);
        var messages = _prompts.Build(session, history, workspace, _time.GetUtcNow());
        await AttachAsync(sessionId, model, messages, looked, ct);
        return (session, history, messages);
    }

    /// <summary>
    /// Puts the files a tool result saved back into the prompt, from their stored bytes. The message
    /// built here is new, so the stored history keeps its text and the ids only; a model that has
    /// taken the session's place and cannot be shown one is told what was there instead. The bytes
    /// come from <paramref name="looked"/>, the run's cache, so each is read once per run.
    /// </summary>
    internal async Task AttachAsync(
        string sessionId, ModelEntry model, List<ChatMessage> messages, Dictionary<long, StoredAttachment> looked, CancellationToken ct)
    {
        var ids = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().SelectMany(ToolResult.AttachmentIds).ToList();
        if (ids.Count == 0)
            return;

        var missing = ids.Where(id => !looked.ContainsKey(id)).Distinct().ToList();
        if (missing.Count > 0)
            foreach (var attachment in await _store.LoadAttachmentsAsync(missing, withData: true, ct))
                looked[attachment.Id] = attachment;

        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            var contents = new List<AIContent>();
            var any = false;
            foreach (var content in message.Contents)
            {
                if (content is not FunctionResultContent result || ToolResult.AttachmentIds(result) is not { Count: > 0 } attached)
                {
                    contents.Add(content);
                    continue;
                }

                any = true;
                // The text the model read then, and the file itself now, or what stands in for it.
                var parts = new List<AIContent> { new TextContent(ToolResult.TextOf(result)) };
                var shown = false;
                foreach (var id in attached)
                {
                    if (!looked.TryGetValue(id, out var attachment))
                        continue;
                    if (FileMedia.CanTake(model, attachment.MediaType))
                    {
                        parts.Add(new DataContent(attachment.Data ?? [], attachment.MediaType));
                        shown = true;
                    }
                    else
                        parts.Add(new TextContent(Replaced(attachment.MediaType)));
                }

                // A model shown no file gets the texts as one string, not a list a text-only API
                // would serialize as JSON; the ids stay with it, for the token estimate.
                contents.Add(shown
                    ? new FunctionResultContent(result.CallId, parts)
                    : new FunctionResultContent(result.CallId, string.Join(" ", parts.OfType<TextContent>().Select(t => t.Text))));
                contents[^1].AdditionalProperties = result.AdditionalProperties;
            }

            if (any)
                messages[i] = new ChatMessage(message.Role, contents) { AuthorName = message.AuthorName, MessageId = message.MessageId };
        }
    }

    /// <summary>What stands in place of a file the current model cannot be shown.</summary>
    private static string Replaced(string mediaType) =>
        mediaType == FileMedia.PdfMediaType
            ? "(A PDF was shown here to an earlier model; the current model can't read it.)"
            : "(An image was shown here to an earlier model; the current model can't see it.)";

    /// <summary>Compacts, or logs why it could not: a failed summary leaves the prompt as it was.</summary>
    private async Task<bool> TryCompactAsync(
        SessionInfo session, string runId, ModelEntry model, IReadOnlyList<StoredMessage> history, ChatMessage system,
        KernelDiagnostics.RunMetrics metrics, CancellationToken ct)
    {
        try
        {
            var compacted = await _compactor.CompactAsync(
                session, model, history, Compactor.Estimate(system), r => RecordUsageAsync(session.Id, runId, model, r, metrics), ct);
            KernelDiagnostics.Compacted(model.Alias, compacted ? "done" : "skipped");
            return compacted;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Compaction of session {SessionId} failed; the run goes on uncompacted", session.Id);
            KernelDiagnostics.Compacted(model.Alias, "failed");
            return false;
        }
    }

    /// <summary>
    /// The reason to stop when a token or spend cap is reached; null otherwise. The spend cap stops
    /// only priced models: a model with no price (a local one) costs nothing, so a day spent on paid
    /// models never blocks it.
    /// </summary>
    private async Task<string?> CapReachedAsync(string runId, ModelEntry model, CancellationToken ct)
    {
        if (await _store.GetRunTokensAsync(runId, ct) >= _options.MaxTokensPerRun)
            return $"The run reached its limit of {_options.MaxTokensPerRun:N0} tokens.";

        if (model.Price is null)
            return null;
        var local = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _homeZone);
        var midnight = new DateTimeOffset(local.Date, _homeZone.GetUtcOffset(local.Date));
        if (await _store.GetSpendSinceAsync(midnight, ct) >= _options.MaxSpendPerDay)
            return $"Today's estimated model spend reached the daily limit of ${_options.MaxSpendPerDay:0.00}. Models with no price, such as a local one, still run.";
        return null;
    }

    private async Task RecordUsageAsync(
        string sessionId, string runId, ModelEntry model, ChatResponse response, KernelDiagnostics.RunMetrics metrics,
        System.Diagnostics.Activity? call = null, long? started = null, int? contextTokens = null)
    {
        if (response.Usage is not { } usage)
        {
            KernelDiagnostics.ModelCalled(metrics, model, response, 0, call, started, contextTokens);
            return;
        }
        var input = usage.InputTokenCount ?? 0;
        var output = usage.OutputTokenCount ?? 0;
        var cached = usage.CachedInputTokenCount ?? 0;
        var write = usage.AdditionalCounts?.TryGetValue(ModelPrice.CacheWriteKey, out var w) == true ? w : 0;
        var cost = model.Price?.Cost(input, output, cached, write) ?? 0;
        KernelDiagnostics.ModelCalled(metrics, model, response, cost, call, started, contextTokens);
        await _store.RecordUsageAsync(new UsageRecord(runId, sessionId, model.Alias, input, output, cached, write, cost));
    }

    private static async Task<ChatResponse> StreamAsync(
        string sessionId, string runId, ModelEntry model, List<ChatMessage> messages, ChatOptions? chatOptions,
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
                    await emit(new TextStarted(sessionId, runId, textId));
                }
                await emit(new TextDelta(sessionId, runId, textId, text));
            }
        }
        finally
        {
            // A stream that fails part-way still closes the message it opened.
            if (textId is not null)
                await emit(new TextEnded(sessionId, runId, textId));
        }

        return updates.ToChatResponse();
    }

    private async Task<AIContent> InvokeAsync(
        string sessionId, string runId, FunctionCallContent call, IReadOnlyList<string> kinds, Func<TurnEvent, ValueTask> emit,
        KernelDiagnostics.RunMetrics metrics, CancellationToken ct)
    {
        var argumentsJson = JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions);
        await emit(new ToolCallStarted(sessionId, runId, call.CallId, call.Name, argumentsJson));

        using var activity = KernelDiagnostics.StartTool(call.Name, call.CallId);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var ok = false;
        string result;
        IReadOnlyList<ToolAttachment>? handed = null;
        var function = _tools.Find(call.Name);
        if (function is null)
        {
            result = $"Error: there is no tool named '{call.Name}'.";
        }
        else
        {
            try
            {
                var session = (await _store.GetSessionAsync(sessionId, ct))!;
                var attachments = new List<ToolAttachment>();
                var arguments = new AIFunctionArguments(call.Arguments)
                {
                    Context = new Dictionary<object, object?>
                    {
                        [ToolSet.SessionKey] = session, [ToolSet.RunKey] = runId, [ToolSet.InputsKey] = kinds.ToArray(),
                        [ToolSet.AttachmentsKey] = attachments,
                    },
                };
                var value = await function.InvokeAsync(arguments, ct);
                result = value switch
                {
                    null => "",
                    string s => s,
                    JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() ?? "",
                    _ => JsonSerializer.Serialize(value, AIJsonUtilities.DefaultOptions),
                };
                handed = attachments.Count > 0 ? attachments : null;
                ok = true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Tool {Tool} failed in session {SessionId}", call.Name, sessionId);
                result = $"Error: {ex.Message}";
            }
        }

        KernelDiagnostics.ToolCalled(metrics, activity, call.Name, ok, started);
        await emit(new ToolCallFinished(sessionId, runId, call.CallId, result));

        var content = new FunctionResultContent(call.CallId, result);
        if (handed is null)
            return content;

        // The bytes stay in the database, not in the history: the prompt takes them back from the ids.
        var ids = new List<long>();
        foreach (var attachment in handed)
            ids.Add(await _store.SaveAttachmentAsync(sessionId, attachment, ct));
        content.AdditionalProperties = new() { [ToolResult.AttachmentsKey] = ids };
        return content;
    }
}
