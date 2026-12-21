using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>
/// Files, usage and schedules in the UI (UI.5a): HostClient's way to the Host's workspace, usage
/// and schedule endpoints, and the UI's own download endpoint, against a fake Host (the
/// QuestionTests pattern); the pure helpers behind the panels — the wording and behaviour all as
/// the plain client (src/RockBot.Host/ui/app.js at 3d02433, since retired) has them.
/// </summary>
[TestClass]
public sealed class Ui5aHostTests
{
    private const string Token = "ui-ui5a-test-token";

    // The Host answers exactly what it sends: the workspace listing, the usage report and the
    // schedules as camelCase JSON (src/RockBot.Host/WorkspaceEndpoints.cs, UsageEndpoints.cs,
    // ScheduleEndpoints.cs).
    private const string FilesJson = """
        {"path":"docs","entries":[
          {"name":"notes.md","directory":false,"size":2048,"modified":"2026-12-20T15:04:05Z"},
          {"name":"sub","directory":true,"size":null,"modified":null},
          {"name":"tiny.bin","directory":false,"size":512,"modified":null}
        ]}
        """;

    private const string UsageJson = """
        {"since":"2026-12-13T15:04:05Z",
         "periods":[
           {"name":"24h","total":{"model":"*","calls":12,"inputTokens":1000,"cachedInputTokens":200,"outputTokens":500,"cost":0.1234,"fallbackCalls":1,"fallbackCost":0.01},"skippedFires":2},
           {"name":"7d","total":{"model":"*","calls":40,"inputTokens":4000,"cachedInputTokens":800,"outputTokens":2000,"cost":0.5,"fallbackCalls":0,"fallbackCost":0},"skippedFires":5},
           {"name":"30d","total":{"model":"*","calls":90,"inputTokens":9000,"cachedInputTokens":1800,"outputTokens":4500,"cost":1.25,"fallbackCalls":3,"fallbackCost":0.03},"skippedFires":11}
         ],
         "models":[
           {"model":"strong","calls":10,"inputTokens":900,"cachedInputTokens":100,"outputTokens":400,"cost":0.1,"fallbackCalls":0,"fallbackCost":0},
           {"model":"local","calls":2,"inputTokens":100,"cachedInputTokens":100,"outputTokens":100,"cost":0.0234,"fallbackCalls":1,"fallbackCost":0.01}
         ],
         "runs":[
           {"runId":"r1","sessionId":"main","model":"strong","started":"2026-12-20T15:00:00Z","ended":"2026-12-20T15:05:00Z","calls":3,"inputTokens":300,"cachedInputTokens":50,"outputTokens":100,"cost":0.05}
         ]}
        """;

    private const string SchedulesJson = """
        [
          {"id":"s1","sessionId":"schedule-1","cron":"0 9 * * *","nextFire":"2026-12-21T09:00:00Z","timeZone":"local","prompt":"Daily report","model":"strong","enabled":true,"paused":false,"gate":null,"maxSkips":6,"skips":0},
          {"id":"s2","sessionId":"schedule-2","cron":null,"nextFire":null,"timeZone":"Europe/Berlin","prompt":"Once only","model":null,"enabled":true,"paused":true,"gate":"check","maxSkips":3,"skips":1}
        ]
        """;

    private const string AllSchedulesJson = """
        [
          {"id":"s1","sessionId":"schedule-1","cron":"0 9 * * *","nextFire":"2026-12-21T09:00:00Z","timeZone":"local","prompt":"Daily report","model":"strong","enabled":true,"paused":false,"gate":null,"maxSkips":6,"skips":0},
          {"id":"s2","sessionId":"schedule-2","cron":null,"nextFire":null,"timeZone":"Europe/Berlin","prompt":"Once only","model":null,"enabled":true,"paused":true,"gate":"check","maxSkips":3,"skips":1},
          {"id":"s3","sessionId":"schedule-3","cron":"0 0 * * 1","nextFire":null,"timeZone":"local","prompt":"An ended one","model":"local","enabled":false,"paused":false,"gate":null,"maxSkips":6,"skips":0}
        ]
        """;

