using System.ComponentModel;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Spectre.Console;
using Spectre.Console.Cli;

/// <summary>Lists the calls waiting for the user's approval, and the rules the bridge proposes.</summary>
internal sealed class ApprovalsCommand : AsyncCommand<ApprovalsCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandOption("--all"), Description("Show recent approvals in every state, not only those waiting.")]
        public bool All { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        return await ApprovalCalls.RunAsync(async () =>
        {
            var approvals = await http.GetFromJsonAsync<JsonArray>(settings.All ? "/approvals?state=all&limit=30" : "/approvals?state=pending") ?? [];
            if (approvals.Count == 0)
            {
                AnsiConsole.MarkupLine(settings.All ? "No approvals yet." : "Nothing is waiting for your approval.");
            }
            else
            {
                // A block per approval, not a table: the arguments are what the user must read, whole.
                foreach (var a in approvals.OfType<JsonObject>())
                {
                    var when = DateTimeOffset.Parse((string)a["created"]!).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                    var from = a["session"] is null ? $"{a["caller"]}" : $"{a["caller"]}, session {a["session"]}";
                    var state = settings.All ? $" [bold]{Markup.Escape((string?)a["state"] ?? "")}[/]" : "";
                    AnsiConsole.MarkupLine($"[bold]{Markup.Escape((string?)a["id"] ?? "")}[/]{state} {Markup.Escape($"{a["server"]}/{a["tool"]}")} " +
                        $"[grey]({Markup.Escape($"{a["effect"]}; {when}; from {from}")})[/]");
                    Console.WriteLine(ApprovalCalls.Short(a["arguments"]?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "{}", 4000));
                    Console.WriteLine();
                }
                if (!settings.All)
                    AnsiConsole.MarkupLine("[grey]minirockbot approve <ID> runs a call once; minirockbot reject <ID> [[--reason TEXT]] drops it.[/]");
            }

            var proposals = await http.GetFromJsonAsync<JsonArray>("/approvals/proposals") ?? [];
            if (proposals.Count > 0)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("Proposed rules. Add one to [bold]Bridge:Autonomy[/] in config/bridge.json to let such calls run without asking:");
                foreach (var p in proposals.OfType<JsonObject>())
                    ApprovalCalls.PrintProposal(p);
            }
            return 0;
        });
    }
}

/// <summary>Approves a waiting call: the bridge runs it once, now, and tells the session.</summary>
internal sealed class ApproveCommand : AsyncCommand<ApproveCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandArgument(0, "<ID>"), Description("The approval's id (apr-…).")]
        public string Id { get; init; } = "";
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        return await ApprovalCalls.RunAsync(async () =>
        {
            using var response = await http.PostAsync($"/approvals/{Uri.EscapeDataString(settings.Id)}/approve", null);
            if (await ApprovalCalls.DecisionAsync(response) is not { } decision)
                return 1;
            var approval = decision["approval"]!;
            AnsiConsole.MarkupLine($"Approved {Markup.Escape(settings.Id)}: {Markup.Escape($"{approval["server"]}/{approval["tool"]}")} ran once.");
            var result = approval["result"];
            if ((bool?)result?["isError"] == true)
                AnsiConsole.MarkupLine($"[yellow]It failed ({Markup.Escape((string?)result!["error"] ?? "")}).[/]");
            foreach (var item in result?["content"]?.AsArray().OfType<JsonObject>() ?? [])
                Console.WriteLine(ApprovalCalls.Short((string?)item["text"] ?? $"[{item["type"]}]", 2000));
            if (decision["proposal"] is JsonObject proposal)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("You keep approving this call. To let it run without asking, add this rule to [bold]Bridge:Autonomy[/] in config/bridge.json:");
                ApprovalCalls.PrintProposal(proposal);
            }
            return 0;
        });
    }
}

/// <summary>Rejects a waiting call: it never runs, and the session is told why.</summary>
internal sealed class RejectCommand : AsyncCommand<RejectCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandArgument(0, "<ID>"), Description("The approval's id (apr-…).")]
        public string Id { get; init; } = "";

        [CommandOption("--reason <TEXT>"), Description("Why, for the agent.")]
        public string? Reason { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        return await ApprovalCalls.RunAsync(async () =>
        {
            using var response = await http.PostAsJsonAsync($"/approvals/{Uri.EscapeDataString(settings.Id)}/reject", new { reason = settings.Reason });
            if (await ApprovalCalls.DecisionAsync(response) is null)
                return 1;
            AnsiConsole.MarkupLine($"Rejected {Markup.Escape(settings.Id)}: it will not run.");
            return 0;
        });
    }
}

internal static class ApprovalCalls
{
    public static async Task<int> RunAsync(Func<Task<int>> action)
    {
        try
        {
            return await action();
        }
        catch (HttpRequestException ex)
        {
            AnsiConsole.MarkupLine($"[red]Cannot reach the host: {Markup.Escape(ex.Message)}[/]");
            return 1;
        }
    }

    /// <summary>The bridge's decision, or null with the reason printed.</summary>
    public static async Task<JsonObject?> DecisionAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        if (response.IsSuccessStatusCode)
            return JsonNode.Parse(body) as JsonObject;
        string? detail = null;
        try { detail = (string?)JsonNode.Parse(body)?["detail"]; } catch (JsonException) { }
        AnsiConsole.MarkupLine($"[red]{Markup.Escape(detail ?? $"HTTP {(int)response.StatusCode}: {body}")}[/]");
        return null;
    }

    public static void PrintProposal(JsonObject proposal)
    {
        AnsiConsole.MarkupLine($"[grey]{Markup.Escape($"{proposal["server"]}/{proposal["tool"]}, approved {proposal["approvals"]} times:")}[/]");
        Console.WriteLine(proposal["rule"]?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    public static string Short(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
