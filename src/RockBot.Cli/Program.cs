using System.ComponentModel;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AGUI.Abstractions;
using Spectre.Console;
using Spectre.Console.Cli;

var app = new CommandApp<ChatCommand>();
app.Configure(c =>
{
    c.SetApplicationName("rockbot");
    c.AddCommand<ListenCommand>("listen").WithDescription("Print notifications: schedule replies and other output no chat asked for.");
    c.AddCommand<SignInCommand>("signin").WithDescription("Sign in to an MCP server that uses OAuth, or list them.");
    c.AddCommand<SignOutCommand>("signout").WithDescription("Delete the bridge's tokens for an MCP server.");
    c.AddCommand<ApprovalsCommand>("approvals").WithDescription("List the calls waiting for your approval, and proposed rules.");
    c.AddCommand<ApproveCommand>("approve").WithDescription("Approve a waiting call: it runs once, now.");
    c.AddCommand<RejectCommand>("reject").WithDescription("Reject a waiting call: it never runs.");
    c.AddCommand<RuleCommand>("rule").WithDescription("Accept or dismiss a proposed rule, or remove one you accepted.");
    c.AddCommand<OperationsCommand>("ops").WithDescription("List calls running in the background, questions waiting for you, and watches.");
    c.AddCommand<CancelCommand>("cancel").WithDescription("Stop a call running in the background or a watch, or decline a question.");
    c.AddCommand<StopCommand>("stop").WithDescription("Stop the run a thread is working on.");
    c.AddCommand<AnswerCommand>("answer").WithDescription("Answer a question an MCP server or the agent asks you.");
    c.AddCommand<UsageCommand>("usage").WithDescription("Tokens and estimated cost: totals, by model, and per run.");
    c.AddCommand<RunsCommand>("runs").WithDescription("List the background runs: what each is doing.");
    c.AddCommand<SchedulesCommand>("schedules").WithDescription("List the schedules: when each fires and what it does.");
    c.AddBranch<HostSettings>("run", branch =>
    {
        branch.AddCommand<RunSendCommand>("send").WithDescription("Send a background run a message: more instructions, or a follow-up question.");
        branch.AddCommand<RunStopCommand>("stop").WithDescription("Stop a background run, and every run below it.");
    });
    c.AddBranch<HostSettings>("schedule", branch =>
    {
        branch.AddCommand<SchedulePauseCommand>("pause").WithDescription("Pause a schedule: it does not fire until resumed.");
        branch.AddCommand<ScheduleResumeCommand>("resume").WithDescription("Resume a paused schedule: it fires again, from now.");
        branch.AddCommand<ScheduleCancelCommand>("cancel").WithDescription("Cancel a schedule: it never fires again.");
        branch.AddCommand<ScheduleUpdateCommand>("update").WithDescription("Change a schedule in place: prompt, time, zone, model or gate.");
    });
});
return await app.RunAsync(args);

/// <summary>Where the Host is, and the token to present.</summary>
internal class HostSettings : CommandSettings
{
    [CommandOption("--url <URL>"), Description("Host URL. Default: ROCKBOT_URL or http://127.0.0.1:5295.")]
    public string? Url { get; init; }

    [CommandOption("--token <TOKEN>"), Description("Access token. Default: ROCKBOT_TOKEN.")]
    public string? Token { get; init; }

    public string HostUrl => Url ?? Environment.GetEnvironmentVariable("ROCKBOT_URL") ?? "http://127.0.0.1:5295";

