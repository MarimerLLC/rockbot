using System.ComponentModel;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AGUI.Abstractions;
using Spectre.Console;
using Spectre.Console.Cli;

var app = new CommandApp<ChatCommand>();
app.Configure(c =>
{
    c.SetApplicationName("minirockbot");
    c.AddCommand<ListenCommand>("listen").WithDescription("Print notifications: schedule replies and other output no chat asked for.");
});
return await app.RunAsync(args);

/// <summary>Chat with a Mini-RockBot host over AG-UI: a REPL, or one prompt with <c>-p</c>.</summary>
internal sealed class ChatCommand : AsyncCommand<ChatCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandOption("-p|--prompt <TEXT>"), Description("Send one message, print the reply and exit.")]
        public string? Prompt { get; init; }

        [CommandOption("--url <URL>"), Description("Host URL. Default: MINIROCKBOT_URL or http://127.0.0.1:5295.")]
        public string? Url { get; init; }

        [CommandOption("--token <TOKEN>"), Description("Access token. Default: MINIROCKBOT_TOKEN.")]
        public string? Token { get; init; }

        [CommandOption("--thread <ID>"), Description("Thread (session) id. Default: cli.")]
        public string Thread { get; init; } = "cli";

        [CommandOption("--model <ALIAS>"), Description("Model alias for a new thread.")]
        public string? Model { get; init; }

        [CommandOption("--output <FORMAT>"), Description("text (default) or jsonl (one AG-UI event per line).")]
        public string Output { get; init; } = "text";
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        var url = settings.Url ?? Environment.GetEnvironmentVariable("MINIROCKBOT_URL") ?? "http://127.0.0.1:5295";
        var token = settings.Token ?? Environment.GetEnvironmentVariable("MINIROCKBOT_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            AnsiConsole.MarkupLine("[red]No access token: pass --token or set MINIROCKBOT_TOKEN.[/]");
            return 2;
        }

        using var http = new HttpClient { BaseAddress = new Uri(url), Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var jsonl = settings.Output.Equals("jsonl", StringComparison.OrdinalIgnoreCase);

        if (settings.Prompt is not null)
            return await RunAsync(http, settings, settings.Prompt, jsonl) ? 0 : 1;

        AnsiConsole.MarkupLine($"[grey]Thread [bold]{Markup.Escape(settings.Thread)}[/] at {Markup.Escape(url)}. /exit to quit.[/]");
        while (true)
        {
            Console.Write("> ");
            var line = Console.ReadLine();
            if (line is null || line.Trim() == "/exit")
                return 0;
            if (string.IsNullOrWhiteSpace(line))
                continue;
            await RunAsync(http, settings, line, jsonl);
        }
    }

    /// <summary>Runs one turn and renders its events. True when the run finished without an error.</summary>
    private static async Task<bool> RunAsync(HttpClient http, Settings settings, string text, bool jsonl)
    {
        var body = new JsonObject
        {
            ["threadId"] = settings.Thread,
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
            ["forwardedProps"] = settings.Model is null ? new JsonObject() : new JsonObject { ["model"] = settings.Model },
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
            case CustomEvent { Name: "minirockbot.stopped" } stopped:
                AnsiConsole.MarkupLine($"[yellow]Stopped: {Markup.Escape(stopped.Value.ToString() ?? "")}[/]");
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
    public sealed class Settings : CommandSettings
    {
        [CommandOption("--url <URL>"), Description("Host URL. Default: MINIROCKBOT_URL or http://127.0.0.1:5295.")]
        public string? Url { get; init; }

        [CommandOption("--token <TOKEN>"), Description("Access token. Default: MINIROCKBOT_TOKEN.")]
        public string? Token { get; init; }

        [CommandOption("--after <ID>"), Description("Replay notifications after this id first (0 for all).")]
        public long? After { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        var url = settings.Url ?? Environment.GetEnvironmentVariable("MINIROCKBOT_URL") ?? "http://127.0.0.1:5295";
        var token = settings.Token ?? Environment.GetEnvironmentVariable("MINIROCKBOT_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            AnsiConsole.MarkupLine("[red]No access token: pass --token or set MINIROCKBOT_TOKEN.[/]");
            return 2;
        }

        using var http = new HttpClient { BaseAddress = new Uri(url), Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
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