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
                    AnsiConsole.MarkupLine("[grey]rockbot approve <ID> runs a call once; rockbot reject <ID> [[--reason TEXT]] drops it.[/]");
            }

            var proposals = await http.GetFromJsonAsync<JsonArray>("/approvals/proposals") ?? [];
            if (proposals.Count > 0)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("Proposed rules. [bold]rockbot rule accept <KEY>[/] lets such calls run without asking; [bold]rockbot rule dismiss <KEY>[/] drops one:");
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

        [CommandOption("--repeat <MINUTES>"), Description("Also let this session make the same tool's calls without asking for this long (up to 240).")]
        public double? Repeat { get; init; }

        [CommandOption("--set <NAME=VALUE>"), Description("Change an argument before approving (repeatable). VALUE is JSON if it parses (42, true, null removes it, \"text\"), otherwise text.")]
        public string[] Set { get; init; } = [];

        [CommandOption("--args <FILE>"), Description("Change arguments from a JSON object in FILE (- for stdin): the keys in it replace the call's, null removes one.")]
        public string? Args { get; init; }
    }

    /// <summary>The arguments to change, or null for none; throws on bad input.</summary>
    internal static JsonObject? Changes(Settings settings)
    {
        JsonObject? changes = null;
        if (settings.Args is { } file)
        {
            var text = file == "-" ? Console.In.ReadToEnd() : File.ReadAllText(file);
            changes = JsonNode.Parse(text) as JsonObject ?? throw new InvalidOperationException("--args must hold a JSON object.");
        }
        foreach (var pair in settings.Set)
        {
            var at = pair.IndexOf('=');
            if (at <= 0)
                throw new InvalidOperationException($"--set takes NAME=VALUE, not '{pair}'.");
            JsonNode? value;
            try
            {
                value = JsonNode.Parse(pair[(at + 1)..]);
            }
            catch (JsonException)
            {
                value = JsonValue.Create(pair[(at + 1)..]);
            }
            (changes ??= [])[pair[..at]] = value;
        }
        return changes;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        JsonObject? changes;
        try
        {
            changes = Changes(settings);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or IOException)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return 2;
        }
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        return await ApprovalCalls.RunAsync(async () =>
        {
            using var response = await http.PostAsJsonAsync($"/approvals/{Uri.EscapeDataString(settings.Id)}/approve", new { repeatMinutes = settings.Repeat, arguments = changes });
            if (await ApprovalCalls.DecisionAsync(response) is not { } decision)
                return 1;
            var approval = decision["approval"]!;
            AnsiConsole.MarkupLine($"Approved {Markup.Escape(settings.Id)}: {Markup.Escape($"{approval["server"]}/{approval["tool"]}")} ran once" +
                (approval["originalArguments"] is JsonObject ? ", with your changed arguments." : "."));
            var result = approval["result"];
            if ((bool?)result?["isError"] == true)
                AnsiConsole.MarkupLine($"[yellow]It failed ({Markup.Escape((string?)result!["error"] ?? "")}).[/]");
            foreach (var item in result?["content"]?.AsArray().OfType<JsonObject>() ?? [])
                Console.WriteLine(ApprovalCalls.Short((string?)item["text"] ?? $"[{item["type"]}]", 2000));
            if (decision["grant"] is JsonObject grant)
            {
                var also = decision["alsoApproved"]?.AsArray().Count ?? 0;
                AnsiConsole.MarkupLine(Markup.Escape($"Until {DateTimeOffset.Parse((string)grant["expires"]!).ToLocalTime():HH:mm}, session {grant["session"]} " +
                    $"makes such calls without asking ({grant["id"]}; rockbot rule remove {grant["id"]} ends it).") +
                    (also > 0 ? Markup.Escape($" {also} more waiting call(s) of it ran too.") : ""));
            }
            if (decision["proposal"] is JsonObject proposal)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("You keep approving this call. To let it run without asking: [bold]rockbot rule accept <KEY>[/]");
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

/// <summary>The user decides a rule: accept or dismiss a proposal, or remove a rule they accepted.</summary>
internal sealed class RuleCommand : AsyncCommand<RuleCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandArgument(0, "<ACTION>"), Description("accept, dismiss or remove.")]
        public string Action { get; init; } = "";

        [CommandArgument(1, "<KEY>"), Description("The proposal's key (from rockbot approvals), or the accepted rule's id.")]
        public string Key { get; init; } = "";
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        if (settings.Action is not ("accept" or "dismiss" or "remove"))
        {
            AnsiConsole.MarkupLine("[red]The action is accept, dismiss or remove.[/]");
            return 2;
        }
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        return await ApprovalCalls.RunAsync(async () =>
        {
            var key = Uri.EscapeDataString(settings.Key);
            using var response = settings.Action == "remove"
                ? await http.DeleteAsync($"/approvals/rules/{key}")
                : await http.PostAsJsonAsync($"/approvals/proposals/{key}/{settings.Action}", new { });
            if (await ApprovalCalls.DecisionAsync(response) is null)
                return 1;
            AnsiConsole.MarkupLine(settings.Action switch
            {
                "accept" => "Accepted: such calls now run without asking.",
                "dismiss" => "Dismissed: it won't be proposed again.",
                _ => "Removed: such calls ask again. A removed rule is not proposed again; add it to Bridge:Autonomy to bring it back.",
            });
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
        AnsiConsole.MarkupLine($"[grey]{Markup.Escape($"{proposal["key"]}: {proposal["server"]}/{proposal["tool"]}, approved {proposal["approvals"]} times:")}[/]");
        Console.WriteLine(proposal["rule"]?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    public static string Short(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
