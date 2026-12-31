using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Channels;
using AGUI.Abstractions;
using Microsoft.AspNetCore.Http.Features;
using RockBot.Kernel;
using RockBot.Kernel.Store;
using RockBot.Kernel.Workspace;

namespace RockBot.Host;

/// <summary>
/// The AG-UI channel: <c>POST /agui</c> puts a message in a thread's inbox and streams the run that takes it as server-sent
/// events; <c>GET /agui/threads</c> lists the threads a client may show, <c>GET /agui/threads/{id}/messages</c>
/// returns one's history, <c>POST /agui/threads/{id}/cancel</c> stops the run a thread is working on,
/// <c>PATCH /agui/threads/{id}</c> names or clears a thread's, and <c>DELETE /agui/threads/{id}</c>
/// archives one — nothing is hard-deleted.
/// </summary>
public static class AgUiEndpoints
{
    /// <summary>Key in <c>forwardedProps</c> that names the model alias: a new thread's, or the one an existing thread switches to.</summary>
    public const string ModelProperty = "model";

    /// <summary>Key in <c>forwardedProps</c> that carries the workspace paths of the files attached to the message.</summary>
    public const string AttachmentsProperty = "attachments";

    /// <summary>Most attachments one run may carry.</summary>
    private const int MaxAttachments = 20;

    private const string UploadHint =
        $"Send files with POST /workspace/uploads and name their paths in forwardedProps.{AttachmentsProperty}.";

