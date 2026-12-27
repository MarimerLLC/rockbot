using System.Collections.Concurrent;
using System.Net;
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
/// Attaching files and the run's attachments (UI.5b): HostClient's way to the Host's upload
/// endpoint and the run's <c>forwardedProps.attachments</c>, against a fake Host (the Ui5aTests
/// pattern) — the multipart shape, the names and the token as app.js's submit has them, and the
/// Host's refusal words coming through as they are.
/// </summary>
[TestClass]
public sealed class Ui5bHostTests
{
    private const string Token = "ui-ui5b-test-token";

    private WebApplication _host = null!;
    private string _hostUrl = "";
    private WebApplicationFactory<Program> _ui = null!;
    private readonly ConcurrentQueue<string?> _authorizations = new();
    private readonly ConcurrentQueue<string> _uploadPartNames = new();   // the form field names, one per part
    private readonly ConcurrentQueue<string> _uploadFileNames = new();   // the files' own names, in order
    private readonly ConcurrentQueue<string> _uploadSizes = new();       // the files' lengths, in order
    private readonly ConcurrentQueue<string> _runBodies = new();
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
        _host.MapPost("/workspace/uploads", async (HttpContext context) =>
        {
            // The Host's own endpoint reads the form (src/RockBot.Host/WorkspaceEndpoints.cs):
            // one "file" part per file, each keeping its name; refusals are plain text.
            var form = await context.Request.ReadFormAsync();
            _uploadPartNames.Enqueue(string.Join(",", form.Files.Select(file => file.Name)));
            _uploadFileNames.Enqueue(string.Join(",", form.Files.Select(file => file.FileName)));
            _uploadSizes.Enqueue(string.Join(",", form.Files.Select(file => file.Length.ToString())));
            if (_refuseStatus != 0)
            {
                context.Response.StatusCode = _refuseStatus;
                await context.Response.WriteAsync(_refuseBody ?? "");
                return Results.Empty;
            }
            var stored = form.Files
                .Select((file, i) => new { path = $"inbox/uploads/u{i}/{file.FileName}", name = file.FileName, size = file.Length })
                .ToList();
            return Results.Json(new { files = stored });
        });
        _host.MapPost("/agui", async (HttpContext context) =>
        {
            _runBodies.Enqueue(await new StreamReader(context.Request.Body).ReadToEndAsync());
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync("data: {\"type\":\"RUN_FINISHED\",\"threadId\":\"main\",\"runId\":\"r1\"}\n\n");
            return Results.Empty;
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

    // ── HostClient.UploadAsync ───────────────────────────────────────────

    [TestMethod]
    public async Task Upload_OneFilePartPerFile_KeepingNamesSizesAndTheToken()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        var uploaded = await host.UploadAsync(
        [
            new UploadFile("notes.md", new MemoryStream("hello"u8.ToArray())),
            // A name the picker may carry beyond ASCII: the multipart encodes it, the Host's form
            // parser decodes it back, so the stored name is the picked one.
            new UploadFile("über-datei.png", new MemoryStream([1, 2, 3])),
        ]);

        Assert.AreEqual("notes.md,über-datei.png", _uploadFileNames.Single(), "the names arrive as picked");
        Assert.AreEqual("file,file", _uploadPartNames.Single(), "one part per file, each named \"file\" as app.js appends them");
        Assert.AreEqual("5,3", _uploadSizes.Single());
        Assert.IsTrue(_authorizations.All(a => a == $"Bearer {Token}"), "the upload goes with the token");

        Assert.HasCount(2, uploaded);
        Assert.AreEqual("inbox/uploads/u0/notes.md", uploaded[0].Path);
        Assert.AreEqual("notes.md", uploaded[0].Name);
        Assert.AreEqual(5, uploaded[0].Size);
        Assert.AreEqual("über-datei.png", uploaded[1].Name);
        Assert.AreEqual(3, uploaded[1].Size);
    }

    [TestMethod]
    public async Task Upload_NothingPicked_SendsNothing()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        Assert.IsEmpty(await host.UploadAsync([]));
        Assert.IsTrue(_uploadFileNames.IsEmpty, "the Host is not called for no files");
    }

