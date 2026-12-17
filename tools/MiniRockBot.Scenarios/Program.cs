using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MiniRockBot.Scenarios;
using Spectre.Console;
using Spectre.Console.Cli;

var app = new CommandApp<RunCommand>();
app.Configure(c => c.SetApplicationName("minirockbot-scenarios"));
return await app.RunAsync(args);

/// <summary>
/// Runs parity checklist scenarios, each against a fresh host on one model alias, and writes what
/// happened: the replies, the checks, tokens, cost and wall time.
/// </summary>
internal sealed class RunCommand : AsyncCommand<RunCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "[SCENARIOS]"), Description("Scenario files. Default: every scenarios/*.json.")]
        public string[] Scenarios { get; init; } = [];

        [CommandOption("-m|--model <ALIAS>"), Description("Model alias the host uses for new sessions, as configured on the host.")]
        public string Model { get; init; } = "local";

        [CommandOption("--out <DIR>"), Description("Results directory. Default: scenario-results.")]
        public string? Out { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        var root = FindRepositoryRoot();
        var files = settings.Scenarios.Length > 0
            ? settings.Scenarios.Select(Path.GetFullPath).ToArray()
            : Directory.GetFiles(Path.Combine(root, "scenarios"), "*.json").Order().ToArray();

        // Load them all first: a bad file stops the run before any model call is paid for.
        var scenarios = new List<(string File, Scenario Scenario)>();
        foreach (var file in files)
        {
            try
            {
                scenarios.Add((file, await Scenario.LoadAsync(file)));
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(file)}: {Markup.Escape(ex.Message)}[/]");
                return 2;
            }
        }
        if (scenarios.Count == 0)
        {
            AnsiConsole.MarkupLine("[red]No scenarios to run.[/]");
            return 2;
        }

        AnsiConsole.MarkupLine("[grey]Building the images (docker compose build)…[/]");
        try
        {
            await ComposeStack.BuildAsync(root, scenarios.SelectMany(s => s.Scenario.Compose).Distinct());
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return 2;
        }

        var outDir = Path.Combine(Path.GetFullPath(settings.Out ?? Path.Combine(root, "scenario-results")),
            $"{DateTime.Now:yyyyMMdd-HHmmss}-{settings.Model}");
        Directory.CreateDirectory(outDir);
        var results = new List<ScenarioResult>();
        foreach (var (file, scenario) in scenarios)
        {
            AnsiConsole.MarkupLine($"[bold]Item {scenario.Item}: {Markup.Escape(scenario.Name)}[/] on {Markup.Escape(settings.Model)}");
            var dir = Path.Combine(outDir, Path.GetFileNameWithoutExtension(file));
            var result = await RunScenarioAsync(scenario, settings.Model, root, dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "result.json"), JsonSerializer.Serialize(result, Scenario.Json));
            AnsiConsole.MarkupLine(result.Passed ? "  [green]passed[/]" : "  [red]failed[/]");
            results.Add(result);
        }

        var summary = Summarize(settings.Model, results);
        await File.WriteAllTextAsync(Path.Combine(outDir, "summary.md"), summary);
        Console.WriteLine();
        Console.WriteLine(summary);
        AnsiConsole.MarkupLine($"[grey]Results in {Markup.Escape(outDir)}[/]");
        return results.All(r => r.Passed) ? 0 : 1;
    }

    private static async Task<ScenarioResult> RunScenarioAsync(Scenario scenario, string model, string root, string dir)
    {
        var data = Path.Combine(dir, "data");
        var workspace = Path.Combine(data, "workspace");
        Directory.CreateDirectory(workspace);
        foreach (var (path, content) in scenario.Seed)
        {
            var full = Path.Combine(workspace, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content.ReplaceLineEndings("\n"));
        }
        var hostSettings = scenario.Config.ToDictionary(c => c.Key.Replace("{model}", model), c => c.Value.Replace("{model}", model));

        var steps = new List<StepResult>();
        var checks = new List<CheckResult>();
        var clock = Stopwatch.StartNew();
        JsonNode? usageReport = null;
        await using (var host = new ComposeStack(root, data, model, hostSettings, scenario.Compose))
        {
            try
            {
                await host.StartAsync(CancellationToken.None);
                s_started = DateTimeOffset.UtcNow;
                foreach (var step in scenario.Steps)
                {
                    var result = await RunStepAsync(host, step);
                    steps.Add(result);
                    AnsiConsole.MarkupLine($"  {(result.Passed ? "[green]✓[/]" : "[red]✗[/]")} {Markup.Escape(result.Step)} [grey]{result.Seconds:0}s[/]");
                    if (result.TimedOut)
                    {
                        // Its turn may still be running; a later step on the thread would join it.
                        AnsiConsole.MarkupLine("  [red]Stopping the scenario after a timeout.[/]");
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                steps.Add(new StepResult("host", false, Error: ex.Message));
                AnsiConsole.MarkupLine($"  [red]✗ {Markup.Escape(ex.Message)}[/]");
            }
            foreach (var check in scenario.Checks.Where(c => c.File is not null))
                checks.Add(await CheckFileAsync(check, workspace));
            if (scenario.Checks.Any(c => c.UsageReport))
            {
                // What the user sees with `minirockbot usage`, read while the host still runs.
                try
                {
                    usageReport = JsonNode.Parse(await host.Http.GetStringAsync("/usage?days=30&runs=500"));
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException or TaskCanceledException)
                {
                    checks.Add(new CheckResult("usage report", false, ex.Message));
                }
            }
        }
        var wall = clock.Elapsed.TotalSeconds;

        // The host is stopped: the database is read directly.
        var usage = new UsageTotals(0, 0, 0, 0, 0, 0);
        var dbPath = Path.Combine(data, "kernel.db");
        if (File.Exists(dbPath))
        {
            await using var db = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
            await db.OpenAsync();
            foreach (var check in scenario.Checks.Where(c => c.File is null && !c.UsageReport))
                checks.Add(await CheckStoreAsync(check, db));
            usage = await UsageAsync(db);
            if (usageReport is not null)
                checks.Add(await CheckUsageReportAsync(usageReport, usage, db));
        }
        else
        {
            checks.AddRange(scenario.Checks.Where(c => c.File is null && !c.UsageReport).Select(c => new CheckResult("store", false, "no database")));
            if (usageReport is not null)
                checks.Add(new CheckResult("usage report", false, "no database to compare it with"));
        }
        foreach (var check in checks)
            AnsiConsole.MarkupLine($"  {(check.Passed ? "[green]✓[/]" : "[red]✗[/]")} {Markup.Escape(check.Check)}: {Markup.Escape(check.Detail)}");

        return new ScenarioResult(scenario.Item, scenario.Name, scenario.PassesWhen, model,
            steps.All(s => s.Passed) && checks.All(c => c.Passed), Math.Round(wall), usage, steps, checks);
    }

    private static DateTimeOffset s_started = DateTimeOffset.UtcNow;

    /// <summary><c>ZONE:+N</c>: N minutes after the scenario started, rounded down to the minute (UTC).</summary>
    private static DateTimeOffset Target(string spec)
    {
        var minutes = int.Parse(spec[(spec.LastIndexOf(":+", StringComparison.Ordinal) + 2)..], CultureInfo.InvariantCulture);
        var at = s_started.AddMinutes(minutes);
        return new DateTimeOffset(at.Year, at.Month, at.Day, at.Hour, at.Minute, 0, TimeSpan.Zero);
    }

    /// <summary>Replaces <c>{local:ZONE:+N}</c> with that minute's wall-clock time in ZONE.</summary>
    private static string? Expand(string? text) => text is null ? null : Regex.Replace(text, @"\{local:([^:}]+):\+(\d+)\}", m =>
        TimeZoneInfo.ConvertTime(Target($"{m.Groups[1].Value}:+{m.Groups[2].Value}"), TimeZoneInfo.FindSystemTimeZoneById(m.Groups[1].Value))
            .ToString("HH:mm", CultureInfo.InvariantCulture));

    private static async Task<StepResult> RunStepAsync(ComposeStack host, Step step)
    {
        var name = step switch
        {
            { Restart: true } => "restart",
            { WaitNotifications: { } n } => $"wait for {n} {step.NotificationKind ?? "any"} notifications",
            { Call: { } call } => $"rb mcp call {call}",
            { Approve: { } pattern } => $"approve /{pattern}/",
            { Pushed: { } pattern } => $"pushed /{pattern}/",
            { Get: { } path } => $"GET {path}",
            { Fixture: { } path } => $"fixture {path}: {Shorten(step.Text ?? "")}",
            { Answer: { } answer } => $"answer {answer}",
            { Pause: { } seconds } => $"pause {seconds}s",
            { A2A: { } message } => $"[a2a peer] {Shorten(message)}",
            _ => $"[{step.Thread}] {Shorten(step.Say ?? "")}",
        };
        var clock = Stopwatch.StartNew();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(step.TimeoutSeconds));
        try
        {
            if (step.Restart)
            {
                await host.KillAsync();
                await host.StartAsync(timeout.Token);
                return new StepResult(name, true, Seconds: clock.Elapsed.TotalSeconds);
            }
            if (step.WaitNotifications is { } count)
            {
                var notifications = await host.WaitNotificationsAsync(count, step.NotificationKind, step.Expect, timeout.Token);
                var texts = notifications.Select(n => n.Text).ToList();
                var problems = new List<string>();
                if (texts.Count < count)
                    problems.Add($"the stream ended after {texts.Count}");
                // When the Host published each, with a few seconds of slack for clocks that differ a little.
                if (step.NotBefore is not null && notifications.FirstOrDefault(n => n.At < Target(step.NotBefore) - TimeSpan.FromSeconds(5)) is { Text: not null } early)
                    problems.Add($"one arrived at {early.At.ToUniversalTime():HH:mm:ss}Z, before {Target(step.NotBefore):HH:mm}Z");
                if (step.Expect is not null && !Regex.IsMatch(string.Join("\n", texts), step.Expect))
                    problems.Add($"notifications do not match /{step.Expect}/");
                if (step.Reject is not null && texts.FirstOrDefault(t => Regex.IsMatch(t, step.Reject)) is { } rejected)
                    problems.Add($"a notification matches /{step.Reject}/: {Shorten(rejected)}");
                return new StepResult(name, problems.Count == 0, Reply: string.Join("\n---\n", texts),
                    Error: problems.Count == 0 ? null : string.Join("; ", problems), Seconds: clock.Elapsed.TotalSeconds);
            }

            if (step.Call is not null || step.Get is not null)
            {
                // What the user would see by looking: the MCP server's own state, or a Host endpoint.
                string output;
                var problems = new List<string>();
                if (step.Call is not null)
                {
                    var parts = step.Call.Split(' ', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length != 2)
                        throw new InvalidDataException("call is \"server tool\".");
                    var (exit, text) = await host.CallAsync(parts[0], parts[1], timeout.Token);
                    output = text;
                    if (exit != 0)
                        problems.Add($"rb exited {exit}");
                }
                else
                {
                    // What a later run does may not show yet: a GET with expect waits for it.
                    output = await host.Http.GetStringAsync(step.Get, timeout.Token);
                    while (step.Expect is not null && !Regex.IsMatch(output, step.Expect) && clock.Elapsed < TimeSpan.FromSeconds(step.TimeoutSeconds) - TimeSpan.FromSeconds(3))
                    {
                        await Task.Delay(2000, timeout.Token);
                        output = await host.Http.GetStringAsync(step.Get, timeout.Token);
                    }
                }
                if (step.Expect is not null && !Regex.IsMatch(output, step.Expect))
                    problems.Add($"output does not match /{step.Expect}/");
                if (step.Reject is not null && Regex.IsMatch(output, step.Reject))
                    problems.Add($"output matches /{step.Reject}/");
                return new StepResult(name, problems.Count == 0, output,
                    Error: problems.Count == 0 ? null : string.Join("; ", problems), Seconds: clock.Elapsed.TotalSeconds);
            }
            if (step.Pause is { } pause)
            {
                await Task.Delay(TimeSpan.FromSeconds(pause), timeout.Token);
                return new StepResult(name, true, Seconds: clock.Elapsed.TotalSeconds);
            }
            if (step.A2A is not null)
            {
                var output = await host.A2AAsync(step.A2A, timeout.Token);
                var problems = new List<string>();
                if (step.Expect is not null && !Regex.IsMatch(output, step.Expect))
                    problems.Add($"the answer does not match /{step.Expect}/");
                if (step.Reject is not null && Regex.IsMatch(output, step.Reject))
                    problems.Add($"the answer matches /{step.Reject}/");
                return new StepResult(name, problems.Count == 0, output, Error: problems.Count == 0 ? null : string.Join("; ", problems),
                    Seconds: clock.Elapsed.TotalSeconds);
            }
            if (step.Fixture is not null)
            {
                var (exit, output) = await host.FixtureAsync(step.Fixture, step.Text ?? "", timeout.Token);
                return new StepResult(name, exit == 0, output, Error: exit == 0 ? null : $"exit {exit}", Seconds: clock.Elapsed.TotalSeconds);
            }
            if (step.Answer is not null)
            {
                var said = await host.AnswerAsync(step.Answer, timeout.Token);
                var ok = said.Contains(" -> 200 ", StringComparison.Ordinal);
                return new StepResult(name, ok, said, Error: ok ? null : "the answer was refused", Seconds: clock.Elapsed.TotalSeconds);
            }
            if (step.Approve is not null)
            {
                var done = await host.ApproveAsync(step.Approve, timeout.Token);
                var ok = done.Count > 0 && done.All(d => d.Contains(" -> 200 ", StringComparison.Ordinal));
                return new StepResult(name, ok, string.Join("\n", done),
                    Error: ok ? null : done.Count == 0 ? "no waiting call matches" : "an approval failed",
                    Seconds: clock.Elapsed.TotalSeconds);
            }
            if (step.Pushed is not null)
            {
                // ntfy keeps what it received; poll until a push matches or the step times out.
                // A refused poll is not a failure: ntfy may not be listening yet.
                while (true)
                {
                    try
                    {
                        var pushes = await host.PushesAsync(timeout.Token);
                        if (pushes.FirstOrDefault(p => Regex.IsMatch(p, step.Pushed)) is { } match)
                            return new StepResult(name, true, match, Seconds: clock.Elapsed.TotalSeconds);
                    }
                    catch (HttpRequestException)
                    {
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
                }
            }

            var turn = await host.SayAsync(step.Thread, Expand(step.Say) ?? throw new InvalidDataException("A step needs say, restart, waitNotifications, call, approve, pushed or get."), timeout.Token);
            var failures = new List<string>();
            if (turn.Error is not null)
                failures.Add($"error: {turn.Error}");
            if (turn.Stopped is not null)
                failures.Add($"stopped: {turn.Stopped}");
            if (step.Expect is not null && !Regex.IsMatch(turn.Reply, step.Expect))
                failures.Add($"reply does not match /{step.Expect}/");
            if (step.Reject is not null && Regex.IsMatch(turn.Reply, step.Reject))
                failures.Add($"reply matches /{step.Reject}/");
            if (step.ExpectTool is not null && !turn.ToolCalls.Any(c => Regex.IsMatch(c, step.ExpectTool)))
                failures.Add($"no tool call matches /{step.ExpectTool}/");
            return new StepResult(name, failures.Count == 0, turn.Reply, turn.ToolCalls,
                failures.Count == 0 ? null : string.Join("; ", failures), clock.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            return new StepResult(name, false, Error: $"timed out after {step.TimeoutSeconds}s",
                Seconds: clock.Elapsed.TotalSeconds, TimedOut: true);
        }
        catch (HttpRequestException ex) when (step.Say is null)
        {
            // A check that couldn't read what it checks fails as a step; later steps still run.
            return new StepResult(name, false, Error: ex.Message, Seconds: clock.Elapsed.TotalSeconds);
        }
    }

    private static async Task<CheckResult> CheckFileAsync(Check check, string workspace)
    {
        var name = $"file /{check.File}/";
        var matches = Directory.EnumerateFiles(workspace, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(workspace, f).Replace('\\', '/'))
            .Where(f => Regex.IsMatch(f, check.File!))
            .ToList();
        if (matches.Count == 0)
            return new CheckResult(name, false, "no such file");
        foreach (var match in matches)
        {
            if (check.Contains is null || Regex.IsMatch(await File.ReadAllTextAsync(Path.Combine(workspace, match)), check.Contains))
                return new CheckResult(name, true, match);
        }
        return new CheckResult(name, false, $"{string.Join(", ", matches)}: no match for /{check.Contains}/");
    }

    private static async Task<CheckResult> CheckStoreAsync(Check check, SqliteConnection db)
    {
        if (check.Compacted)
        {
            await using var count = db.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM messages WHERE compacted = 1";
            var compacted = Convert.ToInt64(await count.ExecuteScalarAsync());
            return new CheckResult("compacted", compacted > 0, $"{compacted} messages compacted");
        }

        var kind = check.SessionKind ?? throw new InvalidDataException("A check needs file, compacted or sessionKind.");
        var name = $"{kind} sessions";
        var runs = new List<long>();
        await using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                SELECT SUM(u.output_tokens) FROM usage u JOIN sessions s ON s.id = u.session_id
                WHERE s.kind = $kind GROUP BY u.run_id ORDER BY MIN(u.id)
                """;
            cmd.Parameters.AddWithValue("$kind", kind);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                runs.Add(reader.GetInt64(0));
        }
        var detail = $"{runs.Count} runs, output tokens per run: {string.Join(", ", runs)}";
        if (runs.Count < check.MinRuns)
            return new CheckResult(name, false, detail + $" (wanted at least {check.MinRuns} runs)");
        if (check.MaxOutputTokensPerRun is { } max && runs.Any(r => r > max))
            return new CheckResult(name, false, detail + $" (a run used more than {max})");
        if (check.Contains is not null)
        {
            var calls = await ToolCallsAsync(db, kind);
            if (!calls.Any(c => Regex.IsMatch(c, check.Contains)))
                return new CheckResult(name, false, detail + $" (no tool call matches /{check.Contains}/)");
        }
        return new CheckResult(name, true, detail);
    }

    /// <summary>The tool calls in sessions of a kind, as <c>name arguments</c>, from the stored messages.</summary>
    private static async Task<List<string>> ToolCallsAsync(SqliteConnection db, string kind)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT m.json FROM messages m JOIN sessions s ON s.id = m.session_id
            WHERE s.kind = $kind AND m.role = 'assistant'
            """;
        cmd.Parameters.AddWithValue("$kind", kind);
        await using var reader = await cmd.ExecuteReaderAsync();
        var calls = new List<string>();
        while (await reader.ReadAsync())
        {
            foreach (var content in JsonNode.Parse(reader.GetString(0))?["contents"]?.AsArray() ?? [])
            {
                if ((string?)content?["$type"] == "functionCall")
                    calls.Add($"{(string?)content["name"]} {content["arguments"]?.ToJsonString()}");
            }
        }
        return calls;
    }

    /// <summary>
    /// Item 20: what <c>GET /usage</c> reported agrees with the usage table it is read from, and
    /// every run in it has its tokens.
    /// </summary>
    private static async Task<CheckResult> CheckUsageReportAsync(JsonNode report, UsageTotals ledger, SqliteConnection db)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(DISTINCT run_id) FROM usage";
        var ledgerRuns = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        try
        {
            var total = report["periods"]!.AsArray().Last()!["total"]!;
            var runs = report["runs"]!.AsArray();
            long calls = (long)total["calls"]!;
            double cost = (double)total["cost"]!;
            var detail = $"report: {calls} calls, {runs.Count} runs, ${cost:0.0000}; " +
                $"usage table: {ledger.ModelCalls} calls, {ledgerRuns} runs, ${ledger.Cost:0.0000}";
            var agrees = ledger.ModelCalls > 0 && calls == ledger.ModelCalls && runs.Count == ledgerRuns
                && Math.Abs(cost - ledger.Cost) < 0.001
                && runs.All(r => (long)r!["calls"]! > 0 && (long)r["inputTokens"]! > 0);
            return new CheckResult("usage report", agrees, detail);
        }
        catch (Exception ex) when (ex is NullReferenceException or InvalidOperationException or FormatException)
        {
            return new CheckResult("usage report", false, $"unexpected shape: {ex.Message}: {report.ToJsonString()[..Math.Min(300, report.ToJsonString().Length)]}");
        }
    }

    private static async Task<UsageTotals> UsageAsync(SqliteConnection db)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*), TOTAL(input_tokens), TOTAL(cached_input_tokens), TOTAL(cache_write_tokens),
                   TOTAL(output_tokens), TOTAL(cost)
            FROM usage
            """;
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return new UsageTotals(r.GetInt64(0), (long)r.GetDouble(1), (long)r.GetDouble(2), (long)r.GetDouble(3),
            (long)r.GetDouble(4), Math.Round(r.GetDouble(5), 4));
    }

    /// <summary>
    /// A markdown table for the scorecard. Interventions are not in it: a scripted run has none by
    /// construction, and one a person stepped into is recorded by hand.
    /// </summary>
    private static string Summarize(string model, List<ScenarioResult> results)
    {
        var text = new StringBuilder();
        text.AppendLine("| Item | Scenario | Model | Result | Model calls | Input | Cached | Output | Cost (USD) | Wall (s) |");
        text.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
        foreach (var r in results)
        {
            var u = r.Usage;
            text.AppendLine($"| {r.Item} | {r.Name} | {model} | {(r.Passed ? "pass" : "FAIL")} | {u.ModelCalls} | {u.InputTokens:N0} | " +
                $"{u.CachedInputTokens:N0} | {u.OutputTokens:N0} | {u.Cost:0.0000} | {r.WallSeconds:0} |");
        }
        return text.ToString();
    }

    private static string Shorten(string text) =>
        text.Length > 70 ? text[..70].ReplaceLineEndings(" ") + "…" : text.ReplaceLineEndings(" ");

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MiniRockBot.slnx")))
                return dir.FullName;
        }
        throw new InvalidOperationException("Run from inside the mini-rockbot repository.");
    }
}

internal sealed record StepResult(string Step, bool Passed, string? Reply = null, IReadOnlyList<string>? ToolCalls = null,
    string? Error = null, double Seconds = 0, bool TimedOut = false);

internal sealed record CheckResult(string Check, bool Passed, string Detail);

internal sealed record UsageTotals(long ModelCalls, long InputTokens, long CachedInputTokens, long CacheWriteTokens,
    long OutputTokens, double Cost);

internal sealed record ScenarioResult(int Item, string Name, string PassesWhen, string Model, bool Passed, double WallSeconds,
    UsageTotals Usage, List<StepResult> Steps, List<CheckResult> Checks);
