using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Kernel;
using RockBot.Kernel.Tests;
using RockBot.Kernel.Workspace;

namespace RockBot.Host.Tests;

[TestClass]
public sealed class AgUiEndpointTests
{
    private const string Token = "test-token";

    private string _dataDirectory = null!;
    private ScriptedChatClient _model = null!;
    private ScriptedChatClient _other = null!;
    private InMemorySandbox _sandbox = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Init()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "rockbot-host-tests", Guid.NewGuid().ToString("N"));
        _model = new ScriptedChatClient();
        _other = new ScriptedChatClient();
        _sandbox = new InMemorySandbox();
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
                s.AddSingleton<IModelCatalog>(new ModelCatalog([new ModelEntry("test", _model, 100_000), new ModelEntry("other", _other, 100_000, ModelId: "other-model")]));
                s.AddSingleton<ISandbox>(_sandbox);
            });
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _factory.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [TestMethod]
    public async Task ARequestWithoutTheToken_IsRefused()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsync("/agui", Body("thread-1", "hi"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ARun_StreamsTheTurnAsAgUiEvents()
    {
        _model.ReplyText("Hello", " there");
        using var client = AuthorizedClient();

        var events = await RunAsync(client, "thread-1", "hi");

        CollectionAssert.AreEqual(
            new[] { "RUN_STARTED", "TEXT_MESSAGE_START", "TEXT_MESSAGE_CONTENT", "TEXT_MESSAGE_CONTENT", "TEXT_MESSAGE_END", "RUN_FINISHED" },
            events.Select(e => e["type"]!.GetValue<string>()).ToArray());
        Assert.AreEqual("thread-1", events[0]["threadId"]!.GetValue<string>());
        Assert.AreEqual("Hello there", string.Concat(events.Where(e => (string?)e["type"] == "TEXT_MESSAGE_CONTENT").Select(e => (string?)e["delta"])));
    }

    [TestMethod]
    public async Task TheHistory_ListsTheThreadsMessages()
    {
        _model.ReplyText("Noted.");
        using var client = AuthorizedClient();
        await RunAsync(client, "thread-2", "remember this");

        var history = await client.GetFromJsonAsync<JsonArray>("/agui/threads/thread-2/messages");

        Assert.IsNotNull(history);
        Assert.HasCount(2, history);
        Assert.AreEqual("user", (string?)history[0]!["role"]);
        Assert.AreEqual("remember this", (string?)history[0]!["text"]);
        Assert.AreEqual("Noted.", (string?)history[1]!["text"]);
    }

    [TestMethod]
    public async Task TheHistory_ShowsWhatReachedTheFeed_AsAnEvent_NotInTheUsersMessage()
    {
        _model.ReplyText("It is the review.");
        using var client = AuthorizedClient();
        await _factory.Services.GetRequiredService<RockBot.Kernel.Store.KernelStore>()
            .AddNotificationAsync("schedule-1", "r1", "schedule", "2. Review");

        var events = await RunAsync(client, "thread-activity", "what is item 2?");

        Assert.AreEqual("RUN_STARTED", (string?)events[0]["type"]);
        Assert.DoesNotContain("[Event:", string.Concat(events.Select(e => e.ToJsonString())), "a run's stream carries no note");
        var history = await client.GetFromJsonAsync<JsonArray>("/agui/threads/thread-activity/messages");
        Assert.IsNotNull(history);
        Assert.HasCount(3, history);
        StringAssert.StartsWith((string?)history[0]!["text"], "[Event: activity]\n");
        StringAssert.Contains((string?)history[0]!["text"], "> 2. Review");
        Assert.AreEqual("what is item 2?", (string?)history[1]!["text"]);
    }

    [TestMethod]
    public async Task AnUnknownModelAlias_IsRefused()
    {
        using var client = AuthorizedClient();

        using var response = await client.PostAsync("/agui", Body("thread-3", "hi", model: "nope"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "'nope'");
    }

    [TestMethod]
    public async Task AModelNamedForAnExistingThread_SwitchesItsNextRuns()
    {
        _model.ReplyText("From test.");
        _other.ReplyText("From other.");
        using var client = AuthorizedClient();
        await RunAsync(client, "thread-switch", "one");

        var events = await RunAsync(client, "thread-switch", "two", model: "other-model");

        Assert.HasCount(1, _model.Requests);
        Assert.HasCount(1, _other.Requests);
        Assert.AreEqual("From other.", string.Concat(events.Where(e => (string?)e["type"] == "TEXT_MESSAGE_CONTENT").Select(e => (string?)e["delta"])));
        var session = await _factory.Services.GetRequiredService<RockBot.Kernel.Store.KernelStore>().GetSessionAsync("thread-switch");
        Assert.AreEqual("other", session!.Model, "picked by name, kept by alias");
    }

    [TestMethod]
    public async Task ARunWithNoUserMessage_IsRefused()
    {
        using var client = AuthorizedClient();

        using var response = await client.PostAsync("/agui", Body("thread-4", ""));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task AnAttachmentRun_StoresTheNoteWithTheUsersMessage()
    {
        _model.ReplyText("Seen.");
        using var client = AuthorizedClient();

        var events = await RunAsync(client, "thread-files", "look at this", attachments: ["inbox/uploads/abc123def456/report.pdf"]);

        Assert.AreEqual("RUN_FINISHED", (string?)events[^1]["type"]);
        var history = await client.GetFromJsonAsync<JsonArray>("/agui/threads/thread-files/messages");
        Assert.IsNotNull(history);
        Assert.AreEqual("look at this\n\nattached: inbox/uploads/abc123def456/report.pdf", (string?)history[0]!["text"]);
    }

    [TestMethod]
    public async Task AttachmentsWithNoText_AreAccepted()
    {
        _model.ReplyText("Ok.");
        using var client = AuthorizedClient();

        var events = await RunAsync(client, "thread-only-files", "", attachments: ["inbox/uploads/abc123def456/scan.png"]);

        Assert.AreEqual("RUN_FINISHED", (string?)events[^1]["type"]);
        var history = await client.GetFromJsonAsync<JsonArray>("/agui/threads/thread-only-files/messages");
        Assert.IsNotNull(history);
        Assert.AreEqual("attached: inbox/uploads/abc123def456/scan.png", (string?)history[0]!["text"]);
    }

    [TestMethod]
    public async Task AnAttachmentPathOutsideTheUploads_IsRefused()
    {
        using var client = AuthorizedClient();

        foreach (var path in new[] { "../secret.txt", "/etc/passwd", "inbox/uploads/../secret.txt", "inbox/uploads//note.txt", "notes.md" })
        {
            using var response = await client.PostAsync("/agui", Body("thread-bad-path", "hi", attachments: [path]));

            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, path);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), path);
        }
    }

    [TestMethod]
    public async Task Attachments_ThatAreNotPaths_AreRefused()
    {
        using var client = AuthorizedClient();

        using var notAnArray = await client.PostAsync("/agui", BodyWithProps("thread-bad-attachments", "hi",
            new JsonObject { ["attachments"] = "inbox/uploads/abc123def456/report.pdf" }));
        Assert.AreEqual(HttpStatusCode.BadRequest, notAnArray.StatusCode);

        using var notAString = await client.PostAsync("/agui", BodyWithProps("thread-bad-attachments", "hi",
            new JsonObject { ["attachments"] = new JsonArray(42) }));
        Assert.AreEqual(HttpStatusCode.BadRequest, notAString.StatusCode);

        using var tooMany = await client.PostAsync("/agui", BodyWithProps("thread-bad-attachments", "hi",
            new JsonObject { ["attachments"] = new JsonArray(Enumerable.Range(0, 21).Select(i => (JsonNode)$"inbox/uploads/{i:D12}/f.txt").ToArray()) }));
        Assert.AreEqual(HttpStatusCode.BadRequest, tooMany.StatusCode);
        StringAssert.Contains(await tooMany.Content.ReadAsStringAsync(), "20");
    }

    [TestMethod]
    public async Task AnImageInTheMessage_IsStoredAsAnUpload_AndAttached()
    {
        _model.ReplyText("A cat.");
        using var client = AuthorizedClient();

        await RunPartsAsync(client, "thread-image", ["inbox/uploads/abc123def456/report.pdf"],
            TextPart("one"), MediaPart("image", "image/png", [1, 2, 3], "my cat.png"), TextPart("two"));

        var (path, bytes) = _sandbox.Binaries.Single();
        StringAssert.Matches(path, new("^inbox/uploads/[0-9a-f]{12}/my cat\\.png$"));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, bytes);
        Assert.AreEqual($"one\ntwo\n\nattached: inbox/uploads/abc123def456/report.pdf\nattached: {path}", await FirstMessageAsync(client, "thread-image"));
    }

    [TestMethod]
    public async Task AFileInTheMessage_WithNoTextAndNoName_IsNamedForItsPart()
    {
        _model.ReplyText("Ok.");
        using var client = AuthorizedClient();

        await RunPartsAsync(client, "thread-doc", null, MediaPart("document", "application/pdf", [1]), MediaPart("audio", "audio/unheard-of", [2]));

        CollectionAssert.AreEquivalent(new[] { "document.pdf", "audio" }, _sandbox.Binaries.Keys.Select(p => p.Split('/')[^1]).ToArray());
        StringAssert.StartsWith(await FirstMessageAsync(client, "thread-doc"), "attached: inbox/uploads/");
    }

    [TestMethod]
    public async Task AFileInAnEarlierMessage_IsNotStoredAgain()
    {
        _model.ReplyText("Ok.");
        using var client = AuthorizedClient();
        var body = BodyWithParts("thread-resent", null, TextPart("next"));
        body["messages"]!.AsArray().Insert(0, new JsonObject
        {
            ["id"] = "m0", ["role"] = "user", ["content"] = new JsonArray(MediaPart("image", "image/png", [1])),
        });

        using var response = await client.PostAsync("/agui", Json(body));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.IsEmpty(_sandbox.Binaries);
        Assert.AreEqual("next", await FirstMessageAsync(client, "thread-resent"));
    }

    [TestMethod]
    public async Task APartTheHostCannotTake_RefusesTheMessage_AndStoresNothing()
    {
        using var client = AuthorizedClient();
        var good = MediaPart("image", "image/png", [1]);
        (JsonObject Part, string Says)[] cases =
        [
            (Part("image", new JsonObject { ["type"] = "url", ["value"] = "https://example.com/a.png" }), "'url' source"),
            (Part("image", new JsonObject { ["type"] = "file", ["value"] = "file-1" }), "'file' source"),
            (new JsonObject { ["type"] = "image" }, "no source"),
            (Part("image", new JsonObject { ["type"] = "data", ["value"] = "data:image/png;base64,AQID", ["mimeType"] = "image/png" }), "not valid base64"),
            (MediaPart("image", "image/png", []), "empty"),
        ];

        foreach (var (part, says) in cases)
        {
            using var response = await client.PostAsync("/agui", Json(BodyWithParts("thread-bad-part", null, TextPart("look"), good.DeepClone(), part)));

            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, says);
            var error = (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"];
            StringAssert.Contains(error, says);
        }
        Assert.IsEmpty(_sandbox.Binaries);
        Assert.IsNull(await GetThreadAsync(client, "thread-bad-part"));
    }

    [TestMethod]
    public async Task FilesInTheMessage_CountAgainstTheAttachmentLimit()
    {
        using var client = AuthorizedClient();
        var uploads = Enumerable.Range(0, 20).Select(i => $"inbox/uploads/{i:D12}/f.txt").ToArray();

        using var response = await client.PostAsync("/agui", Json(BodyWithParts("thread-many", uploads, MediaPart("image", "image/png", [1]))));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "20");
        Assert.IsEmpty(_sandbox.Binaries);
    }

    [TestMethod]
    public async Task AFileOverTheUploadLimit_IsRefused()
    {
        using var factory = _factory.WithWebHostBuilder(b => b.UseSetting("Host:MaxUploadBytes", "64"));
        using var client = Authorize(factory.CreateClient());

        using var response = await client.PostAsync("/agui", Json(BodyWithParts("thread-big", null, TextPart("look"), MediaPart("image", "image/png", new byte[65], "big.png"))));

        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "big.png");
        Assert.IsEmpty(_sandbox.Binaries);
    }

    [TestMethod]
    public async Task ABodyOverTheLimit_IsRefusedWithAReason()
    {
        // The test server has no body limit; Kestrel does.
        using var factory = _factory.WithWebHostBuilder(b => b.UseSetting("Host:MaxUploadBytes", "1000"));
        factory.UseKestrel(0);
        using var client = Authorize(factory.CreateClient());

        using var response = await client.PostAsync("/agui", Json(BodyWithParts("thread-huge", null, MediaPart("image", "image/png", new byte[3000]))));

        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "/workspace/uploads");
    }

    [TestMethod]
    public async Task AFileThatCannotBeStored_RefusesTheMessage()
    {
        _sandbox.Unreachable = "The sandbox is unreachable.";
        using var client = AuthorizedClient();

        using var response = await client.PostAsync("/agui", Json(BodyWithParts("thread-unstored", null, TextPart("look"), MediaPart("image", "image/png", [1]))));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "The sandbox is unreachable.");
    }

    [TestMethod]
    public async Task AMessageToABusyThread_JoinsTheRunningTurn_AndStreamsTheRestOfIt()
    {
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _sandbox.OnExec = async _ =>
        {
            started.TrySetResult();
            await release.Task;
            return new ExecResult(0, false, "ok", "", null, null);
        };
        _model.CallTool("c1", "shell", new() { ["command"] = "long job" }).ReplyText("Both", " handled.");
        using var client = AuthorizedClient();
        var store = _factory.Services.GetRequiredService<RockBot.Kernel.Store.KernelStore>();

        var first = RunAsync(client, "busy", "start a long job");
        await started.Task;
        var second = RunAsync(client, "busy", "and also this");
        while (!await store.HasPendingAsync("busy"))
            await Task.Delay(10);
        release.SetResult();

        var firstEvents = await first;
        var secondEvents = await second;
        CollectionAssert.AreEqual(
            new[] { "RUN_STARTED", "TEXT_MESSAGE_START", "TEXT_MESSAGE_CONTENT", "TEXT_MESSAGE_CONTENT", "TEXT_MESSAGE_END", "RUN_FINISHED" },
            secondEvents.Select(e => e["type"]!.GetValue<string>()).ToArray());
        Assert.AreEqual((string?)firstEvents[0]["runId"], (string?)secondEvents[0]["runId"], "one run took both messages");
        Assert.AreEqual("RUN_FINISHED", (string?)firstEvents[^1]["type"]);
        Assert.HasCount(2, _model.Requests);
    }

    [TestMethod]
    public async Task Cancel_StopsTheThreadsRunningRun_AndTheStreamEndsStopped()
    {
        var inModel = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _model.Before = () => { inModel.TrySetResult(); return release.Task; };
        _model.Delay = TimeSpan.FromSeconds(30); // the cancelled turn fails here, not in the script
        _model.ReplyText("never answers");
        using var client = AuthorizedClient();

        var run = RunAsync(client, "thread-stop", "hi");
        await inModel.Task.WaitAsync(TimeSpan.FromSeconds(30)); // the turn is held in the model call
        using var cancel = await client.PostAsync("/agui/threads/thread-stop/cancel",
            new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode);
        Assert.IsTrue(JsonNode.Parse(await cancel.Content.ReadAsStringAsync())!["stopped"]!.GetValue<bool>());
        release.SetResult();

        var events = await run;
        Assert.AreEqual("CUSTOM", (string?)events[^2]["type"]);
        Assert.AreEqual("rockbot.stopped", (string?)events[^2]["name"]);
        Assert.AreEqual("The user stopped the run.", (string?)events[^2]["value"]!["reason"]);
        Assert.AreEqual("RUN_FINISHED", (string?)events[^1]["type"]);
        var history = await client.GetFromJsonAsync<JsonArray>("/agui/threads/thread-stop/messages");
        Assert.IsNotNull(history);
        Assert.AreEqual("assistant", (string?)history[^1]!["role"]);
        Assert.AreEqual("Stopped: the user stopped this run.", (string?)history[^1]!["text"]);
    }

    [TestMethod]
    public async Task Cancel_WhenNothingRuns_SaysStoppedFalse()
    {
        using var client = AuthorizedClient();

        using var response = await client.PostAsync("/agui/threads/idle-thread/cancel",
            new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsFalse(JsonNode.Parse(await response.Content.ReadAsStringAsync())!["stopped"]!.GetValue<bool>());
    }

    [TestMethod]
    public async Task Cancel_ForABackgroundRunsThread_SaysStoppedFalse()
    {
        // Only a user thread's run is stopped: a background run hands its outcome on (#988).
        var store = _factory.Services.GetRequiredService<RockBot.Kernel.Store.KernelStore>();
        await store.GetOrCreateSessionAsync("run-1", SessionKinds.Run, "test", "thread-1");
        using var client = AuthorizedClient();

        using var response = await client.PostAsync("/agui/threads/run-1/cancel",
            new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsFalse(JsonNode.Parse(await response.Content.ReadAsStringAsync())!["stopped"]!.GetValue<bool>());
    }

    [TestMethod]
    public async Task ACancelWithoutTheToken_IsRefused()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsync("/agui/threads/any-thread/cancel",
            new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task PatchThread_SetsTheTitle_AndTheListCarriesIt()
    {
        _model.ReplyText("Hi.");
        using var client = AuthorizedClient();
        await RunAsync(client, "thread-title", "hi");

        using var set = await client.PatchAsync("/agui/threads/thread-title",
            new StringContent("""{"title":"Trip plan"}""", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.NoContent, set.StatusCode);
        var thread = await GetThreadAsync(client, "thread-title");
        Assert.IsNotNull(thread);
        Assert.AreEqual("Trip plan", (string?)thread!["title"]);
    }

    [TestMethod]
    public async Task PatchThread_AnEmptyTitle_ClearsIt_BackToTheId()
    {
        _model.ReplyText("Hi.");
        using var client = AuthorizedClient();
        await RunAsync(client, "thread-clear", "hi");
        using var set = await client.PatchAsync("/agui/threads/thread-clear",
            new StringContent("""{"title":"Trip plan"}""", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.NoContent, set.StatusCode);

        using var clear = await client.PatchAsync("/agui/threads/thread-clear",
            new StringContent("""{"title":null}""", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.NoContent, clear.StatusCode);
        Assert.IsNull((await GetThreadAsync(client, "thread-clear"))!["title"]);
    }

    [TestMethod]
    public async Task PatchThread_AnUnknownThread_Is404()
    {
        using var client = AuthorizedClient();

        using var response = await client.PatchAsync("/agui/threads/no-such-thread",
            new StringContent("""{"title":"x"}""", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task PatchThread_ATitleTooLong_Is400_NotTruncated()
    {
        _model.ReplyText("Hi.");
        using var client = AuthorizedClient();
        await RunAsync(client, "thread-long-title", "hi");

        using var response = await client.PatchAsync("/agui/threads/thread-long-title",
            new StringContent($$"""{"title":"{{new string('x', 101)}}"}""", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "100");
        Assert.IsNull((await GetThreadAsync(client, "thread-long-title"))!["title"], "the title stays as it was");
    }

    [TestMethod]
    public async Task DeleteThread_ArchivesIt_GoneFromTheList_EverythingStays()
    {
        _model.ReplyText("Noted.");
        using var client = AuthorizedClient();
        await RunAsync(client, "thread-gone", "remember this");
        // The run's stream ends with its last event, before the kernel closes the run: wait for
        // the run to close, or the removal meets a run still open (its 409).
        await WaitUntilAsync(async () => await OpenRunOfAsync("thread-gone") is null);

        using var response = await client.DeleteAsync("/agui/threads/thread-gone");

        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        Assert.IsNull(await GetThreadAsync(client, "thread-gone"), "the archived session leaves the list");

        // Nothing is deleted: the history is still there.
        var history = await client.GetFromJsonAsync<JsonArray>("/agui/threads/thread-gone/messages");
        Assert.IsNotNull(history);
        Assert.HasCount(2, history);

        // Archiving one already archived is 204 all the same (idempotent).
        using var again = await client.DeleteAsync("/agui/threads/thread-gone");
        Assert.AreEqual(HttpStatusCode.NoContent, again.StatusCode);
    }

    [TestMethod]
    public async Task DeleteThread_AnUnknownThread_Is404()
    {
        using var client = AuthorizedClient();

        using var response = await client.DeleteAsync("/agui/threads/no-such-thread");

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task DeleteThread_AWorkingThread_Is409_SayStopItFirst()
    {
        var inModel = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _model.Before = () => { inModel.TrySetResult(); return release.Task; };
        _model.ReplyText("never answers");
        using var client = AuthorizedClient();

        var run = RunAsync(client, "thread-busy-remove", "hi");
        await inModel.Task.WaitAsync(TimeSpan.FromSeconds(30)); // the turn is held in the model call

        using var response = await client.DeleteAsync("/agui/threads/thread-busy-remove");

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "This conversation is working. Stop it first.");

        release.SetResult();
        await run; // the run finishes as usual: the refusal never interfered with it
    }

    [TestMethod]
    public async Task DeleteThread_AsScheduleSession_Is409_UntilTheScheduleIsCancelled()
    {
        var store = _factory.Services.GetRequiredService<RockBot.Kernel.Store.KernelStore>();
        await store.CreateScheduleAsync(
            new RockBot.Kernel.Store.ScheduleInfo("sched-1", "sched-session-1", null, "UTC", "morning report", null, Enabled: true),
            "test", parentSessionId: null);
        using var client = AuthorizedClient();

        using var refused = await client.DeleteAsync("/agui/threads/sched-session-1");
        Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(),
            "This conversation belongs to an active schedule. Cancel the schedule first.");
        Assert.IsNotNull(await GetThreadAsync(client, "sched-session-1"), "the session stays listed");

        using var cancelled = await client.PostAsync("/schedules/sched-1/cancel",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode);

        using var removed = await client.DeleteAsync("/agui/threads/sched-session-1");
        Assert.AreEqual(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.IsNull(await GetThreadAsync(client, "sched-session-1"), "and then it leaves the list");
    }

    [TestMethod]
    public async Task ADeleteWithoutTheToken_IsRefused()
    {
        using var client = _factory.CreateClient();

        using var response = await client.DeleteAsync("/agui/threads/any-thread");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SetMain_AUserThread_Is204_AnUnknown_Is404_AndOthers_Are409()
    {
        _model.ReplyText("Hi.");
        var store = _factory.Services.GetRequiredService<RockBot.Kernel.Store.KernelStore>();
        using var client = AuthorizedClient();
        await RunAsync(client, "thread-main", "hi");

        using var set = await client.PutAsync("/agui/threads/thread-main/main", null);
        Assert.AreEqual(HttpStatusCode.NoContent, set.StatusCode);
        var list = await client.GetFromJsonAsync<JsonObject>("/agui/threads");
        Assert.AreEqual("thread-main", (string?)list!["main"], "the list carries the Main thread");

        using var unknown = await client.PutAsync("/agui/threads/no-such-thread/main", null);
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);

        await store.CreateScheduleAsync(
            new RockBot.Kernel.Store.ScheduleInfo("sched-1", "sched-session-1", null, "UTC", "morning report", null, Enabled: true),
            "test", parentSessionId: null);
        using var schedule = await client.PutAsync("/agui/threads/sched-session-1/main", null);
        Assert.AreEqual(HttpStatusCode.Conflict, schedule.StatusCode);
        StringAssert.Contains(await schedule.Content.ReadAsStringAsync(), "error");

        await store.GetOrCreateSessionAsync("thread-old", "user", "test");
        await store.ArchiveSessionAsync("thread-old");
        using var archived = await client.PutAsync("/agui/threads/thread-old/main", null);
        Assert.AreEqual(HttpStatusCode.Conflict, archived.StatusCode);
    }

    [TestMethod]
    public async Task DeleteMain_ClearsTheMainOne_AndLeavesAnotherAlone()
    {
        _model.ReplyText("Hi.");
        using var client = AuthorizedClient();
        await RunAsync(client, "thread-a", "hi");
        await RunAsync(client, "thread-b", "hi");
        using var setA = await client.PutAsync("/agui/threads/thread-a/main", null);
        Assert.AreEqual(HttpStatusCode.NoContent, setA.StatusCode);
        using var setB = await client.PutAsync("/agui/threads/thread-b/main", null);
        Assert.AreEqual(HttpStatusCode.NoContent, setB.StatusCode);

        using var clearA = await client.DeleteAsync("/agui/threads/thread-a/main"); // not Main anymore
        Assert.AreEqual(HttpStatusCode.NoContent, clearA.StatusCode);
        var list = await client.GetFromJsonAsync<JsonObject>("/agui/threads");
        Assert.AreEqual("thread-b", (string?)list!["main"], "another thread is Main: nothing changes");

        using var clearB = await client.DeleteAsync("/agui/threads/thread-b/main");
        Assert.AreEqual(HttpStatusCode.NoContent, clearB.StatusCode);
        list = await client.GetFromJsonAsync<JsonObject>("/agui/threads");
        Assert.IsNull((string?)list!["main"]);
    }

    [TestMethod]
    public async Task DeleteThread_TheMainOne_Is409_UntilAnotherIsMain()
    {
        _model.ReplyText("One.").ReplyText("Two.");
        using var client = AuthorizedClient();
        await RunAsync(client, "thread-main", "hi");
        // The run's stream ends with its last event, before the kernel closes the run: wait for it.
        await WaitUntilAsync(async () => await OpenRunOfAsync("thread-main") is null);
        using var set = await client.PutAsync("/agui/threads/thread-main/main", null);
        Assert.AreEqual(HttpStatusCode.NoContent, set.StatusCode);

        using var refused = await client.DeleteAsync("/agui/threads/thread-main");
        Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(),
            "This is the Main conversation. Make another conversation Main first.");
        Assert.IsNotNull(await GetThreadAsync(client, "thread-main"), "the session stays listed");

        await RunAsync(client, "thread-next", "hi");
        using var setNext = await client.PutAsync("/agui/threads/thread-next/main", null);
        Assert.AreEqual(HttpStatusCode.NoContent, setNext.StatusCode);

        using var removed = await client.DeleteAsync("/agui/threads/thread-main");
        Assert.AreEqual(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.IsNull(await GetThreadAsync(client, "thread-main"), "and then it leaves the list");
    }

    [TestMethod]
    public async Task PatchThread_RenamingTheMainOne_KeepsIt()
    {
        _model.ReplyText("Hi.");
        using var client = AuthorizedClient();
        await RunAsync(client, "thread-renamed", "hi");
        using var set = await client.PutAsync("/agui/threads/thread-renamed/main", null);
        Assert.AreEqual(HttpStatusCode.NoContent, set.StatusCode);

        using var patch = await client.PatchAsync("/agui/threads/thread-renamed",
            new StringContent("""{"title":"New name"}""", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.NoContent, patch.StatusCode);
        var list = await client.GetFromJsonAsync<JsonObject>("/agui/threads");
        Assert.AreEqual("thread-renamed", (string?)list!["main"], "the pointer is the id; a rename changes nothing");
    }

    [TestMethod]
    public async Task TheHistoryPage_TakesTheNewestMessages_AndTheSequenceBefore()
    {
        _model.ReplyText("One.").ReplyText("Two.").ReplyText("Three.");
        using var client = AuthorizedClient();
        await RunAsync(client, "thread-page", "one");
        await RunAsync(client, "thread-page", "two");
        await RunAsync(client, "thread-page", "three");

        // With neither parameter the history is exactly what it was: the whole thread, oldest first.
        var all = await client.GetFromJsonAsync<JsonArray>("/agui/threads/thread-page/messages");
        Assert.IsNotNull(all);
        Assert.HasCount(6, all);
        Assert.AreEqual("user", (string?)all[0]!["role"]);
        Assert.AreEqual("one", (string?)all[0]!["text"]);

        var newest = await client.GetFromJsonAsync<JsonArray>("/agui/threads/thread-page/messages?limit=2");
        Assert.IsNotNull(newest);
        Assert.HasCount(2, newest);
        Assert.AreEqual("three", (string?)newest[0]!["text"]);
        Assert.AreEqual("Three.", (string?)newest[1]!["text"], "oldest first");

        var before = await client.GetFromJsonAsync<JsonArray>("/agui/threads/thread-page/messages?before=4");
        Assert.IsNotNull(before);
        Assert.HasCount(3, before);
        Assert.AreEqual("one", (string?)before[0]!["text"]);
        Assert.AreEqual("One.", (string?)before[1]!["text"]);
        Assert.AreEqual("two", (string?)before[2]!["text"], "seq 4 and after are left out");

        // Fewer than the limit at the start: the page carries all of them.
        var pageOnly = await client.GetFromJsonAsync<JsonArray>("/agui/threads/thread-page/messages?limit=10&before=99");
        Assert.IsNotNull(pageOnly);
        Assert.HasCount(6, pageOnly);
    }

    [TestMethod]
    public async Task TheNotificationsEndpoint_ReturnsTheStoredFeed_WithItsBounds()
    {
        var store = _factory.Services.GetRequiredService<RockBot.Kernel.Store.KernelStore>();
        using var client = AuthorizedClient();
        await store.AddNotificationAsync("s1", "r1", "schedule", "first");
        await store.AddNotificationAsync("s1", "r2", "schedule", "second");

        using var missing = await client.GetAsync("/agui/notifications");
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode, "?from= is required");

        var items = await client.GetFromJsonAsync<JsonArray>("/agui/notifications?from=2000-01-01T00:00:00Z");
        Assert.IsNotNull(items);
        Assert.HasCount(2, items);
        Assert.AreEqual("first", (string?)items[0]!["text"], "oldest first");
        Assert.AreEqual("s1", (string?)items[0]!["sessionId"]);
        Assert.IsNotNull(items[0]!["id"]);
        Assert.AreEqual("r1", (string?)items[0]!["runId"]);
        Assert.AreEqual("schedule", (string?)items[0]!["kind"]);
        Assert.IsNotNull(items[0]!["at"]);

        // Both bounds arrive (the store's own tests cover what they include).
        var earlier = await client.GetFromJsonAsync<JsonArray>("/agui/notifications?from=2000-01-01T00:00:00Z&to=2001-01-01T00:00:00Z");
        Assert.IsEmpty(earlier!);
        var later = await client.GetFromJsonAsync<JsonArray>("/agui/notifications?from=2999-01-01T00:00:00Z");
        Assert.IsEmpty(later!);

        // The limit keeps the newest.
        var limited = await client.GetFromJsonAsync<JsonArray>("/agui/notifications?from=2000-01-01T00:00:00Z&limit=1");
        Assert.IsNotNull(limited);
        Assert.HasCount(1, limited);
        Assert.AreEqual("second", (string?)limited[0]!["text"]);
    }

    [TestMethod]
    public async Task Notify_WithoutThreads_SendsNoThreadNews()
    {
        _model.ReplyText("Hi.");
        using var client = AuthorizedClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/agui/notify");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));

        await RunAsync(client, "thread-quiet", "hi"); // a user thread's run, while the stream is open
        await _factory.Services.GetRequiredService<Notifier>().PublishAsync("s1", "r1", "schedule", "the last thing sent", timeout.Token);

        var seen = "";
        while (!seen.Contains("the last thing sent") && await reader.ReadLineAsync(timeout.Token) is { } line)
            seen += line + "\n";
        Assert.DoesNotContain("rockbot.thread", seen, "older clients read every custom event as a notification");
    }

    [TestMethod]
    public async Task Notify_WithThreads_SendsThreadNews_WithoutAnId_OnlyForUserThreads()
    {
        _model.ReplyText("Done.").ReplyText("Hi.");
        var store = _factory.Services.GetRequiredService<RockBot.Kernel.Store.KernelStore>();
        using var client = AuthorizedClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/agui/notify?threads=true");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));

        // A background run's session is not a thread: its events carry no news, however it ends.
        await store.GetOrCreateSessionAsync("run-news", SessionKinds.Run, "test");
        await store.EnqueueAsync("run-news", InputKinds.Task, "a task");
        _factory.Services.GetRequiredService<SessionRunner>().Wake("run-news");
        await WaitUntilAsync(async () =>
            (await store.GetSessionAsync("run-news"))!.OpenRun is null && !await store.HasPendingAsync("run-news"));

        await RunAsync(client, "thread-news", "hello"); // a user thread: its input and its end are news

        var news = await ReadThreadNewsAsync(reader, timeout.Token);
        CollectionAssert.AreEqual(new[] { "thread-news input", "thread-news end" }, news,
            "one when the run takes the input, one when it ends — and none for the run's session");
    }

    [TestMethod]
    public async Task TheNewEndpoints_WithoutTheToken_AreRefused()
    {
        using var client = _factory.CreateClient();

        using var put = await client.PutAsync("/agui/threads/any-thread/main", null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, put.StatusCode);
        using var clear = await client.DeleteAsync("/agui/threads/any-thread/main");
        Assert.AreEqual(HttpStatusCode.Unauthorized, clear.StatusCode);
        using var feed = await client.GetAsync("/agui/notifications?from=2000-01-01T00:00:00Z");
        Assert.AreEqual(HttpStatusCode.Unauthorized, feed.StatusCode);
    }

    /// <summary>Reads the stream's thread news until the user thread's run has reported twice.</summary>
    private static async Task<List<string>> ReadThreadNewsAsync(StreamReader reader, CancellationToken ct)
    {
        var news = new List<string>();
        string? id = null;
        while (news.Count < 2)
        {
            if (await reader.ReadLineAsync(ct) is not { } line)
                throw new AssertFailedException("The stream ended.");
            if (line.Length == 0)
                id = null; // a new event starts: its id, if any, comes before its data
            else if (line.StartsWith("id: ", StringComparison.Ordinal))
                id = line[4..];
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                var e = JsonNode.Parse(line[6..])!;
                if ((string?)e["name"] != "rockbot.thread")
                    continue;
                Assert.IsNull(id, "a thread news event carries no id, so Last-Event-ID stays the feed's");
                Assert.IsFalse(string.IsNullOrEmpty((string?)e["value"]!["runId"]));
                news.Add($"{e["value"]!["threadId"]} {e["value"]!["kind"]}");
            }
        }
        return news;
    }

    [TestMethod]
    public async Task Notify_ReplaysAfterLastEventId_ThenStreamsNewOnes()
    {
        var notifier = _factory.Services.GetRequiredService<Notifier>();
        await notifier.PublishAsync("s1", "r1", "schedule", "first", CancellationToken.None);
        await notifier.PublishAsync("s1", "r2", "schedule", "second", CancellationToken.None);
        using var client = AuthorizedClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var request = new HttpRequestMessage(HttpMethod.Get, "/agui/notify");
        request.Headers.Add("Last-Event-ID", "1");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        var replayed = await NextNotificationAsync(reader, timeout.Token);
        await notifier.PublishAsync("s1", "r3", "user", "third", CancellationToken.None);
        var live = await NextNotificationAsync(reader, timeout.Token);

        Assert.AreEqual("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual((2, "second"), replayed);
        Assert.AreEqual((3, "third"), live);
    }

    private static async Task<(long Id, string Text)> NextNotificationAsync(StreamReader reader, CancellationToken ct)
    {
        long id = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("id: ", StringComparison.Ordinal))
                id = long.Parse(line[4..]);
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                var e = JsonNode.Parse(line[6..])!;
                Assert.AreEqual("rockbot.notification", (string?)e["name"]);
                return (id, (string)e["value"]!["text"]!);
            }
        }
        throw new AssertFailedException("The stream ended.");
    }

    private static HttpClient Authorize(HttpClient client)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    private HttpClient AuthorizedClient() => Authorize(_factory.CreateClient());

    private static async Task RunPartsAsync(HttpClient client, string threadId, string[]? attachments, params JsonNode[] parts)
    {
        using var response = await client.PostAsync("/agui", Json(BodyWithParts(threadId, attachments, parts)));
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, body);
        StringAssert.Contains(body, "RUN_FINISHED");
    }

    private static async Task<string?> FirstMessageAsync(HttpClient client, string threadId) =>
        (string?)(await client.GetFromJsonAsync<JsonArray>($"/agui/threads/{threadId}/messages"))![0]!["text"];

    private static JsonObject BodyWithParts(string threadId, string[]? attachments, params JsonNode[] parts) => new()
    {
        ["threadId"] = threadId,
        ["runId"] = "r1",
        ["messages"] = new JsonArray(new JsonObject { ["id"] = "m1", ["role"] = "user", ["content"] = new JsonArray(parts) }),
        ["forwardedProps"] = new JsonObject { ["attachments"] = new JsonArray((attachments ?? []).Select(path => (JsonNode)path).ToArray()) },
    };

    private static StringContent Json(JsonObject body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static JsonObject TextPart(string text) => new() { ["type"] = "text", ["text"] = text };

    private static JsonObject Part(string type, JsonObject source) => new() { ["type"] = type, ["source"] = source };

    private static JsonObject MediaPart(string type, string mimeType, byte[] content, string? fileName = null)
    {
        var part = Part(type, new JsonObject { ["type"] = "data", ["value"] = Convert.ToBase64String(content), ["mimeType"] = mimeType });
        if (fileName is not null)
            part["metadata"] = new JsonObject { ["filename"] = fileName };
        return part;
    }

    /// <summary>Waits until the condition holds, up to 30 s; a run never settling fails the test.</summary>
    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!await condition())
            await Task.Delay(10, timeout.Token);
    }

    private async Task<string?> OpenRunOfAsync(string threadId) =>
        (await _factory.Services.GetRequiredService<RockBot.Kernel.Store.KernelStore>().GetSessionAsync(threadId))?.OpenRun;

    /// <summary>One thread out of <c>GET /agui/threads</c>, or null when the list doesn't carry it.</summary>
    private static async Task<JsonNode?> GetThreadAsync(HttpClient client, string threadId)
    {
        var list = await client.GetFromJsonAsync<JsonObject>("/agui/threads?limit=500");
        return list?["threads"]?.AsArray().FirstOrDefault(t => (string?)t!["id"] == threadId);
    }

    private static async Task<List<JsonNode>> RunAsync(HttpClient client, string threadId, string text, string? model = null, string[]? attachments = null)
    {
        using var response = await client.PostAsync("/agui", Body(threadId, text, model, attachments));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadAsStringAsync();
        return body.Split('\n')
            .Where(l => l.StartsWith("data: ", StringComparison.Ordinal))
            .Select(l => JsonNode.Parse(l["data: ".Length..])!)
            .ToList();
    }

    private static StringContent Body(string threadId, string text, string? model = null, string[]? attachments = null)
    {
        var forwardedProps = new JsonObject();
        if (model is not null)
            forwardedProps["model"] = model;
        if (attachments is not null)
            forwardedProps["attachments"] = new JsonArray(attachments.Select(path => (JsonNode)path).ToArray());
        return BodyWithProps(threadId, text, forwardedProps);
    }

    private static StringContent BodyWithProps(string threadId, string text, JsonObject forwardedProps)
    {
        var body = new JsonObject
        {
            ["threadId"] = threadId,
            ["runId"] = Guid.NewGuid().ToString("N"),
            ["messages"] = new JsonArray(new JsonObject { ["id"] = "m1", ["role"] = "user", ["content"] = text }),
            ["tools"] = new JsonArray(),
            ["context"] = new JsonArray(),
            ["state"] = new JsonObject(),
            ["forwardedProps"] = forwardedProps,
        };
        return new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
    }
}