    [TestMethod]
    public async Task Upload_AnOverCapFile_KeepsTheHostsReason()
    {
        // The upload endpoint refuses a file over its cap with 413 and its own words
        // (WorkspaceEndpoints.cs); app.js shows those words, so they come through as they are.
        var host = _ui.Services.GetRequiredService<HostClient>();
        _refuseStatus = 413;
        _refuseBody = "'big.png' is over the upload limit of 52428800 bytes.";
        var ex = await Assert.ThrowsExactlyAsync<HostRefusedException>(
            () => host.UploadAsync([new UploadFile("big.png", new MemoryStream([1]))]));
        Assert.AreEqual("'big.png' is over the upload limit of 52428800 bytes.", ex.Message);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, ex.StatusCode);
    }

    [TestMethod]
    public async Task Upload_ARefusalThatIsNotText_KeepsTheHostsReason()
    {
        // A refusal carrying a JSON problem's reason still shows the reason, as everywhere.
        var host = _ui.Services.GetRequiredService<HostClient>();
        _refuseStatus = 400;
        _refuseBody = """{"error":"The request carries no files."}""";
        var ex = await Assert.ThrowsExactlyAsync<HostRefusedException>(
            () => host.UploadAsync([new UploadFile("notes.md", new MemoryStream("hi"u8.ToArray()))]));
        Assert.AreEqual("The request carries no files.", ex.Message);
        Assert.AreEqual(HttpStatusCode.BadRequest, ex.StatusCode);
    }

    // ── HostClient.RunAsync's attachments ────────────────────────────────

    [TestMethod]
    public async Task Run_WithAttachments_SendsThemInForwardedProps()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        await foreach (var _ in host.RunAsync("main", "Look at this", "local", ["inbox/uploads/u0/notes.md"]))
        {
        }

        using var input = System.Text.Json.JsonDocument.Parse(_runBodies.Single());
        var props = input.RootElement.GetProperty("forwardedProps");
        Assert.AreEqual("local", props.GetProperty("model").GetString());
        CollectionAssert.AreEqual(
            new[] { "inbox/uploads/u0/notes.md" },
            props.GetProperty("attachments").EnumerateArray().Select(a => a.GetString()).ToArray());
    }

    [TestMethod]
    public async Task Run_WithoutAttachments_LeavesThemOut()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();

        await foreach (var _ in host.RunAsync("main", "Hello", "local"))
        {
        }
        using (var input = System.Text.Json.JsonDocument.Parse(_runBodies.Single()))
        {
            var props = input.RootElement.GetProperty("forwardedProps");
            Assert.AreEqual("local", props.GetProperty("model").GetString());
            Assert.IsFalse(props.TryGetProperty("attachments", out _), "no files, no attachments");
        }

        _runBodies.Clear();
        await foreach (var _ in host.RunAsync("main", "Hello", null, []))
        {
        }
        using (var input = System.Text.Json.JsonDocument.Parse(_runBodies.Single()))
        {
            var props = input.RootElement.GetProperty("forwardedProps");
            Assert.IsFalse(props.TryGetProperty("attachments", out _), "an empty list carries nothing");
            Assert.IsFalse(props.TryGetProperty("model", out _), "and no model either");
        }
    }
}

/// <summary>
/// The pure helpers behind UI.5b's page features: the transcript cache's trimming, the saved
/// responses' list operations and the Simple view's filtering — all as the v1 reference
/// (MarimerLLC/rockbot at ff6c5cc) and app.js have them.
/// </summary>
[TestClass]
public sealed class Ui5bHelperTests
{
    // ── TranscriptCache ──────────────────────────────────────────────────