    /// <summary>A client for the Host, or null (with the reason printed) when there is no token.</summary>
    public HttpClient? CreateClient()
    {
        var token = Token ?? Environment.GetEnvironmentVariable("ROCKBOT_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            AnsiConsole.MarkupLine("[red]No access token: pass --token or set ROCKBOT_TOKEN.[/]");
            return null;
        }
        var http = new HttpClient { BaseAddress = new Uri(HostUrl), Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    /// <summary>
    /// The thread a command uses: the one asked for, else the Host's Main conversation, else <c>cli</c>.
    /// Null, with the reason printed, when the Host can't say: a chat never falls back to a thread the
    /// user didn't mean.
    /// </summary>
    public async Task<string?> ResolveThreadAsync(HttpClient http, string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
            return requested;
        try
        {
            using var response = await http.GetAsync("/agui/threads?limit=1");
            if (!response.IsSuccessStatusCode)
            {
                AnsiConsole.MarkupLine($"[red]{(int)response.StatusCode}: {Markup.Escape(await response.Content.ReadAsStringAsync())}[/]");
                return null;
            }
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())?["main"]?.GetValue<string>() ?? "cli";
        }
        catch (HttpRequestException ex)
        {
            AnsiConsole.MarkupLine($"[red]Cannot reach the host: {Markup.Escape(ex.Message)}[/]");
            return null;
        }
    }
}

/// <summary>Chat with a RockBot host over AG-UI: a REPL, or one prompt with <c>-p</c>.</summary>
internal sealed class ChatCommand : AsyncCommand<ChatCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandOption("-p|--prompt <TEXT>"), Description("Send one message, print the reply and exit.")]
        public string? Prompt { get; init; }

        [CommandOption("--thread <ID>"), Description("Thread (session) id. Default: the Main conversation, else cli.")]
        public string? Thread { get; init; }

        [CommandOption("--model <NAME>"), Description("Model for a new thread, or to switch an existing thread to.")]
        public string? Model { get; init; }

        [CommandOption("--attach <FILE>"), Description("File to upload and attach to the message (repeat for more). With no prompt, goes with the first message you type.")]
        public string[] Attach { get; init; } = [];

        [CommandOption("--output <FORMAT>"), Description("text (default) or jsonl (one AG-UI event per line).")]
        public string Output { get; init; } = "text";
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        var jsonl = settings.Output.Equals("jsonl", StringComparison.OrdinalIgnoreCase);
        if (await settings.ResolveThreadAsync(http, settings.Thread) is not { } thread)
            return 1;

        if (settings.Prompt is not null)
        {
            // The attachments go with this one message.
            var (paths, ok) = await UploadAsync(http, settings.Attach);
            if (!ok)
                return 1;
            return await RunAsync(http, settings, thread, settings.Prompt, paths, jsonl) ? 0 : 1;
        }

        // With no prompt, the attachments go with the first message the user types.
        var pending = settings.Attach;
        AnsiConsole.MarkupLine($"[grey]Thread [bold]{Markup.Escape(thread)}[/] at {Markup.Escape(settings.HostUrl)}. /exit to quit.[/]");
        while (true)
        {
            Console.Write("> ");
            var line = Console.ReadLine();
            if (line is null || line.Trim() == "/exit")
                return 0;
            if (string.IsNullOrWhiteSpace(line))
                continue;
            IReadOnlyList<string> paths = [];
            if (pending.Length > 0)
            {
                // A failed upload sends nothing; the files stay pending for the next message.
                var (uploaded, ok) = await UploadAsync(http, pending);
                if (!ok)
                    continue;
                paths = uploaded;
                pending = [];
            }
            await RunAsync(http, settings, thread, line, paths, jsonl);
        }
    }

    /// <summary>
    /// Uploads the files to the Host in one request and returns the workspace paths they landed at,
    /// printing one <c>attached &lt;path&gt;</c> line each. False (with the reason printed) when a file
    /// is missing or the upload fails; nothing is sent to the chat then.
    /// </summary>
    private static async Task<(IReadOnlyList<string> Paths, bool Ok)> UploadAsync(HttpClient http, string[] files)
    {
        if (files.Length == 0)
            return ([], true);

        foreach (var file in files)
        {
            if (!File.Exists(file))
            {
                AnsiConsole.MarkupLine($"[red]No such file: {Markup.Escape(file)}[/]");
                return ([], false);
            }
        }

        using var content = new MultipartFormDataContent();
        foreach (var file in files)
            content.Add(new StreamContent(File.OpenRead(file)), "file", Path.GetFileName(file));

        try
        {
            using var response = await http.PostAsync("/workspace/uploads", content);
            if (!response.IsSuccessStatusCode)
            {
                AnsiConsole.MarkupLine($"[red]{(int)response.StatusCode}: {Markup.Escape(await response.Content.ReadAsStringAsync())}[/]");
                return ([], false);
            }
            var paths = new List<string>();
            var uploaded = JsonNode.Parse(await response.Content.ReadAsStringAsync())?["files"] as JsonArray;
            foreach (var file in uploaded ?? [])
            {
                var path = file?["path"]?.GetValue<string>();
                if (path is null)
                    continue;
                paths.Add(path);
                AnsiConsole.MarkupLine($"[grey]attached {Markup.Escape(path)}[/]");
            }
            return (paths, true);
        }
        catch (HttpRequestException ex)
        {
            AnsiConsole.MarkupLine($"[red]Cannot reach the host: {Markup.Escape(ex.Message)}[/]");
            return ([], false);
        }
    }

    /// <summary>Runs one turn and renders its events. True when the run finished without an error.</summary>
    private static async Task<bool> RunAsync(HttpClient http, Settings settings, string thread, string text,
        IReadOnlyList<string> attachments, bool jsonl)
    {
        var forwardedProps = new JsonObject();
        if (settings.Model is not null)
            forwardedProps["model"] = settings.Model;
        if (attachments.Count > 0)
            forwardedProps["attachments"] = new JsonArray(attachments.Select(path => (JsonNode)path).ToArray());

        var body = new JsonObject
        {
            ["threadId"] = thread,
            ["runId"] = Guid.NewGuid().ToString("N"),
            ["messages"] = new JsonArray(new JsonObject
            {
                ["id"] = Guid.NewGuid().ToString("N"),
                ["role"] = "user",
                ["content"] = text,
            }),
            ["tools"] = new JsonArray(),
            ["context"] = new JsonArray(),
            ["state"] = new JsonObject(),
            ["forwardedProps"] = forwardedProps,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "/agui")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        var ok = true;
        var finished = false;
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
            {
                AnsiConsole.MarkupLine($"[red]{(int)response.StatusCode}: {Markup.Escape(await response.Content.ReadAsStringAsync())}[/]");
                return false;
            }

            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            while (await reader.ReadLineAsync() is { } line)
            {
                if (!line.StartsWith("data: ", StringComparison.Ordinal))
                    continue;
                var json = line["data: ".Length..];
                var e = JsonSerializer.Deserialize(json, AGUIJsonSerializerContext.Default.BaseEvent);
                finished |= e is RunFinishedEvent;
                if (jsonl)
                {
                    Console.WriteLine(json);
                    ok &= e is not RunErrorEvent;
                }
                else
                {
                    ok &= Render(e);
                }
            }
        }
        catch (HttpRequestException ex)
        {
            AnsiConsole.MarkupLine($"[red]Cannot reach the host: {Markup.Escape(ex.Message)}[/]");
            return false;
        }

        if (!jsonl)
            Console.WriteLine();
        if (!finished && ok)
            AnsiConsole.MarkupLine("[red]The stream ended before the run finished.[/]");
        return ok && finished;
    }

    private static bool Render(BaseEvent? e)
    {
        switch (e)
        {
            case TextMessageContentEvent text:
                Console.Write(text.Delta);
                break;
            case TextMessageEndEvent:
                Console.WriteLine();
                break;
            case ToolCallStartEvent call:
                AnsiConsole.MarkupLine($"[grey]→ {Markup.Escape(call.ToolCallName)}[/]");
                break;
            case ToolCallResultEvent result:
                var content = result.Content.ToString() ?? "";
                var preview = content.Length > 200 ? content[..200] + "…" : content;
                AnsiConsole.MarkupLine($"[grey]  {Markup.Escape(preview.ReplaceLineEndings(" "))}[/]");
                break;
            case CustomEvent { Name: "rockbot.stopped" } stopped:
                AnsiConsole.MarkupLine($"[yellow]Stopped: {Markup.Escape(stopped.Value.ToString() ?? "")}[/]");
                break;
            case CustomEvent { Name: "rockbot.model_fallback" } fallback:
                AnsiConsole.MarkupLine($"[yellow]Model fallback: {Markup.Escape(fallback.Value.ToString() ?? "")}[/]");
                break;
            case RunErrorEvent error:
                AnsiConsole.MarkupLine($"[red]Run failed: {Markup.Escape(error.Message)}[/]");
                return false;
        }
        return true;
    }
}

