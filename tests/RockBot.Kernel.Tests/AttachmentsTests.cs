using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Kernel.Store;
using RockBot.Kernel.Workspace;

namespace RockBot.Kernel.Tests;

/// <summary>Files kept for the model to look at: stored by id, put back in the prompt, pruned when compacted away.</summary>
[TestClass]
public sealed class AttachmentsTests
{
    [TestMethod]
    public async Task AnAttachment_ComesBackAsItWentIn()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        var bytes = VisionData.Png();

        var id = await fx.Store.SaveAttachmentAsync("s1", new ToolAttachment("image/png", bytes, 1_280, "inbox/a.png"));
        var loaded = await fx.Store.LoadAttachmentsAsync([id], withData: true);

        Assert.HasCount(1, loaded);
        Assert.AreEqual("image/png", loaded[0].MediaType);
        Assert.AreEqual(bytes.Length, loaded[0].Size);
        Assert.AreEqual(1_280, loaded[0].EstimatedTokens);
        CollectionAssert.AreEqual(bytes, loaded[0].Data);
        Assert.IsNull((await fx.Store.LoadAttachmentsAsync([id]))[0].Data, "the bytes come only when they are asked for");
    }

    [TestMethod]
    public async Task Compaction_KeepsWhatTheKeptMessagesStillReferTo()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        var old = await fx.Store.SaveAttachmentAsync("s1", new ToolAttachment("image/png", VisionData.Png(), 100, "inbox/a.png"));
        var recent = await fx.Store.SaveAttachmentAsync("s1", new ToolAttachment("image/png", VisionData.Gif(), 100, "inbox/b.png"));
        await fx.Store.AppendMessagesAsync("s1",
        [
            new ChatMessage(ChatRole.User, "look at a"),
            new ChatMessage(ChatRole.Tool, [VisionData.WithIds(new FunctionResultContent("c1", "[image inbox/a.png]"), [old])]),
            new ChatMessage(ChatRole.User, "and now b"),
            new ChatMessage(ChatRole.Tool, [VisionData.WithIds(new FunctionResultContent("c2", "[image inbox/b.png]"), [recent])]),
        ]);

        await fx.Store.CompactAsync("s1", 2, "The user looked at a chart.");

        var kept = await fx.Store.LoadAttachmentsAsync([old, recent], withData: true);
        Assert.HasCount(1, kept);
        Assert.AreEqual(recent, kept[0].Id);
        CollectionAssert.AreEqual(VisionData.Gif(), kept[0].Data);
    }

    [TestMethod]
    public async Task AFileTheModelCanLookAt_GoesBackToItOnTheNextCall()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "inbox/chart.png" }).ReplyText("Three bars.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["inbox/chart.png"] = VisionData.Png();
        using var fx = await ReadVisionTests.Fixture(model, sandbox, ModelInputs.Images).InitAsync();

        await fx.RunAsync("look at the chart");

        var sent = model.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        var parts = (IEnumerable<AIContent>)sent.Result!;
        Assert.AreEqual("[image inbox/chart.png, PNG, 1200x800, " + FileMedia.Size(VisionData.Png().Length) + ", attached]",
            ((TextContent)parts.First()).Text);
        CollectionAssert.AreEqual(VisionData.Png(), parts.OfType<DataContent>().Single().Data.ToArray());
    }

    [TestMethod]
    public async Task AChatThatChangedModel_IsToldWhatItMissed()
    {
        // The chart was looked at on a model that can see it; the next call is a model that cannot.
        var first = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "inbox/chart.png" }).ReplyText("Three bars.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["inbox/chart.png"] = VisionData.Png();
        using var looked = await ReadVisionTests.Fixture(first, sandbox, ModelInputs.Images).InitAsync();
        await looked.RunAsync("look at the chart");

        var next = new ScriptedChatClient().ReplyText("I cannot see it now.");
        using var second = await new KernelFixture(next, databasePath: looked.DatabasePath).InitAsync();
        await second.RunAsync("what did it look like?", model: "test");

        var sent = next.Requests.Single().SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.IsInstanceOfType<string>(sent.Result, "a model that cannot take the file gets one string, not a list");
        Assert.AreEqual(
            $"[image inbox/chart.png, PNG, 1200x800, {FileMedia.Size(VisionData.Png().Length)}, attached] " +
            "(An image was shown here to an earlier model; the current model can't see it.)",
            ToolResult.TextOf(sent));
    }

    [TestMethod]
    public async Task AChatThatChangedModel_IsToldWhatItMissed_OfAPdf()
    {
        var first = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "results/report.pdf" }).ReplyText("Four pages.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["results/report.pdf"] = VisionData.Pdf(pages: 2);
        sandbox.OnExec = _ => Task.FromResult(new ExecResult(0, false, "2\n", "", null, null));
        using var looked = await ReadVisionTests.Fixture(first, sandbox, ModelInputs.Pdfs).InitAsync();
        await looked.RunAsync("look at the report");

        var next = new ScriptedChatClient().ReplyText("I cannot read it now.");
        using var second = await new KernelFixture(next, databasePath: looked.DatabasePath).InitAsync();
        await second.RunAsync("what did it say?", model: "test");

        var sent = next.Requests.Single().SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        Assert.IsInstanceOfType<string>(sent.Result, "a model that cannot take the file gets one string, not a list");
        Assert.AreEqual(
            $"[pdf results/report.pdf, PDF, 2 pages, {FileMedia.Size(VisionData.Pdf(pages: 2).Length)}, attached] " +
            "(A PDF was shown here to an earlier model; the current model can't read it.)",
            ToolResult.TextOf(sent));
    }

    [TestMethod]
    public async Task TheEstimate_CountsAnAttachmentThePromptCarries()
    {
        // The prompt's tool results carry their files as parts; the ids stay with them, so the
        // estimate the loop makes of the prompt counts what the attachments are worth.
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "inbox/chart.png" }).ReplyText("Three bars.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["inbox/chart.png"] = VisionData.Png();
        using var fx = await ReadVisionTests.Fixture(model, sandbox, ModelInputs.Images).InitAsync();

        await fx.RunAsync("look at the chart");

        var (_, _, messages) = await fx.Loop.BuildAsync("s1", fx.Models.Find("test")!, [], CancellationToken.None);
        var compactor = new Compactor(fx.Store, fx.Options, NullLogger<Compactor>.Instance);

        Assert.AreEqual(Compactor.Estimate(messages) + 1_280,
            await compactor.EstimateAsync(messages, CancellationToken.None));
    }

    [TestMethod]
    public async Task EachRunLoadsAnAttachmentOnce()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "inbox/chart.png" }).ReplyText("Three bars.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["inbox/chart.png"] = VisionData.Png();
        using var fx = await ReadVisionTests.Fixture(model, sandbox, ModelInputs.Images).InitAsync();
        await fx.RunAsync("look at the chart");

        var entry = fx.Models.Find("test")!;
        var cache = new Dictionary<long, StoredAttachment>();
        var (_, _, first) = await fx.Loop.BuildAsync("s1", entry, cache, CancellationToken.None);
        CollectionAssert.AreEqual(VisionData.Png(), Shown(first));

        // What the database holds changes behind the run's back: the cache still serves what the
        // run loaded first, so the bytes are read once per run.
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = fx.DatabasePath }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE attachments SET bytes = X'00';";
        await command.ExecuteNonQueryAsync();

        var (_, _, second) = await fx.Loop.BuildAsync("s1", entry, cache, CancellationToken.None);
        CollectionAssert.AreEqual(VisionData.Png(), Shown(second));

        static byte[] Shown(List<ChatMessage> messages) => messages
            .SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .SelectMany(r => (IEnumerable<AIContent>)r.Result!).OfType<DataContent>().Single().Data.ToArray();
    }

    [TestMethod]
    public async Task Prune_LeavesAnAttachmentWhoseMessageIsNotStoredYet()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        var shown = await fx.Store.SaveAttachmentAsync("s1", new ToolAttachment("image/png", VisionData.Png(), 100, "inbox/a.png"));
        var fresh = await fx.Store.SaveAttachmentAsync("s1", new ToolAttachment("image/png", VisionData.Gif(), 100, "inbox/b.png"));
        await fx.Store.AppendMessagesAsync("s1",
        [
            new ChatMessage(ChatRole.User, "look at a"),
            new ChatMessage(ChatRole.Tool, [VisionData.WithIds(new FunctionResultContent("c1", "[image inbox/a.png]"), [shown])]),
        ]);
        // The tool step that saved 'fresh' has not stored its message yet; a compaction now must
        // not take it away.

        await fx.Store.CompactAsync("s1", 2, "The user looked at a chart.");

        var kept = await fx.Store.LoadAttachmentsAsync([shown, fresh], withData: true);
        Assert.HasCount(1, kept);
        Assert.AreEqual(fresh, kept[0].Id);
    }

    [TestMethod]
    public async Task TheCompactionTranscript_SaysWhatTheModelLookedAt()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        var id = await fx.Store.SaveAttachmentAsync("s1", new ToolAttachment("image/png", VisionData.Png(), 1_280, "inbox/a.png"));
        var history = new List<StoredMessage>
        {
            new(1, new ChatMessage(ChatRole.User, "look at it"), false, DateTimeOffset.UtcNow),
            new(2, new ChatMessage(ChatRole.Tool, [VisionData.WithIds(new FunctionResultContent("c1", "[image inbox/a.png]"), [id])]), false, DateTimeOffset.UtcNow),
        };

        var transcript = Compactor.Transcript(null, history, await Load(fx), 10_000);

        StringAssert.Contains(transcript, "(looked at image/png)");
    }

    private static async Task<Dictionary<long, StoredAttachment>> Load(KernelFixture fx) =>
        (await fx.Store.LoadAttachmentsAsync([1])).ToDictionary(a => a.Id);
}
