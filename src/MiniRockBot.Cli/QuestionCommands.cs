using System.ComponentModel;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Spectre.Console;
using Spectre.Console.Cli;

/// <summary>
/// Answers a question that waits for the user: an MCP server's, asked during a call, or the
/// agent's own. Only the user answers; the bridge checks the answer against what was asked.
/// </summary>
internal sealed class AnswerCommand : AsyncCommand<AnswerCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandArgument(0, "<ID>"), Description("The question's id (op-…), from `minirockbot ops` or the push.")]
        public string Id { get; init; } = "";

        [CommandOption("--decline"), Description("Don't answer: the asker is told you declined.")]
        public bool Decline { get; init; }

        [CommandOption("--set <FIELD=VALUE>"), Description("A field's value, without prompting; repeat for each field.")]
        public string[] Set { get; init; } = [];

        [CommandOption("--text <TEXT>"), Description("The answer to the agent's own question, without prompting.")]
        public string? Text { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        return await ApprovalCalls.RunAsync(async () =>
        {
            using var found = await http.GetAsync($"/operations/{Uri.EscapeDataString(settings.Id)}");
            if (await ApprovalCalls.DecisionAsync(found) is not { } question)
                return 1;
            if ((string?)question["kind"] != "question")
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(settings.Id)} is not a question.[/]");
                return 1;
            }
            if ((string?)question["status"] != "running")
            {
                AnsiConsole.MarkupLine($"{Markup.Escape(settings.Id)} is not waiting any more ({Markup.Escape($"{question["status"]}: {question["reason"]}")}).");
                return 1;
            }

            var form = question["arguments"] as JsonObject ?? [];
            var server = (string?)question["server"] ?? "";
            AnsiConsole.MarkupLine(server.Length == 0
                ? "[bold]The agent asks:[/]"
                : $"[bold]{Markup.Escape($"{server}/{question["tool"]}")} asks[/] [grey](what follows is the server's text)[/]:");
            AnsiConsole.WriteLine((string?)form["message"] ?? "");
            var url = (string?)form["mode"] == "url" ? (string?)form["url"] : null;
            if (url is not null)
                AnsiConsole.MarkupLine($"Open: [link]{Markup.Escape(url)}[/]");

            object body;
            if (settings.Decline)
                body = new { action = "decline" };
            else if (url is not null)
                body = new { action = AnsiConsole.Confirm("Done (yes), or decline (no)?") ? "accept" : "decline" };
            else if (Content(form, settings, server.Length == 0) is { } content)
                body = new { action = "accept", content };
            else
                return 1;

            using var response = await http.PostAsJsonAsync($"/operations/{Uri.EscapeDataString(settings.Id)}/answer", body);
            if (await ApprovalCalls.DecisionAsync(response) is not { } answered)
                return 1;
            AnsiConsole.MarkupLine($"{Markup.Escape(settings.Id)}: {Markup.Escape((string?)answered["reason"] ?? "answered")}.");
            return 0;
        });
    }

    /// <summary>The form's values: from --set and --text, else asked for one by one. Null when a required one is missing.</summary>
    private static Dictionary<string, JsonNode?>? Content(JsonObject form, Settings settings, bool agents)
    {
        var properties = form["requestedSchema"]?["properties"] as JsonObject ?? [];
        var required = (form["requestedSchema"]?["required"] as JsonArray ?? []).Select(r => (string?)r).ToHashSet();
        var given = settings.Set.Select(s => s.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
        if (agents && settings.Text is { } text)
            given["answer"] = text;
        var interactive = AnsiConsole.Profile.Capabilities.Interactive;

        var content = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (name, definition) in properties)
        {
            var field = definition as JsonObject ?? [];
            var isRequired = required.Contains(name);
            try
            {
                if (given.TryGetValue(name, out var raw))
                    content[name] = Parse(field, raw);
                else if (interactive)
                {
                    if (Ask(name, field, isRequired) is { } value)
                        content[name] = value;
                }
                else if (isRequired)
                {
                    AnsiConsole.MarkupLine(agents
                        ? "[red]An answer is required: give it with --text, or --decline.[/]"
                        : $"[red]{Markup.Escape(name)} is required: give it with --set {Markup.Escape(name)}=VALUE.[/]");
                    return null;
                }
            }
            catch (FormatException ex)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(name)}: {Markup.Escape(ex.Message)}[/]");
                return null;
            }
        }
        return content;
    }

    /// <summary>Text typed for a field, as the JSON type the schema asks for.</summary>
    private static JsonNode? Parse(JsonObject field, string raw) => (string?)field["type"] switch
    {
        "integer" => long.Parse(raw, CultureInfo.InvariantCulture),
        "number" => double.Parse(raw, CultureInfo.InvariantCulture),
        "boolean" => bool.Parse(raw),
        "array" => new JsonArray([.. raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(v => JsonValue.Create(v))]),
        _ => raw,
    };

    private static JsonNode? Ask(string name, JsonObject field, bool required)
    {
        var about = (string?)field["description"] ?? (string?)field["title"];
        var label = about is null ? name : $"{name} ({about})";
        var choices = Choices(field);
        if ((string?)field["type"] == "array")
        {
            var picked = AnsiConsole.Prompt(new MultiSelectionPrompt<string>().Title(Markup.Escape(label)).NotRequired().AddChoices(Choices(field["items"] as JsonObject ?? [])));
            return new JsonArray([.. picked.Select(v => JsonValue.Create(v))]);
        }
        if (choices.Count > 0)
            return AnsiConsole.Prompt(new SelectionPrompt<string>().Title(Markup.Escape(label)).AddChoices(choices));
        if ((string?)field["type"] == "boolean")
            return AnsiConsole.Prompt(new TextPrompt<bool>(Markup.Escape(label)).AddChoice(true).AddChoice(false));

        var prompt = new TextPrompt<string>(Markup.Escape(label + (required ? "" : " [optional]")));
        if (!required)
            prompt.AllowEmpty();
        while (true)
        {
            var text = AnsiConsole.Prompt(prompt);
            if (text.Length == 0)
                return null;
            try
            {
                return Parse(field, text);
            }
            catch (FormatException ex)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            }
        }
    }

    /// <summary>A choice field's values: <c>enum</c>, or the <c>const</c> of each <c>oneOf</c>/<c>anyOf</c>.</summary>
    private static List<string> Choices(JsonObject field) =>
        field["enum"] is JsonArray values ? [.. values.Select(v => (string?)v ?? "")]
        : (field["oneOf"] ?? field["anyOf"]) is JsonArray options ? [.. options.Select(o => (string?)o?["const"] ?? "")]
        : [];
}
