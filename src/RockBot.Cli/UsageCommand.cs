using System.ComponentModel;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Spectre.Console;
using Spectre.Console.Cli;

/// <summary>Tokens and estimated cost, from the Host's usage table: totals, by model, and per run.</summary>
internal sealed class UsageCommand : AsyncCommand<UsageCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandOption("--days <N>"), Description("How far back the models and runs go. Default: 7.")]
        public int Days { get; init; } = 7;

        [CommandOption("--runs <N>"), Description("How many of the newest runs to list. Default: 10.")]
        public int Runs { get; init; } = 10;

        [CommandOption("--session <ID>"), Description("Only this session's runs.")]
        public string? Session { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        return await ApprovalCalls.RunAsync(async () =>
        {
            var query = $"/usage?days={settings.Days}&runs={settings.Runs}" +
                (settings.Session is null ? "" : $"&session={Uri.EscapeDataString(settings.Session)}");
            var report = await http.GetFromJsonAsync<JsonObject>(query);
            if (report is null)
                return 1;

            var periods = new Table().Border(TableBorder.Simple).AddColumns("Period", "Calls", "Input", "Cached", "Output", "Cost (USD)", "Skipped fires");
            foreach (var p in report["periods"]!.AsArray().OfType<JsonObject>())
                periods.AddRow([Markup.Escape((string?)p["name"] ?? ""), .. Totals(p["total"]!), N(p["skippedFires"])]);
            AnsiConsole.Write(periods);

            var models = new Table().Border(TableBorder.Simple)
                .AddColumns($"Model ({settings.Days}d)", "Calls", "Input", "Cached", "Output", "Cost (USD)", "As fallback");
            foreach (var m in report["models"]!.AsArray().OfType<JsonObject>())
            {
                var fallback = (long?)m["fallbackCalls"] is > 0
                    ? $"{N(m["fallbackCalls"])} calls, {((double?)m["fallbackCost"] ?? 0).ToString("0.0000", CultureInfo.InvariantCulture)}"
                    : "";
                models.AddRow([Markup.Escape((string?)m["model"] ?? ""), .. Totals(m), fallback]);
            }
            AnsiConsole.Write(models);

            var runs = report["runs"]!.AsArray().OfType<JsonObject>().ToList();
            if (runs.Count == 0)
            {
                AnsiConsole.MarkupLine("[grey]No runs in that time.[/]");
                return 0;
            }
            var table = new Table().Border(TableBorder.Simple).AddColumns("Run", "Session", "Model", "Ended", "Calls", "Input", "Cached", "Output", "Cost (USD)");
            foreach (var r in runs)
            {
                table.AddRow([
                    Markup.Escape(((string?)r["runId"] ?? "")[..Math.Min(8, ((string?)r["runId"] ?? "").Length)]),
                    Markup.Escape((string?)r["sessionId"] ?? ""),
                    Markup.Escape((string?)r["model"] ?? ""),
                    DateTimeOffset.Parse((string)r["ended"]!).ToLocalTime().ToString("MM-dd HH:mm"),
                    .. Totals(r)]);
            }
            AnsiConsole.Write(table);
            return 0;
        });
    }

    private static string[] Totals(JsonNode n) =>
    [
        N(n["calls"]), N(n["inputTokens"]), N(n["cachedInputTokens"]), N(n["outputTokens"]),
        ((double?)n["cost"] ?? 0).ToString("0.0000", CultureInfo.InvariantCulture),
    ];

    private static string N(JsonNode? n) => ((long?)n ?? 0).ToString("N0", CultureInfo.InvariantCulture);
}