    private static CachedMessage Msg(string role, string text, int minute = 0) =>
        new(role, text, new DateTimeOffset(2026, 12, 20, 12, minute, 0, TimeSpan.Zero));

    private static CachedThread Thread(string id, params CachedMessage[] messages) => new(id, messages);

    [TestMethod]
    public void Remember_NewestThreadFirst()
    {
        var cache = TranscriptCache.Remember([], "a", [Msg("user", "one")]);
        cache = TranscriptCache.Remember(cache, "b", [Msg("user", "two")]);
        CollectionAssert.AreEqual(new[] { "b", "a" }, cache.Select(t => t.ThreadId).ToArray());
    }

    [TestMethod]
    public void Remember_AThreadRememberedAgain_MovesToFrontWithItsNewMessages()
    {
        var cache = TranscriptCache.Remember([], "a", [Msg("user", "old")]);
        cache = TranscriptCache.Remember(cache, "b", [Msg("user", "two")]);
        cache = TranscriptCache.Remember(cache, "a", [Msg("user", "new")]);

        Assert.HasCount(2, cache);
        Assert.AreEqual("a", cache[0].ThreadId, "the thread remembered last is first");
        CollectionAssert.AreEqual(new[] { "new" }, cache[0].Messages.Select(m => m.Text).ToArray(), "with its new messages, not added to the old");
        Assert.AreEqual("b", cache[1].ThreadId);
    }

    [TestMethod]
    public void Remember_KeepsTheLastTwoHundredMessagesOfAThread()
    {
        var messages = Enumerable.Range(0, 250).Select(i => Msg("user", $"m{i}")).ToList();
        var cache = TranscriptCache.Remember([], "a", messages);

        Assert.HasCount(TranscriptCache.MaxMessagesPerThread, cache[0].Messages);
        Assert.AreEqual("m50", cache[0].Messages[0].Text, "the oldest go");
        Assert.AreEqual("m249", cache[0].Messages[^1].Text, "the newest stay, newest last");
    }

    [TestMethod]
    public void Remember_KeepsTheNewestTwentyThreads()
    {
        IReadOnlyList<CachedThread> cache = [];
        for (var i = 1; i <= 25; i++)
            cache = TranscriptCache.Remember(cache, $"t{i}", [Msg("user", $"m{i}")]);

        Assert.HasCount(TranscriptCache.MaxThreads, cache);
        CollectionAssert.AreEqual(
            Enumerable.Range(6, 20).Select(i => $"t{i}").Reverse().ToArray(),
            cache.Select(t => t.ThreadId).ToArray(),
            "the threads remembered last stay, newest first");
    }

    [TestMethod]
    public void Trim_UnderTheCaps_KeepsTheOrderTheStorageCarried()
    {
        var cache = TranscriptCache.Trim([Thread("b", Msg("user", "one")), Thread("a", Msg("user", "two"))]);
        CollectionAssert.AreEqual(new[] { "b", "a" }, cache.Select(t => t.ThreadId).ToArray());
    }

    // ── SavedResponses ───────────────────────────────────────────────────