    private WebApplication _host = null!;
    private string _hostUrl = "";
    private WebApplicationFactory<Program> _ui = null!;
    private readonly ConcurrentQueue<string?> _authorizations = new();
    private readonly ConcurrentQueue<string?> _filesQueries = new();
    private readonly ConcurrentQueue<string?> _schedulesQueries = new();
    private readonly ConcurrentQueue<string?> _usageQueries = new();
    private readonly ConcurrentQueue<string> _patchPaths = new();
    private readonly ConcurrentQueue<string> _patchBodies = new();
    private readonly ConcurrentQueue<string> _actionPaths = new();
    private volatile int _refuseStatus;         // 0: answers as usual; else this status with _refuseBody
    private volatile string? _refuseBody;

    [TestInitialize]
    public async Task Init()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _host = builder.Build();
        _host.Use(async (context, next) =>
        {
            _authorizations.Enqueue(context.Request.Headers.Authorization.ToString());
            await next();
        });
        _host.MapGet("/workspace/files", (string? path, HttpContext context) =>
        {
            _filesQueries.Enqueue(context.Request.QueryString.Value);
            return Results.Content(FilesJson, "application/json");
        });
        _host.MapGet("/workspace/download", (string path) => path switch
        {
            "report.html" => Results.Bytes("<h1>hi</h1>"u8.ToArray(), "application/octet-stream", "report.html"),
            "docs/a b.pdf" => Results.Bytes("%PDF"u8.ToArray(), "application/octet-stream", "a b.pdf"),
            "docs\\." => Results.Bytes("%PDF"u8.ToArray(), "application/octet-stream", "a b.pdf"),
            _ => Results.NotFound(),
        });
        _host.MapGet("/usage", (HttpContext context) =>
        {
            _usageQueries.Enqueue(context.Request.QueryString.Value);
            return Results.Content(UsageJson, "application/json");
        });
        _host.MapGet("/schedules", (HttpContext context) =>
        {
            _schedulesQueries.Enqueue(context.Request.QueryString.Value);
            var all = context.Request.Query.TryGetValue("all", out var value) && value == "true";
            return Results.Content(all ? AllSchedulesJson : SchedulesJson, "application/json");
        });
        _host.MapMethods("/schedules/{id}", ["PATCH"], async (string id, HttpContext context) =>
        {
            _patchPaths.Enqueue(id);
            _patchBodies.Enqueue(await new StreamReader(context.Request.Body).ReadToEndAsync());
            return await AnswerAsync($"{{\"message\":\"Updated {id}.\"}}", context);
        });
        _host.MapPost("/schedules/{id}/{action}", async (string id, string action, HttpContext context) =>
        {
            _actionPaths.Enqueue($"{id}/{action}");
            return await AnswerAsync("{\"message\":\"Done.\"}", context);
        });
        await _host.StartAsync();
        _hostUrl = _host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        _ui = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Host:Url", _hostUrl);
            b.UseSetting("Host:AccessToken", Token);
        });
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _ui.DisposeAsync();
        await _host.DisposeAsync();
    }

    private async Task<IResult> AnswerAsync(string json, HttpContext context)
    {
        if (_refuseStatus != 0)
        {
            context.Response.StatusCode = _refuseStatus;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(_refuseBody ?? "{}");
            return Results.Empty;
        }
        return Results.Content(json, "application/json");
    }

    // ── HostClient: the workspace, usage and schedule endpoints ─────────

    [TestMethod]
    public async Task ListWorkspaceFiles_ReadsTheListing_WithThePathEscaped()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        var listing = await host.ListWorkspaceFilesAsync("docs");

        Assert.AreEqual("docs", listing.Path);
        Assert.HasCount(3, listing.Entries);
        Assert.AreEqual("notes.md", listing.Entries[0].Name);
        Assert.IsFalse(listing.Entries[0].Directory);
        Assert.AreEqual(2048, listing.Entries[0].Size);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 20, 15, 4, 5, TimeSpan.Zero), listing.Entries[0].Modified);
        Assert.IsTrue(listing.Entries[1].Directory, "a directory's name is all it has");
        Assert.IsNull(listing.Entries[1].Size);
        Assert.AreEqual(512, listing.Entries[2].Size);
        Assert.AreEqual("?path=docs", _filesQueries.Single());
        Assert.IsTrue(_authorizations.All(a => a == $"Bearer {Token}"));
    }

    [TestMethod]
    public async Task GetUsage_AskedForTheSameThirtyRunsAsThePlainClient()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        var usage = await host.GetUsageAsync();

        Assert.AreEqual(new DateTimeOffset(2026, 12, 13, 15, 4, 5, TimeSpan.Zero), usage.Since);
        Assert.HasCount(3, usage.Periods);
        Assert.AreEqual("24h", usage.Periods[0].Name);
        Assert.AreEqual(12, usage.Periods[0].Total.Calls);
        Assert.AreEqual(0.1234, usage.Periods[0].Total.Cost);
        Assert.AreEqual(1, usage.Periods[0].Total.FallbackCalls);
        Assert.AreEqual(0.01, usage.Periods[0].Total.FallbackCost);
        Assert.AreEqual(2, usage.Periods[0].SkippedFires);
        Assert.HasCount(2, usage.Models);
        Assert.AreEqual("local", usage.Models[1].Model);
        Assert.HasCount(1, usage.Runs);
        Assert.AreEqual("r1", usage.Runs[0].RunId);
        Assert.AreEqual("main", usage.Runs[0].SessionId);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 20, 15, 5, 0, TimeSpan.Zero), usage.Runs[0].Ended);
        Assert.AreEqual("?runs=30", _usageQueries.Single());
    }

    [TestMethod]
    public async Task ListSchedules_ActiveOnlyUnlessAll()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();

        var active = await host.ListSchedulesAsync();
        Assert.HasCount(2, active);
        Assert.AreEqual("s1", active[0].Id);
        Assert.AreEqual("schedule-1", active[0].SessionId);
        Assert.AreEqual("0 9 * * *", active[0].Cron);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero), active[0].NextFire);
        Assert.AreEqual("local", active[0].TimeZone);
        Assert.AreEqual("Daily report", active[0].Prompt);
        Assert.AreEqual("strong", active[0].Model);
        Assert.IsTrue(active[0].Enabled);
        Assert.IsFalse(active[0].Paused);
        Assert.IsNull(active[0].Gate);
        Assert.AreEqual(6, active[0].MaxSkips);
        Assert.IsTrue(active[1].Paused);
        Assert.AreEqual("check", active[1].Gate);
        Assert.AreEqual("", _schedulesQueries.Single() ?? "", "the plain list asks for nothing");

        var all = await host.ListSchedulesAsync(all: true);
        Assert.HasCount(3, all, "'Show ended' also takes the ended and cancelled ones");
        Assert.IsFalse(all[2].Enabled);
        Assert.AreEqual("?all=true", _schedulesQueries.Last());
    }

    [TestMethod]
    public async Task PatchSchedule_SendsOnlyTheFieldsTheUpdateCarries()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();

        await host.PatchScheduleAsync("s1", new ScheduleUpdate(Prompt: "New prompt"));
        Assert.AreEqual("s1", _patchPaths.Single());
        using (var body = JsonDocument.Parse(_patchBodies.Single()))
        {
            // app.js's saveSchedule sends only the changed fields: the rest stay as they are.
            Assert.HasCount(1, body.RootElement.EnumerateObject().ToList());
            Assert.AreEqual("New prompt", body.RootElement.GetProperty("prompt").GetString());
        }

        _patchPaths.Clear();
        _patchBodies.Clear();
        await host.PatchScheduleAsync("s2", new ScheduleUpdate(Cron: "0 8 * * *", Model: "local"));
        using (var body = JsonDocument.Parse(_patchBodies.Single()))
        {
            Assert.HasCount(2, body.RootElement.EnumerateObject().ToList());
            Assert.AreEqual("0 8 * * *", body.RootElement.GetProperty("cron").GetString());
            Assert.AreEqual("local", body.RootElement.GetProperty("model").GetString());
        }
    }

    [TestMethod]
    public async Task PauseResumeCancel_PostToTheEndpoints_WithAnEmptyBody()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();

        await host.PauseScheduleAsync("s1");
        await host.ResumeScheduleAsync("s2");
        await host.CancelScheduleAsync("s3");

        CollectionAssert.AreEqual(new[] { "s1/pause", "s2/resume", "s3/cancel" }, _actionPaths.ToArray());
        Assert.IsTrue(_authorizations.All(a => a == $"Bearer {Token}"));
    }

    [TestMethod]
    public async Task PatchAnUnknownSchedule_KeepsTheHostsReason()
    {
        // The Host's own refusals say why in "error" (ScheduleEndpoints' RunAsync): an id that is
        // not an active schedule is 404 with its message, which is what the panel shows.
        var host = _ui.Services.GetRequiredService<HostClient>();
        _refuseStatus = 404;
        _refuseBody = """{"error":"There is no active schedule 'gone'."}""";
        var ex = await Assert.ThrowsExactlyAsync<HostRefusedException>(
            () => host.PatchScheduleAsync("gone", new ScheduleUpdate(Prompt: "x")));
        Assert.AreEqual("There is no active schedule 'gone'.", ex.Message);
        Assert.AreEqual(HttpStatusCode.NotFound, ex.StatusCode);
    }

    // ── The UI's download endpoint ──────────────────────────────────────

    [TestMethod]
    public async Task Download_ServesTheBytesAsAnAttachment_WithoutTheToken()
    {
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/workspace/download/report.html");
        var bytes = await response.Content.ReadAsByteArrayAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("application/octet-stream", response.Content.Headers.ContentType!.ToString());
        Assert.AreEqual("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        StringAssert.Contains(response.Content.Headers.ContentDisposition!.ToString(), "report.html");
        CollectionAssert.AreEqual("<h1>hi</h1>"u8.ToArray(), bytes);
        Assert.DoesNotContain(Token, Encoding.UTF8.GetString(bytes), "the token never echoes back");
        Assert.IsTrue(_authorizations.All(a => a == $"Bearer {Token}"), "the Host is called with the token");
        // The raw route's headers: the bytes are not to be sniffed into a page, nor cached.
        // (.NET's HttpClient reorders Cache-Control's directives while parsing the response,
        // so the two are compared as a set.)
        Assert.AreEqual("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        CollectionAssert.AreEqual(
            new[] { "no-cache", "private" },
            response.Headers.GetValues("Cache-Control").Single().Split(',', StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal).ToArray());
    }

    [TestMethod]
    public async Task Download_APathWithNoFileNameOfItsOwn_SavesAsDownload()
    {
        // "docs\." carries no file name (GetFileName gives "."), so the save is named
        // "download" rather than with an empty or a dot name. The backslash goes percent-encoded:
        // a Uri would otherwise normalise it away with the trailing dot.
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/workspace/download/docs%5C.");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(response.Content.Headers.ContentDisposition!.ToString(), "download");
    }

    [TestMethod]
    public async Task Download_APathWithASpace_ArrivesAsOneFile()
    {
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/workspace/download/docs/a%20b.pdf");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        CollectionAssert.AreEqual("%PDF"u8.ToArray(), await response.Content.ReadAsByteArrayAsync());
    }

    [TestMethod]
    public async Task Download_AMissingFile_Is404()
    {
        using var client = _ui.CreateClient();
        using var response = await client.GetAsync("/workspace/download/nope.bin");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}

/// <summary>
/// The pure helpers behind the Files and Schedules panels (UI.5a): the size text, the breadcrumb's
/// parts, the entry sort and hidden filter, the schedule's state wording and the fields a PATCH
/// carries — all as the plain client (src/RockBot.Host/ui/app.js at 3d02433, since retired) writes them.
/// </summary>
[TestClass]
public sealed class Ui5aTextTests
{
    // ── FilesText ───────────────────────────────────────────────────────

    [TestMethod]
    [DataRow(0, "0 B")]
    [DataRow(512, "512 B")]
    [DataRow(1023, "1023 B")]
    [DataRow(1024, "1.0 KB")]
    [DataRow(1536, "1.5 KB")]
    [DataRow(1048576, "1.0 MB")]
    [DataRow(1572864, "1.5 MB")]
    public void FormatSize_AsThePlainClientWritesIt(long size, string expected) =>
        Assert.AreEqual(expected, FilesText.FormatSize(size));

    [TestMethod]
    public void FormatSize_ADirectoryHasNoSize() => Assert.AreEqual("", FilesText.FormatSize(null));

    [TestMethod]
    [DataRow(".", new string[] { })]
    [DataRow("a/b", new[] { "a", "b" })]
    [DataRow("./a//b/", new[] { "a", "b" })]
    public void BreadcrumbParts_SplitThePath(string path, string[] expected) =>
        CollectionAssert.AreEqual(expected, FilesText.BreadcrumbParts(path).ToArray());

    [TestMethod]
    public void VisibleEntries_DirectoriesFirstThenName_HiddenOnlyWhenAsked()
    {
        var entries = new[]
        {
            new WorkspaceFile("zebra.txt", false, 10),
            new WorkspaceFile(".hidden", false, 20),
            new WorkspaceFile("docs", true),
            new WorkspaceFile("alpha.txt", false, 30),
            new WorkspaceFile("Docs2", true),
        };

        // app.js: (b.directory - a.directory) || a.name.localeCompare(b.name) — directories first,
        // then by name; the UI compares names case-insensitively, so the order is deterministic.
        CollectionAssert.AreEqual(
            new[] { "docs", "Docs2", "alpha.txt", "zebra.txt" },
            FilesText.VisibleEntries(entries, showHidden: false).Select(e => e.Name).ToArray());
        CollectionAssert.AreEqual(
            new[] { "docs", "Docs2", ".hidden", "alpha.txt", "zebra.txt" },
            FilesText.VisibleEntries(entries, showHidden: true).Select(e => e.Name).ToArray());
    }

    [TestMethod]
    [DataRow("photo.PNG", true)]
    [DataRow("chart.png", true)]
    [DataRow("scan.pdf", true)]
    [DataRow("diagram.svg", true)]
    [DataRow("page.html", true)]
    [DataRow("notes.txt", false)]
    [DataRow("data.bin", false)]
    [DataRow("README", false)]
    public void IsPreviewable_ImagesPdfsSvgsAndHtml(string name, bool expected) =>
        Assert.AreEqual(expected, FilesText.IsPreviewable(name));

    [TestMethod]
    public void Join_AndTheUrls_EscapeEachSegment()
    {
        Assert.AreEqual("notes.md", FilesText.Join(".", "notes.md"));
        Assert.AreEqual("docs/a b.pdf", FilesText.Join("docs", "a b.pdf"));
        Assert.AreEqual("/workspace/download/docs/a%20b.pdf", FilesText.DownloadUrl("docs/a b.pdf"));
        Assert.AreEqual("/workspace/raw/docs/a%20b.pdf", FilesText.RawUrl("docs/a b.pdf"));
    }

    // ── ScheduleText ────────────────────────────────────────────────────

    private static Schedule Sched(
        string? cron = null, bool enabled = true, bool paused = false, string timeZone = "local",
        string? model = "strong", string? gate = null, DateTimeOffset? nextFire = null) =>
        new("s1", "schedule-1", cron, nextFire, timeZone, "Ship UI.5a.", model, enabled, paused, gate, 6, 0);

    [TestMethod]
    [DataRow("0 9 * * *", "cron '0 9 * * *'")]
    [DataRow(null, "one-shot")]
    public void Timing_CronOrOnce(string? cron, string expected) =>
        Assert.AreEqual(expected, ScheduleText.Timing(Sched(cron: cron)));

    [TestMethod]
    public void StateText_PausedWithAndWithoutNext_Ended_Cancelled_Next()
    {
        // app.js's scheduleCard: !enabled is "ended or cancelled"; a paused schedule with a next
        // fire says what it would do; an enabled one without is ended.
        Assert.AreEqual("ended or cancelled", ScheduleText.StateText(Sched(enabled: false), "Dec 21, 9:00 AM"));
        Assert.AreEqual("ended or cancelled", ScheduleText.StateText(Sched(enabled: false, paused: true), ""));
        Assert.AreEqual("paused (next would be Dec 21, 9:00 AM)", ScheduleText.StateText(Sched(paused: true), "Dec 21, 9:00 AM"));
        Assert.AreEqual("paused", ScheduleText.StateText(Sched(paused: true), ""));
        Assert.AreEqual("next Dec 21, 9:00 AM", ScheduleText.StateText(Sched(), "Dec 21, 9:00 AM"));
        Assert.AreEqual("ended", ScheduleText.StateText(Sched(), ""));
    }

    [TestMethod]
    public void ZoneOf_TheSchedulesOwnZone_OrTheBrowsersForLocalAndBadIds()
    {
        var browser = TimeZoneInfo.Utc;
        Assert.AreEqual(browser, ScheduleText.ZoneOf("local", browser), "'local' follows the user");
        Assert.AreEqual(browser, ScheduleText.ZoneOf("Not/AZone", browser), "an id the server can't find falls back");
    }

    [TestMethod]
    public void Meta_TimingZoneStateModelAndGate()
    {
        var meta = ScheduleText.Meta(
            Sched(cron: "0 9 * * *", nextFire: new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero)),
            TimeZoneInfo.Utc);
        Assert.AreEqual("cron '0 9 * * *', local, next Dec 21, 9:00 AM · model strong", meta);

        // app.js keeps backticks around the gate's id, and a one-shot in its own zone says when.
        var gated = ScheduleText.Meta(
            Sched(cron: null, timeZone: "local", gate: "check", model: null, paused: true),
            TimeZoneInfo.Utc);
        Assert.AreEqual("one-shot, local, paused · gate `check`", gated);
    }

    [TestMethod]
    public void Prompt_CappedAtThreeHundred()
    {
        var longPrompt = new string('x', 350);
        var schedule = Sched() with { Prompt = longPrompt };
        Assert.AreEqual(301, ScheduleText.Prompt(schedule).Length, "300 characters and the ellipsis");
        Assert.AreEqual(new string('x', 300) + "…", ScheduleText.Prompt(schedule));
        Assert.AreEqual("Ship UI.5a.", ScheduleText.Prompt(Sched()));
    }

    [TestMethod]
    public void UpdateFrom_NothingChangedIsNoPatch() =>
        Assert.IsNull(ScheduleText.UpdateFrom(Sched(), new ScheduleForm("Ship UI.5a.", "", "", "local", "strong")));

    [TestMethod]
    public void UpdateFrom_OnlyChangedAndNonEmptyFields()
    {
        // app.js's saveSchedule: trim, and send only what differs — a cleared prompt or cron stays
        // as it is; an "At" always goes when it is given.
        var schedule = Sched(cron: "0 9 * * *");

        var promptOnly = ScheduleText.UpdateFrom(schedule, new ScheduleForm("New prompt", "0 9 * * *", "", "local", "strong"));
        Assert.IsNotNull(promptOnly);
        Assert.AreEqual("New prompt", promptOnly.Prompt);
        Assert.IsNull(promptOnly.Cron);
        Assert.IsNull(promptOnly.At);
        Assert.IsNull(promptOnly.TimeZone);
        Assert.IsNull(promptOnly.Model);

        // Trimming does not make a change.
        Assert.IsNull(ScheduleText.UpdateFrom(schedule, new ScheduleForm("  Ship UI.5a.  ", "0 9 * * *", "  ", " local ", "strong")));

        // An empty cron field cannot clear the schedule's cron; a filled one on a one-shot sets it.
        Assert.IsNull(ScheduleText.UpdateFrom(schedule, new ScheduleForm("Ship UI.5a.", "", "", "local", "strong"))?.Cron);
        var added = ScheduleText.UpdateFrom(Sched(cron: null), new ScheduleForm("Ship UI.5a.", "0 9 * * *", "", "local", "strong"));
        Assert.AreEqual("0 9 * * *", added?.Cron);

        // An "At" goes whenever it is given, making the schedule one-shot.
        var at = ScheduleText.UpdateFrom(schedule, new ScheduleForm("Ship UI.5a.", "0 9 * * *", "2026-12-24T09:00", "local", "strong"));
        Assert.AreEqual("2026-12-24T09:00", at?.At);

        // A changed zone and model go; an empty model field sends nothing.
        var zoneAndModel = ScheduleText.UpdateFrom(schedule, new ScheduleForm("Ship UI.5a.", "0 9 * * *", "", "Europe/Berlin", "local"));
        Assert.AreEqual("Europe/Berlin", zoneAndModel?.TimeZone);
        Assert.AreEqual("local", zoneAndModel?.Model);
        Assert.IsNull(ScheduleText.UpdateFrom(schedule, new ScheduleForm("Ship UI.5a.", "0 9 * * *", "", "local", ""))?.Model);
    }
}