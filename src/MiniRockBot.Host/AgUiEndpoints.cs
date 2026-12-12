using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;
using AGUI.Abstractions;
using Microsoft.Extensions.AI;
using MiniRockBot.Kernel;
using MiniRockBot.Kernel.Store;

namespace MiniRockBot.Host;

/// <summary>
/// The AG-UI channel: <c>POST /agui</c> puts a message in a thread's inbox and streams the run that takes it as server-sent
/// events; <c>GET /agui/threads/{id}/messages</c> returns the thread's history.
/// </summary>
public static class AgUiEndpoints
{
    /// <summary>Key in <c>forwardedProps</c> that names the model alias for a new thread.</summary>
    public const string ModelProperty = "model";

    private static readonly AGUIJsonSerializerContext Json = new(
        new JsonSerializerOptions(AGUIJsonSerializerContext.Default.Options)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

    public static void MapAgUi(this WebApplication app)
    {
        app.MapPost("/agui", RunAsync);
        app.MapGet("/agui/threads/{threadId}/messages", HistoryAsync);
    }

    private static async Task RunAsync(
        HttpContext context, SessionRunner runner, KernelStore store, KernelOptions options, IModelCatalog models,
        IHostApplicationLifetime lifetime)
    {
        var ct = context.RequestAborted;
        RunAgentInput? input;
        try
        {
            input = await JsonSerializer.DeserializeAsync(context.Request.Body, Json.RunAgentInput, ct);
        }
        catch (JsonException ex)
        {
            await RefuseAsync(context, $"The body is not a valid RunAgentInput: {ex.Message}");
            return;
        }

        var text = input?.Messages?.OfType<AGUIUserMessage>().LastOrDefault()?.Content.ToString();
        if (input is null || string.IsNullOrWhiteSpace(input.ThreadId) || string.IsNullOrWhiteSpace(text))
        {
            await RefuseAsync(context, "A run needs a threadId and a user message.");
            return;
        }

        // The alias applies when the thread is new; an existing thread keeps its model.
        if (await store.GetSessionAsync(input.ThreadId, ct) is null)
        {
            var alias = ModelAlias(input.ForwardedProperties) ?? options.DefaultModel;
            if (models.Find(alias) is null)
            {
                await RefuseAsync(context, $"No model is configured with the alias '{alias}'. Configured: {string.Join(", ", models.Aliases)}.");
                return;
            }
            await store.GetOrCreateSessionAsync(input.ThreadId, "user", alias, ct: ct);
        }

        var response = context.Response;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";

        // Subscribe before submitting, so no event of the run that takes the message is missed.
        // The turn is the agent's work, not the request's: a client that goes away stops getting
        // events, but the turn runs on.
        var events = Channel.CreateUnbounded<TurnEvent>();
        using var subscription = runner.Subscribe(input.ThreadId, e =>
        {
            events.Writer.TryWrite(e);
            return ValueTask.CompletedTask;
        });
        var inboxId = await runner.SubmitAsync(input.ThreadId, "user", text, ct);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        string? runId = null;
        try
        {
            await foreach (var turnEvent in events.Reader.ReadAllAsync(stop.Token))
            {
                // The stream is the run that takes this message: from a new run's start, or from
                // the step where it joins a run already going.
                if (runId is null)
                {
                    if (turnEvent is RunFailed { RunId: "" })
                    {
                        await WriteAsync(response, turnEvent, stop.Token);
                        break;
                    }
                    if (turnEvent is InputDelivered delivered && delivered.InboxId == inboxId)
                    {
                        runId = delivered.RunId;
                        await WriteAsync(response, new RunStarted(input.ThreadId, runId), stop.Token);
                    }
                    continue;
                }
                if (turnEvent.RunId != runId || turnEvent is RunStarted or InputDelivered)
                    continue;

                await WriteAsync(response, turnEvent, stop.Token);
                if (turnEvent is RunFinished or RunFailed)
                    break;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private static async Task WriteAsync(HttpResponse response, TurnEvent turnEvent, CancellationToken ct)
    {
        foreach (var e in Map(turnEvent))
        {
            e.Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await response.WriteAsync($"data: {JsonSerializer.Serialize(e, Json.BaseEvent)}\n\n", ct);
        }
        await response.Body.FlushAsync(ct);
    }

    private static async Task<IResult> HistoryAsync(string threadId, KernelStore store, CancellationToken ct)
    {
        if (await store.GetSessionAsync(threadId, ct) is null)
            return Results.NotFound();

        var messages = await store.GetMessagesAsync(threadId, includeCompacted: true, ct: ct);
        return Results.Ok(messages
            .Where(m => m.Message.Role == ChatRole.User || m.Message.Role == ChatRole.Assistant)
            .Where(m => !string.IsNullOrEmpty(m.Message.Text))
            .Select(m => new { seq = m.Sequence, role = m.Message.Role.Value, text = m.Message.Text, at = m.CreatedAt }));
    }

    internal static IEnumerable<BaseEvent> Map(TurnEvent turnEvent)
    {
        switch (turnEvent)
        {
            case RunStarted e:
                yield return new RunStartedEvent { ThreadId = e.SessionId, RunId = e.RunId };
                break;
            case TextStarted e:
                yield return new TextMessageStartEvent { MessageId = e.MessageId, Role = "assistant" };
                break;
            case TextDelta e:
                yield return new TextMessageContentEvent { MessageId = e.MessageId, Delta = e.Text };
                break;
            case TextEnded e:
                yield return new TextMessageEndEvent { MessageId = e.MessageId };
                break;
            case ToolCallStarted e:
                yield return new ToolCallStartEvent { ToolCallId = e.CallId, ToolCallName = e.Name };
                yield return new ToolCallArgsEvent { ToolCallId = e.CallId, Delta = e.ArgumentsJson };
                yield return new ToolCallEndEvent { ToolCallId = e.CallId };
                break;
            case ToolCallFinished e:
                yield return new ToolCallResultEvent
                {
                    MessageId = Guid.NewGuid().ToString("N"), ToolCallId = e.CallId, Content = e.Result, Role = "tool",
                };
                break;
            case RunFinished e:
                if (e.StopReason is not null)
                {
                    yield return new CustomEvent
                    {
                        Name = "minirockbot.stopped",
                        Value = JsonSerializer.SerializeToElement(new { reason = e.StopReason }),
                    };
                }
                yield return new RunFinishedEvent { ThreadId = e.SessionId, RunId = e.RunId };
                break;
            case RunFailed e:
                yield return new RunErrorEvent { Code = "run_failed", Message = e.Message };
                break;
        }
    }

    private static string? ModelAlias(JsonElement? forwardedProps) =>
        forwardedProps is { ValueKind: JsonValueKind.Object } props
        && props.TryGetProperty(ModelProperty, out var model)
        && model.ValueKind == JsonValueKind.String
            ? model.GetString()
            : null;

    private static async Task RefuseAsync(HttpContext context, string message)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = message }, context.RequestAborted);
    }
}
