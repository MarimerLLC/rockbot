using System.ComponentModel;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Spectre.Console;
using Spectre.Console.Cli;

/// <summary>Lists the schedules: when each fires, its state, and what it does.</summary>
internal sealed class SchedulesCommand : AsyncCommand<SchedulesCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandOption("--all"), Description("Show ended and cancelled schedules too.")]
        public bool All { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        return await ApprovalCalls.RunAsync(async () =>
        {
            var schedules = await http.GetFromJsonAsync<JsonArray>(settings.All ? "/schedules?all=true" : "/schedules") ?? [];
            if (schedules.Count == 0)
            {
                AnsiConsole.MarkupLine("There are no schedules.");
                return 0;
            }
            foreach (var s in schedules.OfType<JsonObject>())
            {
                var zone = (string)s["timeZone"]!;
                var info = zone.Equals("local", StringComparison.OrdinalIgnoreCase) ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(zone);
                var next = s["nextFire"] is { } n ? DateTimeOffset.Parse((string)n!) : (DateTimeOffset?)null;
                var when = s["cron"] is null ? "once" : $"cron '{s["cron"]}'";
                var state = (bool?)s["enabled"] != true ? "ended or cancelled"
                    : (bool?)s["paused"] == true ? (next is null ? "paused" : $"paused (next would be {Local(next.Value, info)})")
                    : next is null ? "ended" : $"next {Local(next.Value, info)}";
                var model = s["model"] is null ? "" : $", model {s["model"]}";
                var gate = s["gate"] is null ? "" : $", gate `{s["gate"]}`";
                AnsiConsole.MarkupLine(Markup.Escape($"{s["id"]}: {when}, {state}{model}{gate}: {ApprovalCalls.Short((string)s["prompt"]!, 120)}"));
            }
            return 0;
        });
    }

    private static string Local(DateTimeOffset when, TimeZoneInfo zone) =>
        $"{TimeZoneInfo.ConvertTime(when, zone):yyyy-MM-dd HH:mm} ({zone.Id})";
}

/// <summary>Pauses a schedule: it stops firing until resumed.</summary>
internal sealed class SchedulePauseCommand : AsyncCommand<SchedulePauseCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandArgument(0, "<ID>"), Description("The schedule's id.")]
        public string Id { get; init; } = "";
    }

    public override Task<int> ExecuteAsync(CommandContext context, Settings settings) =>
        ScheduleCalls.ActAsync(settings, http => http.PostAsync($"/schedules/{Uri.EscapeDataString(settings.Id)}/pause", null));
}

/// <summary>Resumes a paused schedule: it fires again, from now.</summary>
internal sealed class ScheduleResumeCommand : AsyncCommand<ScheduleResumeCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandArgument(0, "<ID>"), Description("The schedule's id.")]
        public string Id { get; init; } = "";
    }

    public override Task<int> ExecuteAsync(CommandContext context, Settings settings) =>
        ScheduleCalls.ActAsync(settings, http => http.PostAsync($"/schedules/{Uri.EscapeDataString(settings.Id)}/resume", null));
}

/// <summary>Cancels a schedule: it never fires again.</summary>
internal sealed class ScheduleCancelCommand : AsyncCommand<ScheduleCancelCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandArgument(0, "<ID>"), Description("The schedule's id.")]
        public string Id { get; init; } = "";
    }

    public override Task<int> ExecuteAsync(CommandContext context, Settings settings) =>
        ScheduleCalls.ActAsync(settings, http => http.PostAsync($"/schedules/{Uri.EscapeDataString(settings.Id)}/cancel", null));
}

/// <summary>Changes a schedule in place: what it does, when it fires, its zone, its model or its gate.</summary>
internal sealed class ScheduleUpdateCommand : AsyncCommand<ScheduleUpdateCommand.Settings>
{
    public sealed class Settings : HostSettings
    {
        [CommandArgument(0, "<ID>"), Description("The schedule's id.")]
        public string Id { get; init; } = "";

        [CommandOption("--prompt <TEXT>"), Description("What it does each time it fires.")]
        public string? Prompt { get; init; }

        [CommandOption("--cron <EXPR>"), Description("A 5-field cron expression, for a repeating schedule.")]
        public string? Cron { get; init; }

        [CommandOption("--at <WHEN>"), Description("A date and time to fire once, e.g. 2026-12-24T09:00.")]
        public string? At { get; init; }

        [CommandOption("--time-zone <ZONE>"), Description("IANA time zone, or local to follow the user.")]
        public string? TimeZone { get; init; }

        [CommandOption("--model <ALIAS>"), Description("The model alias its fires run on.")]
        public string? Model { get; init; }

        [CommandOption("--gate <CMD>"), Description("A shell command run in the workspace before each fire.")]
        public string? Gate { get; init; }

        [CommandOption("--max-skips <N>"), Description("With a gate, how many fires in a row it may skip before one runs anyway.")]
        public int? MaxSkips { get; init; }
    }

    public override Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        var body = new JsonObject();
        if (settings.Prompt is not null) body["prompt"] = settings.Prompt;
        if (settings.Cron is not null) body["cron"] = settings.Cron;
        if (settings.At is not null) body["at"] = settings.At;
        if (settings.TimeZone is not null) body["timeZone"] = settings.TimeZone;
        if (settings.Model is not null) body["model"] = settings.Model;
        if (settings.Gate is not null) body["gate"] = settings.Gate;
        if (settings.MaxSkips is { } max) body["maxSkips"] = max;
        if (body.Count == 0)
        {
            AnsiConsole.MarkupLine("[red]update needs at least one of --prompt, --cron, --at, --time-zone, --model, --gate or --max-skips.[/]");
            return Task.FromResult(2);
        }
        return ScheduleCalls.ActAsync(settings, http => http.PatchAsJsonAsync($"/schedules/{Uri.EscapeDataString(settings.Id)}", body));
    }
}

/// <summary>One schedule call against the Host: prints its message, or its error in red.</summary>
internal static class ScheduleCalls
{
    public static async Task<int> ActAsync(HostSettings settings, Func<HttpClient, Task<HttpResponseMessage>> act)
    {
        using var http = settings.CreateClient();
        if (http is null)
            return 2;
        try
        {
            using var response = await act(http);
            var body = await response.Content.ReadAsStringAsync();
            JsonObject? json = null;
            try { json = JsonNode.Parse(body) as JsonObject; } catch (JsonException) { }
            if (response.IsSuccessStatusCode)
            {
                AnsiConsole.MarkupLine(Markup.Escape((string?)json?["message"] ?? $"HTTP {(int)response.StatusCode}"));
                return 0;
            }
            AnsiConsole.MarkupLine($"[red]{Markup.Escape((string?)json?["error"] ?? $"HTTP {(int)response.StatusCode}: {body}")}[/]");
            return 1;
        }
        catch (HttpRequestException ex)
        {
            AnsiConsole.MarkupLine($"[red]Cannot reach the host: {Markup.Escape(ex.Message)}[/]");
            return 1;
        }
    }
}