/// <summary>Prints the host's notifications as they arrive, from <c>GET /agui/notify</c>.</summary>
internal sealed class ListenCommand : AsyncCommand<ListenCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandOption("--after <ID>"), Description("Replay notifications after this id first (0 for all).")]
        public long? After { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        var url = settings.HostUrl;
        var path = settings.After is { } after ? $"/agui/notify?after={after}" : "/agui/notify";
        try
        {
            using var response = await http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
            {
                AnsiConsole.MarkupLine($"[red]{(int)response.StatusCode}: {Markup.Escape(await response.Content.ReadAsStringAsync())}[/]");
                return 1;
            }
            AnsiConsole.MarkupLine($"[grey]Listening at {Markup.Escape(url)}. Ctrl+C to stop.[/]");
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            while (await reader.ReadLineAsync() is { } line)
            {
                if (!line.StartsWith("data: ", StringComparison.Ordinal))
                    continue;
                var value = JsonNode.Parse(line["data: ".Length..])?["value"];
                if (value is null)
                    continue;
                var at = DateTimeOffset.Parse((string)value["at"]!).ToLocalTime();
                AnsiConsole.MarkupLine($"[grey]{at:yyyy-MM-dd HH:mm} {Markup.Escape((string?)value["kind"] ?? "")} {Markup.Escape((string?)value["sessionId"] ?? "")}[/]");
                Console.WriteLine((string?)value["text"]);
                Console.WriteLine();
            }
        }
        catch (HttpRequestException ex)
        {
            AnsiConsole.MarkupLine($"[red]Cannot reach the host: {Markup.Escape(ex.Message)}[/]");
            return 1;
        }
        return 0;
    }
}