    private static readonly AGUIJsonSerializerContext Json = new(
        new JsonSerializerOptions(AGUIJsonSerializerContext.Default.Options)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

    public static void MapAgUi(this WebApplication app)
    {
        app.MapPost("/agui", RunAsync);
        app.MapGet("/agui/threads", ThreadsAsync);
        app.MapGet("/agui/threads/{threadId}/messages", HistoryAsync);
        app.MapPost("/agui/threads/{threadId}/cancel", CancelAsync);
        app.MapPatch("/agui/threads/{threadId}", PatchThreadAsync);
        app.MapPut("/agui/threads/{threadId}/main", SetMainAsync);
        app.MapDelete("/agui/threads/{threadId}/main", ClearMainAsync);
        app.MapDelete("/agui/threads/{threadId}", DeleteThreadAsync);
        app.MapGet("/agui/notify", NotifyAsync);
        app.MapGet("/agui/notifications", NotificationsAsync);
    }

    /// <summary>
    /// Stops the run a thread is working on (#988): the kernel cancels its turn, closes the run and
    /// notes the stop, so the thread's stream ends with <c>rockbot.stopped</c>. Only a user
    /// thread's open run can be stopped; the body says whether a run was actually stopped.
    /// </summary>
    private static async Task<IResult> CancelAsync(string threadId, SessionRunner runner, CancellationToken ct) =>
        Results.Ok(new { stopped = await runner.CancelTurnAsync(threadId, ct) });

    private static async Task RunAsync(
        HttpContext context, SessionRunner runner, KernelStore store, KernelOptions options, IModelCatalog models,
        ISandbox sandbox, HostOptions host, IHostApplicationLifetime lifetime)
    {
        var ct = context.RequestAborted;
        // Clients resend the whole conversation, files included, so Kestrel's 30 MB default is soon met.
        context.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize = host.MaxUploadBytes * 2;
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
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            await RefuseAsync(context, $"The body is over the limit of {host.MaxUploadBytes * 2} bytes. {UploadHint}", ex.StatusCode);
            return;
        }

        if (input is null || string.IsNullOrWhiteSpace(input.ThreadId))
        {
            await RefuseAsync(context, "A run needs a threadId.");
            return;
        }
        var (attachments, attachmentError) = ReadAttachments(input.ForwardedProperties);
        if (attachmentError is not null)
        {
            await RefuseAsync(context, attachmentError);
            return;
        }
        var (text, files, contentError) = ReadContent(input.Messages?.OfType<AGUIUserMessage>().LastOrDefault()?.Content ?? default);
        if (contentError is not null)
        {
            await RefuseAsync(context, contentError);
            return;
        }
        if (files.FirstOrDefault(file => file.Content.Length > host.MaxUploadBytes) is { } over)
        {
            await RefuseAsync(context, $"'{over.Name}' is over the upload limit of {host.MaxUploadBytes} bytes.", StatusCodes.Status413PayloadTooLarge);
            return;
        }
        if (attachments.Count + files.Count > MaxAttachments)
        {
            await RefuseAsync(context, $"A run carries at most {MaxAttachments} attachments.");
            return;
        }
        // A run may carry attachments and no text; it is refused only when it carries neither.
        if (string.IsNullOrWhiteSpace(text) && attachments.Count + files.Count == 0)
        {
            await RefuseAsync(context, "A run needs a user message or an attachment.");
            return;
        }

        // A new thread gets the alias (or the default); an existing thread switches to a named
        // alias, which its next run uses (a run already working keeps its model to the end).
        var existing = await store.GetSessionAsync(input.ThreadId, ct);
        var alias = ModelAlias(input.ForwardedProperties) ?? existing?.Model ?? options.DefaultModel;
        if (models.Find(alias) is not { } model)
        {
            await RefuseAsync(context, $"No model is configured with the name '{alias}'. Configured: {string.Join(", ", models.Names)}.");
            return;
        }
        alias = model.Alias; // what is stored, so the session follows its alias to a newer model

        // Files in the message become uploads, so the agent reads them as it does any other.
        try
        {
            foreach (var file in files)
                attachments.Add((await WorkspaceEndpoints.StoreUploadAsync(sandbox, file.Name, file.Content, ct)).Path);
        }
        catch (SandboxException ex)
        {
            await RefuseAsync(context, $"The message's files could not be stored: {ex.Message}");
            return;
        }

        if (existing is null)
            await store.GetOrCreateSessionAsync(input.ThreadId, "user", alias, ct: ct);
        else if (existing.Model != alias)
            await store.SetSessionModelAsync(input.ThreadId, alias, ct);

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
        var inboxId = await runner.SubmitAsync(input.ThreadId, "user", UserInput.WithAttachments(text, attachments), ct);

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

    /// <summary>
    /// Server-sent notifications, each a <c>rockbot.notification</c> custom event with its id.
    /// With <c>Last-Event-ID</c> (or <c>?after=</c>) it first replays what came after that id;
    /// without, it starts from now. With <c>?threads=true</c> it also sends, for user threads only,
    /// a <c>rockbot.thread</c> custom event — with no id, so <c>Last-Event-ID</c> stays the feed's —
    /// when a run takes an input and when it ends, so a second device sees what was sent from the first.
    /// </summary>
    private static async Task NotifyAsync(
        HttpContext context, Notifier notifier, SessionRunner runner, KernelStore store, IHostApplicationLifetime lifetime,
        long? after, bool? threads)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
        var ct = stop.Token;
        var response = context.Response;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";

        // Subscribe first, then replay, so nothing published in between is missed. One writer loop
        // writes everything the channel carries: null says a notification was stored, an event is
        // thread news (whether it is a user's thread is read from the store here, not in the listener).
        var live = Channel.CreateUnbounded<TurnEvent?>();
        using var subscription = notifier.Subscribe(n =>
        {
            live.Writer.TryWrite(null);
            return ValueTask.CompletedTask;
        });
        using var threadNews = threads == true
            ? runner.SubscribeAll(e =>
            {
                if (e is InputDelivered or RunFinished or RunFailed)
                    live.Writer.TryWrite(e);
                return ValueTask.CompletedTask;
            })
            : null;

        var last = long.TryParse(context.Request.Headers["Last-Event-ID"], out var header) ? header
            : after ?? await store.GetLastNotificationIdAsync(ct);
        try
        {
            await response.Body.FlushAsync(ct);
            while (await store.GetNotificationsAfterAsync(last, ct: ct) is { Count: > 0 } missed)
            {
                foreach (var n in missed)
                    last = await WriteNotificationAsync(response, n, ct);
            }
            // A push only says something new was stored: reading from the store keeps the ids in
            // order even when concurrent publishes are pushed out of order.
            await foreach (var news in live.Reader.ReadAllAsync(ct))
            {
                if (news is null)
                {
                    foreach (var n in await store.GetNotificationsAfterAsync(last, ct: ct))
                        last = await WriteNotificationAsync(response, n, ct);
                }
                else if (await store.GetSessionAsync(news.SessionId, ct) is { Kind: SessionKinds.User })
                {
                    var e = new CustomEvent
                    {
                        Name = "rockbot.thread",
                        Value = JsonSerializer.SerializeToElement(new
                        {
                            threadId = news.SessionId, runId = news.RunId, kind = news is InputDelivered ? "input" : "end",
                        }),
                        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    };
                    await response.WriteAsync($"data: {JsonSerializer.Serialize(e, Json.BaseEvent)}\n\n", ct);
                    await response.Body.FlushAsync(ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static async Task<long> WriteNotificationAsync(HttpResponse response, Notification n, CancellationToken ct)
    {
        var e = new CustomEvent
        {
            Name = "rockbot.notification",
            Value = JsonSerializer.SerializeToElement(new { id = n.Id, sessionId = n.SessionId, runId = n.RunId, kind = n.Kind, text = n.Text, at = n.CreatedAt }),
            Timestamp = n.CreatedAt.ToUnixTimeMilliseconds(),
        };
        await response.WriteAsync($"id: {n.Id}\ndata: {JsonSerializer.Serialize<BaseEvent>(e, Json.BaseEvent)}\n\n", ct);
        await response.Body.FlushAsync(ct);
        return n.Id;
    }

    /// <summary>The user's threads, and the schedule, A2A and operations sessions whose replies they read; newest first.</summary>
    private static async Task<IResult> ThreadsAsync(int? limit, KernelStore store, KernelOptions options, IModelCatalog models, CancellationToken ct)
    {
        var sessions = await store.ListSessionsAsync(
            [SessionKinds.User, SessionKinds.Schedule, SessionKinds.A2A, SessionKinds.Operations], Math.Clamp(limit ?? 100, 1, 500), ct);
        return Results.Ok(new
        {
            defaultModel = models.NameOf(options.DefaultModel),
            models = models.Names,
            main = await store.GetMainThreadAsync(ct),
            threads = sessions.Select(s => new
            {
                id = s.Session.Id, kind = s.Session.Kind, model = models.NameOf(s.Session.Model), created = s.Session.CreatedAt,
                lastActivity = s.LastActivity, running = s.Session.OpenRun is not null, title = s.Session.Title,
            }),
        });
    }

    /// <summary>The body of a thread PATCH: the title to give the thread; null (or left out)
    /// clears it.</summary>
    public sealed record PatchThreadBody(string? Title);

    /// <summary>Names a thread (<c>PATCH /agui/threads/{id}</c>): the title it carries from then
    /// on, or null to clear it back to its id. 404 for a thread the Host doesn't know; 400 for a
    /// title over <see cref="KernelStore.MaxTitleChars"/> characters — refused, not truncated.</summary>
    private static async Task<IResult> PatchThreadAsync(string threadId, PatchThreadBody? body, KernelStore store, CancellationToken ct)
    {
        if (await store.GetSessionAsync(threadId, ct) is null)
            return Results.NotFound();
        var title = body?.Title;
        if (title is not null && title.Trim().Length > KernelStore.MaxTitleChars)
            return Results.Json(new { error = $"A title carries at most {KernelStore.MaxTitleChars} characters." },
                statusCode: StatusCodes.Status400BadRequest);
        await store.SetSessionTitleAsync(threadId, title, ct);
        return Results.NoContent();
    }

    /// <summary>Makes a thread the Main conversation (<c>PUT /agui/threads/{id}/main</c>): the one
    /// the clients open by default. 404 for a thread the Host doesn't know; 409 for an archived one or
    /// one that isn't the user's (a schedule's, another agent's).</summary>
    private static async Task<IResult> SetMainAsync(string threadId, KernelStore store, CancellationToken ct)
    {
        if (await store.GetSessionAsync(threadId, ct) is not { } session)
            return Results.NotFound();
        if (session.ArchivedAt is not null || session.Kind != SessionKinds.User)
            return Results.Json(new { error = "Only a conversation that is not archived can be Main." },
                statusCode: StatusCodes.Status409Conflict);
        await store.SetMainThreadAsync(threadId, ct);
        return Results.NoContent();
    }

    /// <summary>Removes the Main pointer (<c>DELETE /agui/threads/{id}/main</c>): 204 whether or not
    /// the thread is Main — when another thread is, nothing changes.</summary>
    private static async Task<IResult> ClearMainAsync(string threadId, KernelStore store, CancellationToken ct)
    {
        if (await store.GetMainThreadAsync(ct) == threadId)
            await store.SetMainThreadAsync(null, ct);
        return Results.NoContent();
    }

    /// <summary>Removes a thread (<c>DELETE /agui/threads/{id}</c>): the Host archives it — it
    /// leaves the thread list, and nothing is deleted. 404 for a thread the Host doesn't know;
    /// 409 while its run is working, while an enabled schedule owns it, or while it is the Main
    /// conversation — the message says what to stop, cancel or make Main first. Archiving one
    /// already archived is 204 all the same.</summary>
    private static async Task<IResult> DeleteThreadAsync(string threadId, KernelStore store, CancellationToken ct)
    {
        var session = await store.GetSessionAsync(threadId, ct);
        if (session is null)
            return Results.NotFound();
        if (session.OpenRun is not null)
            return Results.Problem("This conversation is working. Stop it first.", statusCode: StatusCodes.Status409Conflict);
        if (await store.GetActiveScheduleForSessionAsync(threadId, ct) is not null)
            return Results.Problem("This conversation belongs to an active schedule. Cancel the schedule first.",
                statusCode: StatusCodes.Status409Conflict);
        if (await store.GetMainThreadAsync(ct) == threadId)
            return Results.Problem("This is the Main conversation. Make another conversation Main first.",
                statusCode: StatusCodes.Status409Conflict);
        await store.ArchiveSessionAsync(threadId, ct);
        return Results.NoContent();
    }

    /// <summary>One thread's text history: <c>seq</c>, <c>role</c>, <c>text</c>, <c>at</c>, oldest
    /// first. <c>?limit=</c> (1 to 500; 100 when only <c>before</c> is given) takes the newest ones, and
    /// <c>?before=</c> those before a sequence; with neither, the whole history.</summary>
    private static async Task<IResult> HistoryAsync(string threadId, KernelStore store, int? limit, long? before, CancellationToken ct)
    {
        if (await store.GetSessionAsync(threadId, ct) is null)
            return Results.NotFound();

        var messages = limit is null && before is null
            ? await store.GetMessagesAsync(threadId, includeCompacted: true, ct: ct)
            : await store.GetHistoryPageAsync(threadId, Math.Clamp(limit ?? 100, 1, 500), before, ct);
        return Results.Ok(messages
            .Where(m => KernelStore.IsInHistory(m.Message))
            .Select(m => new { seq = m.Sequence, role = m.Message.Role.Value, text = m.Message.Text, at = m.CreatedAt }));
    }

    /// <summary>The stored feed (<c>GET /agui/notifications</c>): the newest <c>?limit=</c> items (1 to
    /// 500, default 200) stored from <c>?from=</c>, which is required, until before <c>?to=</c>, oldest
    /// first, with the fields of a <c>rockbot.notification</c> event.</summary>
    private static async Task<IResult> NotificationsAsync(KernelStore store, DateTimeOffset? from, DateTimeOffset? to, int? limit,
        CancellationToken ct)
    {
        if (from is null)
            return Results.BadRequest(new { error = "?from= is required: a date and time, e.g. 2026-12-31T00:00:00Z." });
        var items = await store.GetNotificationsBetweenAsync(from.Value, to, Math.Clamp(limit ?? 200, 1, 500), ct);
        return Results.Ok(items.Select(n => new { id = n.Id, sessionId = n.SessionId, runId = n.RunId, kind = n.Kind, text = n.Text, at = n.CreatedAt }));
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
                        Name = "rockbot.stopped",
                        Value = JsonSerializer.SerializeToElement(new { reason = e.StopReason }),
                    };
                }
                yield return new RunFinishedEvent { ThreadId = e.SessionId, RunId = e.RunId };
                break;
            case RunFailed e:
                yield return new RunErrorEvent { Code = "run_failed", Message = e.Message };
                break;
            case ModelFallback e:
                yield return new CustomEvent
                {
                    Name = "rockbot.model_fallback",
                    Value = JsonSerializer.SerializeToElement(new { from = e.From, to = e.To, reason = e.Reason }),
                };
                break;
        }
    }

    private static string? ModelAlias(JsonElement? forwardedProps) =>
        forwardedProps is { ValueKind: JsonValueKind.Object } props
        && props.TryGetProperty(ModelProperty, out var model)
        && model.ValueKind == JsonValueKind.String
            ? model.GetString()
            : null;

    /// <summary>
    /// The attachment paths a run carries in <c>forwardedProps</c>, or the reason they are refused.
    /// Each path must name a file under <c>inbox/uploads/</c>; whether the file exists is not checked.
    /// </summary>
    private static (List<string> Attachments, string? Error) ReadAttachments(JsonElement? forwardedProps)
    {
        if (forwardedProps is not { ValueKind: JsonValueKind.Object } props
            || !props.TryGetProperty(AttachmentsProperty, out var value))
            return ([], null);

        if (value.ValueKind != JsonValueKind.Array)
            return ([], $"The '{AttachmentsProperty}' property must be an array of paths.");
        if (value.GetArrayLength() > MaxAttachments)
            return ([], $"A run carries at most {MaxAttachments} attachments.");

        var paths = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                return ([], $"Each '{AttachmentsProperty}' entry must be a path.");
            var path = item.GetString()!.Replace('\\', '/');
            if (!IsUploadPath(path))
                return ([], $"'{path}' is not a path under inbox/uploads/.");
            paths.Add(path);
        }
        return (paths, null);
    }

    /// <summary>A file carried inside a message.</summary>
    private sealed record InlineFile(string Name, byte[] Content);

    /// <summary>
    /// A message's text, a line for each text part, and the files it carries inline; or the reason it
    /// is refused. Nothing is dropped silently (#1020): a part the Host has no bytes for, such as a
    /// URL, which it doesn't fetch, refuses the message.
    /// </summary>
    private static (string Text, IReadOnlyList<InlineFile> Files, string? Error) ReadContent(AGUIContent content)
    {
        var texts = new List<string>();
        var files = new List<InlineFile>();
        foreach (var part in content)
        {
            if (part is AGUITextInputContent text)
            {
                texts.Add(text.Text);
                continue;
            }
            if (part is not AGUIMediaInputContent { Source: AGUIInputContentDataSource source } media)
            {
                var kind = (part as AGUIMediaInputContent)?.Source?.Type;
                return ("", [], $"The message's '{part.Type}' part {(kind is null ? "has no source" : $"has a '{kind}' source")}; " +
                    $"only a 'data' source (base64) is taken. {UploadHint}");
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(source.Value ?? "");
            }
            catch (FormatException)
            {
                return ("", [], $"The message's '{part.Type}' part is not valid base64.");
            }
            if (bytes.Length == 0)
                return ("", [], $"The message's '{part.Type}' part is empty.");
            files.Add(new InlineFile(FileName(media) ?? part.Type + FileMedia.Extension(source.MimeType), bytes));
        }
        return (string.Join("\n", texts), files, null);
    }

    /// <summary>The name in a part's <c>metadata.filename</c>, where AG-UI's .NET client puts it; null when it has none.</summary>
    private static string? FileName(AGUIMediaInputContent media) =>
        media.Metadata is { ValueKind: JsonValueKind.Object } metadata
        && metadata.TryGetProperty("filename", out var name)
        && name.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(name.GetString())
            ? name.GetString()
            : null;

    /// <summary>True for an upload path: not rooted, under <c>inbox/uploads/</c>, with no <c>.</c>, <c>..</c> or empty segment.</summary>
    private static bool IsUploadPath(string path) =>
        path.StartsWith("inbox/uploads/", StringComparison.Ordinal)
        && path.Split('/').All(segment => segment.Length > 0 && segment != "." && segment != "..");

    private static async Task RefuseAsync(HttpContext context, string message, int status = StatusCodes.Status400BadRequest)
    {
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new { error = message }, context.RequestAborted);
    }
}
