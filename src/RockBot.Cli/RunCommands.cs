using System.ComponentModel;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Spectre.Console;
using Spectre.Console.Cli;

/// <summary>Lists the background runs: what each is doing and what it was asked to do.</summary>
internal sealed class RunsCommand : AsyncCommand<RunsCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandOption("--all"), Description("Show finished runs too.")]
        public bool All { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        return await ApprovalCalls.RunAsync(async () =>
        {
            var runs = await http.GetFromJsonAsync<JsonArray>(settings.All ? "/runs?all=true&limit=200" : "/runs?limit=200") ?? [];
            if (runs.Count == 0)
            {
                AnsiConsole.MarkupLine(settings.All ? "There are no background runs." : "No background run is running or queued.");
                return 0;
            }
            foreach (var run in runs.OfType<JsonObject>())
            {
                var started = DateTimeOffset.Parse((string)run["created"]!).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                AnsiConsole.MarkupLine($"[bold]{Markup.Escape((string)run["id"]!)}[/] {Markup.Escape((string)run["status"]!)} " +
                    $"[grey]{Markup.Escape($"model {run["model"]}, {run["steps"]} steps, started {started}")}:[/] " +
                    Markup.Escape(ApprovalCalls.Short(((string)run["task"]!).ReplaceLineEndings(" "), 120)));
                if ((string?)run["latest"] is { Length: > 0 } latest)
                    AnsiConsole.MarkupLine($"  [grey]{Markup.Escape(ApprovalCalls.Short(latest.ReplaceLineEndings(" "), 160))}[/]");
            }
            return 0;
        });
    }
}

/// <summary>Sends a background run a message: more instructions, or a follow-up question after it
/// finished. Whoever started it does not matter; its outcome still goes to that session.</summary>
internal sealed class RunSendCommand : AsyncCommand<RunSendCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandArgument(0, "<ID>"), Description("The run's id (run-…).")]
        public string Id { get; init; } = "";

        [CommandArgument(1, "<MESSAGE>"), Description("More instructions, or a follow-up question after it finished.")]
        public string Message { get; init; } = "";
    }

    public override Task<int> ExecuteAsync(CommandContext context, Settings settings) =>
        RunCalls.PostAsync(settings, $"/runs/{Uri.EscapeDataString(settings.Id)}/messages", new { message = settings.Message },
            json => $"{settings.Id}: {Next(json?["state"]?.GetValue<string>())}");

    /// <summary>What the run does with the message, as the Host's answer puts it.</summary>
    private static string Next(string? state) => state switch
    {
        "working" => "it is working, so the message joins its turn at the next model step.",
        "queued" => "it is queued, so it takes the message when it starts.",
        _ => "it runs again on its history with the message.",
    };
}

/// <summary>Stops a background run and every run below it; the session that started it is told.</summary>
internal sealed class RunStopCommand : AsyncCommand<RunStopCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandArgument(0, "<ID>"), Description("The run's id (run-…).")]
        public string Id { get; init; } = "";
    }

    public override Task<int> ExecuteAsync(CommandContext context, Settings settings) =>
        RunCalls.PostAsync(settings, $"/runs/{Uri.EscapeDataString(settings.Id)}/stop", null, json =>
            json?["stopped"]?.GetValue<bool>() == true
                ? $"Stopped {settings.Id}; the session that started it is told."
                : $"{settings.Id} is not running.");
}

/// <summary>One POST about a background run: prints what the Host said, or its error in red.</summary>
internal static class RunCalls
{
    public static async Task<int> PostAsync(HostSettings settings, string uri, object? body, Func<JsonNode?, string> say)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        return await ApprovalCalls.RunAsync(async () =>
        {
            using var response = body is null ? await http.PostAsync(uri, null) : await http.PostAsJsonAsync(uri, body);
            var text = await response.Content.ReadAsStringAsync();
            JsonNode? json = null;
            try { json = JsonNode.Parse(text); } catch (JsonException) { }
            if (!response.IsSuccessStatusCode)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape((string?)json?["error"] ?? $"HTTP {(int)response.StatusCode}: {text}")}[/]");
                return 1;
            }
            AnsiConsole.MarkupLine(Markup.Escape(say(json)));
            return 0;
        });
    }
}