/// <summary>
/// Signs the bridge in to an MCP server that uses OAuth: prints the link, opens it in a browser,
/// and waits until the bridge is connected. With no server, lists where each such server stands.
/// </summary>
internal sealed class SignInCommand : AsyncCommand<SignInCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandArgument(0, "[SERVER]"), Description("The MCP server's name. Omit to list the servers that use OAuth.")]
        public string? Server { get; init; }

        [CommandOption("--no-browser"), Description("Print the link without opening it.")]
        public bool NoBrowser { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        try
        {
            if (string.IsNullOrWhiteSpace(settings.Server))
            {
                foreach (var s in await ListAsync(http))
                    AnsiConsole.MarkupLine($"{Markup.Escape((string?)s["name"] ?? "")}: {Markup.Escape((string?)s["state"] ?? "")}" +
                        $"{((bool?)s["connected"] == true ? ", connected" : "")}" +
                        $"{(s["message"] is { } m ? $" [grey]({Markup.Escape((string?)m ?? "")})[/]" : "")}");
                return 0;
            }

            using var response = await http.PostAsync($"/mcp/signin/{Uri.EscapeDataString(settings.Server)}", null);
            var start = await response.Content.ReadFromJsonAsync<JsonObject>();
            if (!response.IsSuccessStatusCode || start is null || start["error"] is not null)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape((string?)start?["error"] ?? (string?)start?["detail"] ?? $"HTTP {(int)response.StatusCode}")}[/]");
                return 1;
            }
            if ((string?)start["authorizationUrl"] is not { } link)
            {
                AnsiConsole.MarkupLine("The server let the bridge in without a sign-in.");
                return 0;
            }

            AnsiConsole.MarkupLine("Open this link to sign in, in a browser on this computer:");
            Console.WriteLine(link);
            if (!settings.NoBrowser)
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link) { UseShellExecute = true }); }
                catch { /* The link is printed. */ }
            }

            AnsiConsole.MarkupLine("[grey]Waiting for the sign-in to finish...[/]");
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
                var server = (await ListAsync(http)).FirstOrDefault(s =>
                    string.Equals((string?)s["name"], settings.Server, StringComparison.OrdinalIgnoreCase));
                if (server is null || (string?)server["state"] == "pending")
                    continue;
                if ((string?)server["state"] == "signed-in" && (bool?)server["connected"] == true)
                {
                    AnsiConsole.MarkupLine($"[green]Signed in to {Markup.Escape(settings.Server)}.[/]");
                    return 0;
                }
                AnsiConsole.MarkupLine($"[red]{Markup.Escape((string?)server["message"] ?? $"The sign-in ended: {(string?)server["state"]}.")}[/]");
                return 1;
            }
        }
        catch (HttpRequestException ex)
        {
            AnsiConsole.MarkupLine($"[red]Cannot reach the host: {Markup.Escape(ex.Message)}[/]");
            return 1;
        }
    }

    private static async Task<List<JsonObject>> ListAsync(HttpClient http) =>
        [.. (await http.GetFromJsonAsync<JsonArray>("/mcp/signin"))?.OfType<JsonObject>() ?? []];
}

/// <summary>Deletes the bridge's tokens for an MCP server and disconnects it.</summary>
internal sealed class SignOutCommand : AsyncCommand<SignOutCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandArgument(0, "<SERVER>"), Description("The MCP server's name.")]
        public string Server { get; init; } = "";
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        try
        {
            using var response = await http.PostAsync($"/mcp/signout/{Uri.EscapeDataString(settings.Server)}", null);
            if (response.IsSuccessStatusCode)
            {
                AnsiConsole.MarkupLine($"Signed out of {Markup.Escape(settings.Server)}: the bridge's tokens are deleted.");
                return 0;
            }
            var body = await response.Content.ReadAsStringAsync();
            AnsiConsole.MarkupLine($"[red]{(int)response.StatusCode}: {Markup.Escape(body)}[/]");
            return 1;
        }
        catch (HttpRequestException ex)
        {
            AnsiConsole.MarkupLine($"[red]Cannot reach the host: {Markup.Escape(ex.Message)}[/]");
            return 1;
        }
    }
}
