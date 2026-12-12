using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace MiniRockBot.Scenarios;

/// <summary>What one run of a model produced, as the AG-UI stream showed it.</summary>
public sealed record TurnOutput(string Reply, IReadOnlyList<string> ToolCalls, string? Error, string? Stopped);

/// <summary>
/// A Mini-RockBot host started as its own process on a free port, with its own data directory,
/// sandbox container and access token. Its model endpoints and keys come from the host's user
/// secrets or the environment, as when it runs by hand.
/// </summary>
public sealed class HostProcess(string hostDll, string dataDirectory, IReadOnlyDictionary<string, string> environment) : IAsyncDisposable
{
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private readonly string _container = "minirockbot-scenario-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
    private Process? _process;
    private StreamWriter? _log;
    private HttpClient? _http;

    public string LogPath => Path.Combine(dataDirectory, "..", "host.log");

    public HttpClient Http => _http ?? throw new InvalidOperationException("The host is not running.");

    public async Task StartAsync(CancellationToken ct)
    {
        var port = FreePort();
        var start = new ProcessStartInfo("dotnet", [hostDll])
        {
            WorkingDirectory = Path.GetDirectoryName(hostDll)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["Urls"] = $"http://127.0.0.1:{port}";
        start.Environment["Host__AccessToken"] = _token;
        start.Environment["Kernel__DataDirectory"] = dataDirectory;
        start.Environment["Sandbox__ContainerName"] = _container;
        foreach (var (key, value) in environment)
            start.Environment[key] = value;

        var log = _log = new StreamWriter(LogPath, append: true) { AutoFlush = true };
        _process = new Process { StartInfo = start };
        _process.OutputDataReceived += (_, e) => Write(log, e.Data);
        _process.ErrorDataReceived += (_, e) => Write(log, e.Data);
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _token);

        // Ready once it answers a request; it takes requests only after the sandbox has started.
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (true)
        {
            if (_process.HasExited)
                throw new InvalidOperationException($"The host exited with code {_process.ExitCode}; see {LogPath}.");
            try
            {
                using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var response = await _http.GetAsync("/agui/threads/ready-probe/messages", probe.Token);
                // Our host, with our token, knows no such thread. Anything else is not our host.
                if (response.StatusCode == HttpStatusCode.NotFound && !_process.HasExited)
                    return;
                throw new InvalidOperationException(
                    $"Port {port} answered {(int)response.StatusCode} instead of the host; see {LogPath}.");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"The host did not start within 2 minutes; see {LogPath}.");
                await Task.Delay(500, ct);
            }
        }
    }

    /// <summary>Kills the host, as a crash would. Its sandbox container is left for the next start to replace.</summary>
    public async Task KillAsync()
    {
        _http?.Dispose();
        _http = null;
        if (_process is not null)
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
            // Also after an exit of its own: this waits for the output readers to finish.
            await _process.WaitForExitAsync();
        }
        _process?.Dispose();
        _process = null;
        // After the exit, so the output readers have finished writing to it.
        _log?.Dispose();
        _log = null;
    }

    /// <summary>Sends one user message and reads the run's stream to its end.</summary>
    public async Task<TurnOutput> SayAsync(string thread, string text, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["threadId"] = thread,
            ["runId"] = Guid.NewGuid().ToString("N"),
            ["messages"] = new JsonArray(new JsonObject { ["id"] = Guid.NewGuid().ToString("N"), ["role"] = "user", ["content"] = text }),
            ["tools"] = new JsonArray(),
            ["context"] = new JsonArray(),
            ["state"] = new JsonObject(),
            ["forwardedProps"] = new JsonObject(),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/agui")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            return new TurnOutput("", [], $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(ct)}", null);

        var reply = new StringBuilder();
        var calls = new List<(string Id, string Name, StringBuilder Args)>();
        string? error = null, stopped = null;
        var finished = false;
        await foreach (var e in EventsAsync(response, ct))
        {
            switch ((string?)e["type"])
            {
                case "TEXT_MESSAGE_CONTENT":
                    reply.Append((string?)e["delta"]);
                    break;
                case "TEXT_MESSAGE_END":
                    reply.AppendLine();
                    break;
                case "TOOL_CALL_START":
                    calls.Add(((string)e["toolCallId"]!, (string)e["toolCallName"]!, new StringBuilder()));
                    break;
                case "TOOL_CALL_ARGS":
                    calls.Find(c => c.Id == (string?)e["toolCallId"]).Args?.Append((string?)e["delta"]);
                    break;
                case "CUSTOM" when (string?)e["name"] == "minirockbot.stopped":
                    stopped = e["value"]?.ToJsonString();
                    break;
                case "RUN_ERROR":
                    error = (string?)e["message"];
                    break;
                case "RUN_FINISHED":
                    finished = true;
                    break;
            }
        }
        if (!finished && error is null)
            error = "The stream ended before the run finished.";
        return new TurnOutput(reply.ToString().Trim(), calls.Select(c => $"{c.Name} {c.Args}").ToList(), error, stopped);
    }

    /// <summary>
    /// Reads the notification channel from the start until it has carried <paramref name="count"/>
    /// notifications of <paramref name="kind"/> (any kind when null). Fewer come back if the stream ends.
    /// </summary>
    public async Task<List<string>> WaitNotificationsAsync(int count, string? kind, CancellationToken ct)
    {
        var texts = new List<string>();
        using var response = await Http.GetAsync("/agui/notify?after=0", HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await foreach (var e in EventsAsync(response, ct))
        {
            if (kind is not null && (string?)e["value"]?["kind"] != kind)
                continue;
            texts.Add((string?)e["value"]?["text"] ?? "");
            if (texts.Count >= count)
                break;
        }
        return texts;
    }

    private static async IAsyncEnumerable<JsonNode> EventsAsync(HttpResponseMessage response,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("data: ", StringComparison.Ordinal) && JsonNode.Parse(line[6..]) is { } e)
                yield return e;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await KillAsync();
        using var rm = Process.Start(new ProcessStartInfo("docker", ["rm", "-f", _container])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (rm is not null)
            await rm.WaitForExitAsync();
    }

    private static void Write(StreamWriter log, string? line)
    {
        if (line is null)
            return;
        lock (log)
        {
            try { log.WriteLine(line); }
            catch (ObjectDisposedException) { } // A last line after the log closed is dropped.
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
