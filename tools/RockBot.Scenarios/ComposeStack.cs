using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RockBot.Scenarios;

/// <summary>What one run of a model produced, as the AG-UI stream showed it.</summary>
public sealed record TurnOutput(string Reply, IReadOnlyList<string> ToolCalls, string? Error, string? Stopped);

/// <summary>
/// A RockBot stack (Host, sandbox, bridge) started from the repository's compose.yaml as its
/// own Compose project, with fresh tokens, a free port, and the Host's data and the workspace
/// bind-mounted from the scenario's directory so the runner can check them. Model keys reach the
/// bridge the same way as for any Compose run: from .env or the runner's environment.
/// </summary>
public sealed class ComposeStack(string repositoryRoot, string dataDirectory, string model,
    IReadOnlyDictionary<string, string> hostSettings, IReadOnlyList<string>? overlays = null) : IAsyncDisposable
{
    private readonly IReadOnlyList<string> _overlays = overlays ?? [];
    private readonly int _ntfyPort = FreePort();
    private readonly string _project = "mrb-scenario-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
    private readonly string _accessToken = Token();
    private readonly string _bridgeToken = Token();
    private readonly string _sandboxToken = Token();
    private readonly string _bridgeSandboxToken = Token();
    // The bridge's token on the sandbox's file API, for servers that move files (Bridge:Workspace).
    private readonly string _sandboxBridgeToken = Token();
    private readonly int _port = FreePort();
    private readonly int _a2aPort = FreePort();
    private readonly string _a2aKey = Token();
    private HttpClient? _http;
    private global::A2A.AgentTask? _a2aTask;

    /// <summary>Scenario images get their own tag, so a run never replaces the images a real stack uses.</summary>
    private const string ImageTag = "scenario";

    public string LogPath => Path.Combine(dataDirectory, "..", "stack.log");

    private string OverridePath => Path.Combine(dataDirectory, "..", "compose.scenario.yaml");

    private string BridgeConfigPath => Path.GetFullPath(Path.Combine(dataDirectory, "..", "bridge-config"));

    public HttpClient Http => _http ?? throw new InvalidOperationException("The host is not running.");

    /// <summary>Builds the stack's images; the scenarios then start them without building.</summary>
    public static async Task BuildAsync(string repositoryRoot, IEnumerable<string> overlays)
    {
        // The compose file requires the tokens even to build; any value will do.
        var files = overlays.Distinct().SelectMany(o => new[] { "-f", Path.Combine(repositoryRoot, o) }).ToArray();
        var result = await ComposeAsync(repositoryRoot, "mrb-scenario-build",
            files.Length == 0 ? ["build"] : ["-f", Path.Combine(repositoryRoot, "compose.yaml"), .. files, "build"],
            new()
            {
                ["ROCKBOT_ACCESS_TOKEN"] = "x",
                ["ROCKBOT_BRIDGE_HOST_TOKEN"] = "x",
                ["ROCKBOT_SANDBOX_TOKEN"] = "x",
                ["ROCKBOT_BRIDGE_SANDBOX_TOKEN"] = "x",
                ["ROCKBOT_IMAGE_TAG"] = ImageTag,
            },
            CancellationToken.None);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"docker compose build failed:\n{result.Output}");
    }

    /// <summary>Starts the stack (or what of it is stopped) and waits until the Host answers.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        if (!File.Exists(OverridePath))
            await File.WriteAllTextAsync(OverridePath, await OverrideYamlAsync(ct), ct);
        Directory.CreateDirectory(BridgeConfigPath);

        var up = await RunAsync(["up", "-d", "--no-build", "--wait"], ct);
        if (up.ExitCode != 0)
            throw new InvalidOperationException($"docker compose up failed:\n{up.Output}");

        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_port}"), Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);

        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (true)
        {
            try
            {
                using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var response = await _http.GetAsync("/agui/threads/ready-probe/messages", probe.Token);
                // Our host, with our token, knows no such thread. Anything else is not our host.
                if (response.StatusCode == HttpStatusCode.NotFound)
                    return;
                throw new InvalidOperationException($"Port {_port} answered {(int)response.StatusCode} instead of the host.");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"The host did not answer within 2 minutes; see {LogPath}.");
                await Task.Delay(500, ct);
            }
        }
    }

    /// <summary>
    /// The scenario's own settings for the stack: its Host settings (a smaller context window, say)
    /// and, on Linux, the user the Host and the sandbox run as, so they can write the bind-mounted
    /// directories, which belong to whoever runs the scenarios.
    /// </summary>
    private async Task<string> OverrideYamlAsync(CancellationToken ct)
    {
        var user = OperatingSystem.IsLinux()
            ? $"{(await IdAsync("-u", ct))}:{(await IdAsync("-g", ct))}"
            : null;
        var yaml = new StringBuilder("services:\n  host:\n");
        if (user is not null)
            yaml.Append($"    user: \"{user}\"\n");
        yaml.Append("    environment:\n      HOME: /tmp\n");
        foreach (var (key, value) in hostSettings)
            yaml.Append($"      {JsonSerializer.Serialize(key)}: {JsonSerializer.Serialize(value)}\n");
        if (user is not null)
            yaml.Append($"  sandbox:\n    user: \"{user}\"\n    environment:\n      HOME: /tmp\n");
        return yaml.ToString();
    }

    private static async Task<string> IdAsync(string flag, CancellationToken ct)
    {
        using var process = Process.Start(new ProcessStartInfo("id", [flag]) { RedirectStandardOutput = true })
            ?? throw new InvalidOperationException("Could not run id.");
        var output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return output.Trim();
    }

    /// <summary>Kills the Host container, as a crash would; the sandbox and the bridge keep running.</summary>
    public async Task KillAsync()
    {
        _http?.Dispose();
        _http = null;
        await RunAsync(["kill", "host"], CancellationToken.None);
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
                case "CUSTOM" when (string?)e["name"] == "rockbot.stopped":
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
    /// notifications of <paramref name="kind"/> (any kind when null) and, when <paramref name="until"/>
    /// is given, one of them matches it. Returns them with when the Host published each; fewer come
    /// back if the stream ends.
    /// </summary>
    public async Task<List<(string Text, DateTimeOffset At)>> WaitNotificationsAsync(int count, string? kind, string? until, CancellationToken ct)
    {
        var texts = new List<(string, DateTimeOffset)>();
        using var response = await Http.GetAsync("/agui/notify?after=0", HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await foreach (var e in EventsAsync(response, ct))
        {
            if (kind is not null && (string?)e["value"]?["kind"] != kind)
                continue;
            texts.Add(((string?)e["value"]?["text"] ?? "",
                DateTimeOffset.TryParse((string?)e["value"]?["at"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : DateTimeOffset.UtcNow));
            if (texts.Count >= count && (until is null || texts.Any(t => System.Text.RegularExpressions.Regex.IsMatch(t.Item1, until))))
                break;
        }
        return texts;
    }

    /// <summary>A read-only MCP call with <c>rb</c> in the sandbox; returns its exit code and output.</summary>
    public async Task<(int ExitCode, string Output)> CallAsync(string server, string tool, CancellationToken ct) =>
        await RunAsync(["exec", "-T", "sandbox", "rb", "mcp", "call", server, tool], ct);

    /// <summary>Approves, as the user would, each waiting call whose <c>server/tool arguments</c> matches; returns what happened.</summary>
    public async Task<List<string>> ApproveAsync(string pattern, CancellationToken ct)
    {
        // A call made by a later run (an event's) may not be waiting yet.
        while (true)
        {
            var done = await TryApproveAsync(pattern, ct);
            if (done.Count > 0)
                return done;
            await Task.Delay(2000, ct);
        }
    }

    private async Task<List<string>> TryApproveAsync(string pattern, CancellationToken ct)
    {
        var pending = JsonNode.Parse(await Http.GetStringAsync("/approvals?state=pending", ct))!.AsArray();
        var done = new List<string>();
        foreach (var approval in pending.OfType<JsonObject>())
        {
            var call = $"{approval["server"]}/{approval["tool"]} {approval["arguments"]?.ToJsonString()}";
            if (!System.Text.RegularExpressions.Regex.IsMatch(call, pattern))
                continue;
            using var response = await Http.PostAsync($"/approvals/{approval["id"]}/approve", null, ct);
            done.Add($"{call} -> {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(ct)}");
        }
        return done;
    }

    /// <summary>POSTs <paramref name="text"/> to the test MCP server's <c>/fixture/{path}</c>, from a container on its network.</summary>
    public async Task<(int ExitCode, string Output)> FixtureAsync(string path, string text, CancellationToken ct) =>
        await DockerAsync(["run", "--rm", "--network", $"{_project}_mcp-test", "busybox",
            "wget", "-qO-", "--post-data", text, $"http://testmcp:8080/fixture/{path}"], ct);

    /// <summary>
    /// Answers the first question waiting of the answer's sort, once there is one: a server's form
    /// for <c>field=value</c>, the agent's own (<c>ask_user</c>, no server) for <c>text:</c>.
    /// Returns what the Host said.
    /// </summary>
    public async Task<string> AnswerAsync(string answer, CancellationToken ct)
    {
        var text = answer.StartsWith("text:", StringComparison.Ordinal);
        while (true)
        {
            var running = JsonNode.Parse(await Http.GetStringAsync("/operations", ct))!.AsArray().OfType<JsonObject>()
                .FirstOrDefault(o => (string?)o["kind"] == "question" && (string?)o["status"] == "running"
                    && string.IsNullOrEmpty((string?)o["server"]) == text);
            if (running is not null)
            {
                var pairs = text ? [] : answer.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(p => p.Split('=', 2)).ToList();
                if (pairs.Any(p => p.Length != 2))
                    return $"{running["id"]} -> not answered: \"{answer}\" is not field=value pairs or text:…";
                var content = text
                    ? new Dictionary<string, string> { ["answer"] = answer[5..] }
                    : pairs.ToDictionary(p => p[0], p => p[1]);
                using var response = await Http.PostAsJsonAsync($"/operations/{running["id"]}/answer", new { action = "accept", content }, ct);
                return $"{running["id"]} -> {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(ct)}";
            }
            await Task.Delay(2000, ct);
        }
    }

    /// <summary>
    /// Sends <paramref name="message"/> as caller <c>peer</c> over inbound A2A, answering the last task
    /// when it asked for input, and waits until the task ends or asks: its state and text.
    /// </summary>
    public async Task<string> A2AAsync(string message, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Add("X-Api-Key", _a2aKey);
        var client = new global::A2A.A2AClient(new Uri($"http://127.0.0.1:{_a2aPort}/a2a"), http);
        var answering = _a2aTask is { Status.State: global::A2A.TaskState.InputRequired } open ? open : null;
        var sent = await client.SendMessageAsync(new global::A2A.SendMessageRequest
        {
            Message = new global::A2A.Message
            {
                Role = global::A2A.Role.User, MessageId = Guid.NewGuid().ToString("N"), TaskId = answering?.Id,
                ContextId = answering?.ContextId ?? _project, Parts = [global::A2A.Part.FromText(message)],
            },
            // A follow-up waits: the SDK refuses one sent with ReturnImmediately.
            Configuration = answering is null ? new global::A2A.SendMessageConfiguration { ReturnImmediately = true } : null,
        }, ct);
        if (sent.Task is not { } task)
            return "message: " + string.Concat(sent.Message?.Parts.Select(p => p.Text) ?? []);
        while (task.Status.State is global::A2A.TaskState.Submitted or global::A2A.TaskState.Working)
        {
            await Task.Delay(2000, ct);
            task = await client.GetTaskAsync(new global::A2A.GetTaskRequest { Id = task.Id }, ct);
        }
        _a2aTask = task;
        return $"{task.Status.State}: {string.Concat(task.Status.Message?.Parts.Select(p => p.Text) ?? [])}";
    }

    /// <summary>What the scenario's ntfy server has received, as <c>title\nmessage</c> per push.</summary>
    public async Task<List<string>> PushesAsync(CancellationToken ct)
    {
        using var http = new HttpClient();
        var body = await http.GetStringAsync($"http://127.0.0.1:{_ntfyPort}/rockbot/json?poll=1&since=all", ct);
        return [.. body.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line))
            .Where(e => (string?)e?["event"] == "message")
            .Select(e => $"{(string?)e!["title"]}\n{(string?)e["message"]}")];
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
        _http?.Dispose();
        var logs = await RunAsync(["logs", "--no-color", "--timestamps"], CancellationToken.None);
        await File.WriteAllTextAsync(LogPath, logs.Output);
        await RunAsync(["down", "--volumes", "--remove-orphans"], CancellationToken.None);
    }

    private Task<(int ExitCode, string Output)> RunAsync(string[] args, CancellationToken ct) =>
        ComposeAsync(repositoryRoot, _project,
            ["-f", Path.Combine(repositoryRoot, "compose.yaml"), .. _overlays.SelectMany(o => new[] { "-f", Path.Combine(repositoryRoot, o) }),
             "-f", OverridePath, .. args],
            new()
            {
                ["ROCKBOT_ACCESS_TOKEN"] = _accessToken,
                ["ROCKBOT_BRIDGE_HOST_TOKEN"] = _bridgeToken,
                ["ROCKBOT_SANDBOX_TOKEN"] = _sandboxToken,
                ["ROCKBOT_BRIDGE_SANDBOX_TOKEN"] = _bridgeSandboxToken,
                ["ROCKBOT_SANDBOX_BRIDGE_TOKEN"] = _sandboxBridgeToken,
                ["ROCKBOT_PORT"] = _port.ToString(),
                ["ROCKBOT_NTFY_PORT"] = _ntfyPort.ToString(),
                ["ROCKBOT_A2A_PORT"] = _a2aPort.ToString(),
                ["ROCKBOT_A2A_PEER_KEY"] = _a2aKey,
                ["ROCKBOT_MODEL"] = model,
                ["ROCKBOT_IMAGE_TAG"] = ImageTag,
                ["ROCKBOT_HOST_DATA"] = Path.GetFullPath(dataDirectory),
                ["ROCKBOT_WORKSPACE"] = Path.GetFullPath(Path.Combine(dataDirectory, "workspace")),
                // An empty settings directory: a scenario never reaches the user's own MCP servers.
                ["ROCKBOT_BRIDGE_CONFIG"] = BridgeConfigPath,
            }, ct);

    private Task<(int ExitCode, string Output)> DockerAsync(string[] args, CancellationToken ct) =>
        ProcessAsync(repositoryRoot, args, [], ct);

    private static Task<(int ExitCode, string Output)> ComposeAsync(string root, string project, string[] args,
        Dictionary<string, string> environment, CancellationToken ct) =>
        ProcessAsync(root, ["compose", "-p", project, .. args], environment, ct);

    private static async Task<(int ExitCode, string Output)> ProcessAsync(string root, string[] args,
        Dictionary<string, string> environment, CancellationToken ct)
    {
        var start = new ProcessStartInfo("docker")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        foreach (var (key, value) in environment)
            start.Environment[key] = value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start docker.");
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return (process.ExitCode, await output + await error);
    }

    private static string Token() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}