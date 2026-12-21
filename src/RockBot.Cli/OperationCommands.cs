using System.ComponentModel;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Spectre.Console;
using Spectre.Console.Cli;

/// <summary>Lists operations: calls running in the background on MCP servers.</summary>
internal sealed class OperationsCommand : AsyncCommand<OperationsCommand.Settings>
{
    /// <summary>The time, with the date when it isn't today (a question lapses a day later).</summary>
    private static string Deadline(DateTimeOffset at) => at.Date == DateTime.Today ? $"{at:HH:mm}" : $"{at:yyyy-MM-dd HH:mm}";

    public sealed class Settings : HostSettings
    {
        [CommandOption("--all"), Description("Show recent operations that ended too, not only running ones.")]
        public bool All { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        return await ApprovalCalls.RunAsync(async () =>
        {
            var operations = await http.GetFromJsonAsync<JsonArray>(settings.All ? "/operations?all=true&limit=30" : "/operations") ?? [];
            if (operations.Count == 0)
            {
                AnsiConsole.MarkupLine(settings.All ? "No operations yet." : "Nothing is running in the background, and nothing is watched.");
                return 0;
            }
            foreach (var op in operations.OfType<JsonObject>())
            {
                var when = DateTimeOffset.Parse((string)op["created"]!).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                var status = (string?)op["status"] ?? "";
                var detail = status == "running"
                    ? $"started {when}, deadline {Deadline(DateTimeOffset.Parse((string)op["deadline"]!).ToLocalTime())}"
                    : $"started {when}{((string?)op["reason"] is { } reason ? $"; {reason}" : "")}";
                var what = (string?)op["kind"] switch
                {
                    "question" => (string?)op["server"] is { Length: > 0 } server ? $"question from {server}/{op["tool"]}" : "question from the agent",
                    "watch" => $"watch on {op["server"]} {op["tool"]}" +
                        ((string?)op["arguments"]?["Condition"] is { } condition ? $", only when \"{condition}\" ({op["arguments"]?["Skipped"]} changes skipped)" : ""),
                    "a2a" => $"message to agent {op["server"]}",
                    _ => $"{op["server"]}/{op["tool"]}",
                };
                AnsiConsole.MarkupLine($"[bold]{Markup.Escape((string?)op["id"] ?? "")}[/] {Markup.Escape(status)} " +
                    $"{Markup.Escape(what)} [grey]({Markup.Escape($"{detail}; session {op["session"]}")})[/]");
            }
            if (!settings.All)
                AnsiConsole.MarkupLine("[grey]rockbot cancel <ID> stops one (its session is told); rockbot answer <ID> answers a question.[/]");
            return 0;
        });
    }
}

/// <summary>Stops a running operation: the server is asked to cancel it, and its session is told.</summary>
internal sealed class CancelCommand : AsyncCommand<CancelCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandArgument(0, "<ID>"), Description("The operation's id (op-…).")]
        public string Id { get; init; } = "";
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        return await ApprovalCalls.RunAsync(async () =>
        {
            using var response = await http.PostAsync($"/operations/{Uri.EscapeDataString(settings.Id)}/cancel", null);
            if (await ApprovalCalls.DecisionAsync(response) is not { } op)
                return 1;
            AnsiConsole.MarkupLine($"{Markup.Escape(settings.Id)} ({Markup.Escape($"{op["server"]}/{op["tool"]}")}) is {Markup.Escape((string?)op["status"] ?? "")}.");
            return 0;
        });
    }
}
