using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Net.Http.Json;

namespace RockBot.Ui.Services;

/// <summary>Where the Host is and the token that opens it (<c>Host:Url</c>, <c>Host:AccessToken</c>).</summary>
public sealed class HostConnectionOptions
{
    public string Url { get; set; } = "";
    public string AccessToken { get; set; } = "";
}

/// <summary>A thread as the Host lists it.</summary>
public sealed record ThreadInfo(string Id, string Kind, string Model, DateTimeOffset Created, DateTimeOffset LastActivity, bool Running);

/// <summary>The Host's thread list, with the model aliases it offers.</summary>
public sealed record ThreadList(string DefaultModel, IReadOnlyList<string> Models, IReadOnlyList<ThreadInfo> Threads);

/// <summary>One message of a thread's history.</summary>
public sealed record HistoryMessage(long Seq, string Role, string Text, DateTimeOffset At);

/// <summary>
/// One feed notification, as the Host stores it: output no client asked for (a schedule's reply,
/// a finished operation, an event run), with the session it belongs to.
/// </summary>
public sealed record Notification(long Id, string SessionId, string RunId, string Kind, string Text, DateTimeOffset At);

/// <summary>
/// The UI's way to the Host. Every request carries the Host access token, which stays on this
/// server: the browser talks only to the UI.
/// </summary>
public sealed class HostClient(HttpClient http, IHttpClientFactory streamFactory)
{
    public static void Validate(HostConnectionOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Url) || !Uri.TryCreate(options.Url, UriKind.Absolute, out _))
            throw new InvalidOperationException("Host:Url is not set to an absolute URL: the address of RockBot's Host, such as http://host:8080.");
        if (string.IsNullOrWhiteSpace(options.AccessToken))
            throw new InvalidOperationException("Host:AccessToken is not set. Set it with dotnet user-secrets or an environment variable.");
    }

    public static void Configure(HttpClient http, HostConnectionOptions options)
    {
        http.BaseAddress = new Uri(options.Url.TrimEnd('/') + "/");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.AccessToken);
        // Plain calls (lists, history) only; the run and feed streams get a client of their own.
        http.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task<ThreadList> GetThreadsAsync(CancellationToken ct = default) =>
        await http.GetFromJsonAsync<ThreadList>("agui/threads", ct)
        ?? throw new InvalidOperationException("The Host returned no thread list.");

    /// <summary>A thread's history, or an empty list for a thread the Host doesn't know yet.</summary>
    public async Task<IReadOnlyList<HistoryMessage>> GetHistoryAsync(string threadId, CancellationToken ct = default)
    {
        using var response = await http.GetAsync($"agui/threads/{Uri.EscapeDataString(threadId)}/messages", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return [];
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<HistoryMessage>>(ct) ?? [];
    }

    /// <summary>
    /// Sends a message to a thread and yields the AG-UI events of the run that takes it, as JSON
    /// objects (the <c>type</c> property names the event). <paramref name="model"/> is the alias
    /// the thread uses from this message on. Throws <see cref="HostRefusedException"/> when the
    /// Host refuses the message.
    /// </summary>
    public async IAsyncEnumerable<JsonElement> RunAsync(
        string threadId, string text, string? model, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var input = new
        {
            threadId,
            runId = Guid.NewGuid().ToString("N"),
            state = new { },
            tools = Array.Empty<object>(),
            context = Array.Empty<object>(),
            messages = new[] { new { id = Guid.NewGuid().ToString("N"), role = "user", content = text } },
            forwardedProps = model is null ? (object)new { } : new { model },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "agui") { Content = JsonContent.Create(input) };
        request.Headers.Accept.ParseAdd("text/event-stream");
        // A run can wait in the thread's inbox behind another one, and then takes as long as it
        // takes: no client timeout, only the caller's token.
        var streams = streamFactory.CreateClient(StreamClientName);
        using var response = await streams.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new HostRefusedException(await ErrorOfAsync(response, ct));

        await using var body = await response.Content.ReadAsStreamAsync(ct);
        await foreach (var data in ServerSentEvents.ReadDataAsync(body, ct))
        {
            JsonElement e;
            try
            {
                using var document = JsonDocument.Parse(data);
                e = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }
            yield return e;
        }
    }

    /// <summary>
    /// Follows the Host's notification feed (<c>GET /agui/notify</c>): it replays what came after
    /// <paramref name="after"/> (as the plain client's <c>?after=</c> does), then follows live.
    /// Events that aren't a <c>rockbot.notification</c> custom event are skipped. When the stream
    /// opens, <paramref name="onStreamOpen"/> runs once, before the first notification is yielded.
    /// Throws <see cref="HostRefusedException"/> (with the Host's status) when the Host refuses
    /// the request; the feed's loop stops retrying on 401/403 and reconnects after 5 s otherwise.
    /// </summary>
    public async IAsyncEnumerable<Notification> FollowNotificationsAsync(
        long after, [EnumeratorCancellation] CancellationToken ct = default, Action? onStreamOpen = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"agui/notify?after={after}");
        request.Headers.Accept.ParseAdd("text/event-stream");
        // The feed runs as long as the page does: no client timeout, only the caller's token.
        var streams = streamFactory.CreateClient(StreamClientName);
        using var response = await streams.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new HostRefusedException(await ErrorOfAsync(response, ct), response.StatusCode);
        onStreamOpen?.Invoke();

        await using var body = await response.Content.ReadAsStreamAsync(ct);
        await foreach (var data in ServerSentEvents.ReadDataAsync(body, ct))
        {
            JsonElement e;
            try
            {
                using var document = JsonDocument.Parse(data);
                e = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }
            if (Str(e, "type") != "CUSTOM" || Str(e, "name") != "rockbot.notification"
                || !e.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Object)
                continue;
            if (!value.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number
                || !id.TryGetInt64(out var notificationId))
                continue;
            yield return new Notification(
                notificationId,
                Str(value, "sessionId"),
                Str(value, "runId"),
                Str(value, "kind"),
                Str(value, "text"),
                value.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(at.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)
                        ? when : DateTimeOffset.UtcNow);
        }
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "" : v.GetRawText()
            : "";

    /// <summary>
    /// Opens a workspace file's bytes, or returns null when it doesn't exist, the path is refused,
    /// or the Host can't be reached.
    /// </summary>
    public async Task<Stream?> OpenWorkspaceFileAsync(string path, CancellationToken ct = default)
    {
        var streams = streamFactory.CreateClient(StreamClientName);
        HttpResponseMessage? response = null;
        try
        {
            response = await streams.GetAsync($"workspace/download?path={Uri.EscapeDataString(path)}",
                HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                return null;
            }
            return new ResponseStream(await response.Content.ReadAsStreamAsync(ct), response);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            response?.Dispose();
            return null;
        }
    }

    /// <summary>The name of the client for streams and downloads: the same address and token, no timeout.</summary>
    public const string StreamClientName = "host-streams";

    private readonly IHttpClientFactory streamFactory = streamFactory;

    private static async Task<string> ErrorOfAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        try
        {
            if (JsonDocument.Parse(body).RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                return error.GetString()!;
        }
        catch (JsonException)
        {
        }
        return $"The Host answered {(int)response.StatusCode}.";
    }

    /// <summary>A response body that disposes its response with it.</summary>
    private sealed class ResponseStream(Stream inner, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.ReadAsync(buffer, offset, count, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// The Host refused a request; the message is its reason and <see cref="StatusCode"/> its answer.
/// </summary>
public sealed class HostRefusedException(string message, HttpStatusCode statusCode = default) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}

/// <summary>Reads the <c>data:</c> payloads of a server-sent event stream.</summary>
public static class ServerSentEvents
{
    public static async IAsyncEnumerable<string> ReadDataAsync(Stream body, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var reader = new StreamReader(body);
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    yield return data.ToString();
                    data.Clear();
                }
                continue;
            }
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                    data.Append('\n');
                data.Append(line.AsSpan(line.StartsWith("data: ", StringComparison.Ordinal) ? 6 : 5));
            }
        }
        if (data.Length > 0)
            yield return data.ToString();
    }
}