    private static SavedResponse Saved(string id, string label = "", string text = "line one\nline two") =>
        new(id, label, text, "main", new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

    [TestMethod]
    public async Task Upload_SendsOldestFirst_AndKeepsOnlyWhatTheHostRefused()
    {
        var sent = new List<string>();
        var (waiting, error) = await SavedResponses.UploadAsync([Saved("c"), Saved("b"), Saved("a")], item =>
        {
            sent.Add(item.Id);
            return item.Id == "b" ? throw new HostRefusedException("no") : Task.CompletedTask;
        });
        CollectionAssert.AreEqual(new[] { "a", "b", "c" }, sent, "a refused one doesn't hold up the rest");
        CollectionAssert.AreEqual(new[] { "b" }, waiting.Select(s => s.Id).ToArray());
        Assert.AreEqual("no", error);
    }

    [TestMethod]
    public async Task Upload_HostUnreachable_StopsAndKeepsTheRest()
    {
        var sent = 0;
        var (waiting, error) = await SavedResponses.UploadAsync([Saved("c"), Saved("b"), Saved("a")], item =>
            ++sent == 2 ? throw new HttpRequestException("down") : Task.CompletedTask);
        Assert.AreEqual(2, sent);
        CollectionAssert.AreEqual(new[] { "c", "b" }, waiting.Select(s => s.Id).ToArray(), "only what the Host confirmed leaves");
        Assert.AreEqual("down", error);
    }

    [TestMethod]
    public void Merge_NewestFirst_OneInBothShowsOnce()
    {
        var newer = Saved("new") with { SavedAt = Saved("x").SavedAt.AddDays(1) };
        var list = SavedResponses.Merge([Saved("a")], [newer, Saved("a")]);
        CollectionAssert.AreEqual(new[] { "new", "a" }, list.Select(s => s.Id).ToArray());
    }

    [TestMethod]
    public void DisplayLabel_TheLabel_OrTheFirstLine()
    {
        Assert.AreEqual("My label", SavedResponses.DisplayLabel(Saved("a", label: "  My label  ")), "the label, trimmed");
        Assert.AreEqual("line one", SavedResponses.DisplayLabel(Saved("a")), "without one, the reply's first line");
        Assert.AreEqual("actual", SavedResponses.DisplayLabel(Saved("a", text: "\n\n  actual\nrest")), "leading blank lines are not the line");
        Assert.AreEqual("Saved response", SavedResponses.DisplayLabel(Saved("a", text: "  \n ")), "and nothing to show says so");
    }

    // ── StorageUser ──────────────────────────────────────────────────────

    [TestMethod]
    public void StorageUser_FromEmail_TheEmailOrAnonymous()
    {
        // UI.5b: the transcript cache and the saved responses are keyed by the signed-in user's
        // email, or "anonymous" when no one is signed in (auth off), so a different user on this
        // browser never sees them.
        Assert.AreEqual("anonymous", StorageUser.FromEmail(null), "no one signed in");
        Assert.AreEqual("anonymous", StorageUser.FromEmail("   "), "an empty email is no email");
        Assert.AreEqual("alice@example.com", StorageUser.FromEmail("alice@example.com"));
        Assert.AreEqual("alice@example.com", StorageUser.FromEmail("  Alice@Example.COM "), "trimmed and lowercased, as the allowlist compares emails");
    }

    // ── ChatVisibility ───────────────────────────────────────────────────

    private static Item Of(ItemKind kind) => new(kind, DateTimeOffset.UtcNow);

    [TestMethod]
    public void Visible_DetailedShowsEverything()
    {
        var items = new List<Item> { Of(ItemKind.User), Of(ItemKind.Tool), Of(ItemKind.Assistant), Of(ItemKind.Event), Of(ItemKind.Notice), Of(ItemKind.Error) };
        CollectionAssert.AreEqual(items, ChatVisibility.Visible(items, detailed: true).ToArray());
    }

    [TestMethod]
    public void Visible_SimpleHidesTheToolCardsAndTheEventLines()
    {
        // v1's ChatVisibility: Simple leaves the agent's working detail out — the tool cards and
        // the event lines — and shows what is meant for the person.
        var items = new List<Item> { Of(ItemKind.User), Of(ItemKind.Tool), Of(ItemKind.Assistant), Of(ItemKind.Event), Of(ItemKind.Notice), Of(ItemKind.Error) };
        CollectionAssert.AreEqual(
            new[] { ItemKind.User, ItemKind.Assistant, ItemKind.Notice, ItemKind.Error },
            ChatVisibility.Visible(items, detailed: false).Select(item => item.Kind).ToArray());
    }

    [TestMethod]
    public void Visible_NothingLoadedDrawsNothing() =>
        Assert.IsEmpty(ChatVisibility.Visible(null, detailed: true));
}
