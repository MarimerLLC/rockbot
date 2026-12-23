using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Kernel;
using RockBot.Kernel.Store;
using RockBot.Kernel.Tests;
using RockBot.Kernel.Workspace;

namespace RockBot.Host.Tests;

/// <summary>
/// Issue 972: the Host's schedule endpoints — list, update, pause, resume and cancel — the same
/// commands the model's schedule tool and the CLI run.
/// </summary>
[TestClass]
public sealed class ScheduleEndpointTests
{
    private const string Token = "test-token";

    private string _dataDirectory = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Init()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "rockbot-host-tests", Guid.NewGuid().ToString("N"));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Host:AccessToken", Token);
            b.UseSetting("Kernel:DataDirectory", _dataDirectory);
            b.UseSetting("Kernel:DefaultModel", "test");
            b.UseSetting("Kernel:AutoTitles", "false"); // its calls would take the scripted steps
            b.UseSetting("Sandbox:Url", "http://127.0.0.1:9/");
            b.UseSetting("Sandbox:Token", "unused");
            b.ConfigureServices(s =>
            {
                s.AddSingleton<IModelCatalog>(new ModelCatalog([new ModelEntry("test", new ScriptedChatClient(), 100_000)]));
                s.AddSingleton<ISandbox>(new InMemorySandbox());
            });
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _factory.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDirectory, recursive: true); } catch (IOException) { }
    }

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    private async Task<KernelStore> StoreWithSchedulesAsync()
    {
        var store = _factory.Services.GetRequiredService<KernelStore>();
        var now = DateTimeOffset.UtcNow;
        await store.CreateScheduleAsync(new ScheduleInfo("schedule-a", "schedule-a", "0 8 * * *", "UTC", "Morning brief.", now.AddHours(1), true), "test", null);
        await store.CreateScheduleAsync(new ScheduleInfo("schedule-b", "schedule-b", "0 9 * * *", "UTC", "Evening brief.", now.AddHours(-1), true, "gate.sh", 3), "test", null);
        await store.CreateScheduleAsync(new ScheduleInfo("schedule-c", "schedule-c", "0 10 * * *", "UTC", "Gone.", now.AddHours(3), true), "test", null);
        // A gate skip gives schedule-b its skip, then a pause: active, paused, gated, one skip.
        await store.FireDueSchedulesAsync(now, _ => now.AddHours(2), new Dictionary<string, string?> { ["schedule-b"] = null });
        await store.PauseScheduleAsync("schedule-b");
        await store.CancelScheduleAsync("schedule-c");
        return store;
    }

    private static string? Field(string body, string name) => (string?)JsonNode.Parse(body)![name];

    [TestMethod]
    public async Task Schedules_ListTheActiveOnes_AndAllWhenAsked()
    {
        await StoreWithSchedulesAsync();
        using var client = Client();

        var active = JsonNode.Parse(await client.GetStringAsync("/schedules"))!.AsArray();
        Assert.AreEqual(2, active.Count, "the paused one is active; the cancelled one is not");
        var b = active.Single(s => (string?)s!["id"] == "schedule-b")!;
        Assert.AreEqual((true, true, "gate.sh", 3L, 1L), ((bool?)b["paused"], (bool?)b["enabled"], (string?)b["gate"], (long?)b["maxSkips"], (long?)b["skips"]));
        Assert.AreEqual(("schedule-b", "0 9 * * *", "UTC", "Evening brief.", "test"),
            ((string?)b["sessionId"], (string?)b["cron"], (string?)b["timeZone"], (string?)b["prompt"], (string?)b["model"]));
        Assert.IsNotNull(b["nextFire"]);

        var all = JsonNode.Parse(await client.GetStringAsync("/schedules?all=true"))!.AsArray();
        Assert.AreEqual(3, all.Count);
        Assert.IsNotNull(all.SingleOrDefault(s => (string?)s!["id"] == "schedule-c"));
    }

    [TestMethod]
    public async Task Patch_UpdatesInPlace_AndReportsWhatIsWrong()
    {
        await StoreWithSchedulesAsync();
        using var client = Client();

        using var ok = await client.PatchAsJsonAsync("/schedules/schedule-a", new { prompt = "Evening brief.", cron = "*/30 * * * *" });
        Assert.AreEqual(HttpStatusCode.OK, ok.StatusCode);
        StringAssert.StartsWith(Field(await ok.Content.ReadAsStringAsync(), "message")!, "Updated schedule-a; it next fires ");
        var schedule = (await _factory.Services.GetRequiredService<KernelStore>().GetScheduleAsync("schedule-a"))!;
        Assert.AreEqual(("Evening brief.", "*/30 * * * *"), (schedule.Prompt, schedule.Cron));

        using var unknownModel = await client.PatchAsJsonAsync("/schedules/schedule-a", new { model = "nope" });
        Assert.AreEqual(HttpStatusCode.BadRequest, unknownModel.StatusCode);
        Assert.AreEqual("No model is configured with the alias 'nope'. Configured: test.",
            Field(await unknownModel.Content.ReadAsStringAsync(), "error"));

        using var both = await client.PatchAsJsonAsync("/schedules/schedule-b", new { cron = "0 7 * * *", at = "2027-01-01T09:00" });
        Assert.AreEqual(HttpStatusCode.BadRequest, both.StatusCode);
        StringAssert.Contains(Field(await both.Content.ReadAsStringAsync(), "error")!, "either cron or at, not both");

        using var nothing = await client.PatchAsJsonAsync("/schedules/schedule-a", new { });
        Assert.AreEqual(HttpStatusCode.BadRequest, nothing.StatusCode);
        StringAssert.Contains(Field(await nothing.Content.ReadAsStringAsync(), "error")!, "update needs at least one of");

        using var missing = await client.PatchAsJsonAsync("/schedules/schedule-nope", new { prompt = "x" });
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.AreEqual("There is no active schedule 'schedule-nope'.", Field(await missing.Content.ReadAsStringAsync(), "error"));

        using var cancelled = await client.PatchAsJsonAsync("/schedules/schedule-c", new { prompt = "x" });
        Assert.AreEqual(HttpStatusCode.NotFound, cancelled.StatusCode);
    }

    [TestMethod]
    public async Task PauseResumeAndCancel_Work()
    {
        await StoreWithSchedulesAsync();
        using var client = Client();
        var store = _factory.Services.GetRequiredService<KernelStore>();

        using var pause = await client.PostAsync("/schedules/schedule-a/pause", null);
        Assert.AreEqual(HttpStatusCode.OK, pause.StatusCode);
        Assert.AreEqual("Paused schedule-a.", Field(await pause.Content.ReadAsStringAsync(), "message"));
        Assert.IsTrue((await store.GetScheduleAsync("schedule-a"))!.Paused);

        using var resume = await client.PostAsync("/schedules/schedule-a/resume", null);
        Assert.AreEqual(HttpStatusCode.OK, resume.StatusCode);
        StringAssert.StartsWith(Field(await resume.Content.ReadAsStringAsync(), "message")!, "Resumed schedule-a; it next fires ");
        Assert.IsFalse((await store.GetScheduleAsync("schedule-a"))!.Paused);

        using var notPaused = await client.PostAsync("/schedules/schedule-a/resume", null);
        Assert.AreEqual(HttpStatusCode.BadRequest, notPaused.StatusCode);
        Assert.AreEqual("Schedule 'schedule-a' is not paused.", Field(await notPaused.Content.ReadAsStringAsync(), "error"));

        using var cancel = await client.PostAsync("/schedules/schedule-b/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode);
        Assert.AreEqual("Cancelled schedule-b.", Field(await cancel.Content.ReadAsStringAsync(), "message"));

        using var afterCancel = await client.PostAsync("/schedules/schedule-b/pause", null);
        Assert.AreEqual(HttpStatusCode.NotFound, afterCancel.StatusCode);
    }

    [TestMethod]
    public async Task Schedules_NeedTheAccessToken()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/schedules");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
