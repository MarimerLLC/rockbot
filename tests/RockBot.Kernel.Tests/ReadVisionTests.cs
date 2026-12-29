using Microsoft.Extensions.AI;
using RockBot.Kernel.Workspace;

namespace RockBot.Kernel.Tests;

/// <summary>What <c>read</c> returns for an image or a PDF, and what it says when it cannot send one.</summary>
[TestClass]
public sealed class ReadVisionTests
{
    [TestMethod]
    public async Task AnImageTheModelCanSee_GoesBackToItAsItsBytes()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "inbox/chart.png" }).ReplyText("Three bars.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["inbox/chart.png"] = VisionData.Png();
        using var fx = await Fixture(model, sandbox, ModelInputs.Images | ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at the chart");

        var result = fx.Events.OfType<ToolCallFinished>().Single().Result;
        Assert.AreEqual($"[image inbox/chart.png, PNG, 1200x800, {FileMedia.Size(VisionData.Png().Length)}, attached]", result);
        var sent = model.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        var parts = (IEnumerable<AIContent>)sent.Result!;
        Assert.HasCount(1, parts.OfType<DataContent>());
        var image = parts.OfType<DataContent>().Single();
        Assert.AreEqual("image/png", image.MediaType);
        CollectionAssert.AreEqual(VisionData.Png(), image.Data.ToArray());
    }

    [TestMethod]
    public async Task AStoredResultHoldsTextAndIds_NotTheBytes()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "results/report.pdf" }).ReplyText("Four pages.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["results/report.pdf"] = VisionData.Pdf(pages: 4);
        sandbox.OnExec = _ => Task.FromResult(new ExecResult(0, false, "4\n", "", null, null));
        using var fx = await Fixture(model, sandbox, ModelInputs.Images | ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at the report");

        var stored = (await fx.Store.GetMessagesAsync("s1")).Where(m => m.Message.Role == ChatRole.Tool)
            .SelectMany(m => m.Message.Contents).OfType<FunctionResultContent>().Single();
        Assert.AreEqual($"[pdf results/report.pdf, PDF, 4 pages, {FileMedia.Size(VisionData.Pdf(pages: 4).Length)}, attached]", ToolResult.TextOf(stored));
        Assert.HasCount(1, ToolResult.AttachmentIds(stored));
        var saved = await fx.Store.LoadAttachmentsAsync(ToolResult.AttachmentIds(stored), withData: true);
        CollectionAssert.AreEqual(VisionData.Pdf(pages: 4), saved.Single().Data);
        Assert.AreEqual(FileMedia.PdfMediaType, saved.Single().MediaType);
        Assert.AreEqual(4 * 2_000, saved.Single().EstimatedTokens);
    }

    [TestMethod]
    public async Task ATextOnlyModel_IsToldItCannotSeeTheImage()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "inbox/chart.png" }).ReplyText("I cannot see it.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["inbox/chart.png"] = VisionData.Png();
        using var fx = await Fixture(model, sandbox, ModelInputs.None).InitAsync();

        await fx.RunAsync("look at the chart");

        Assert.AreEqual(
            $"This is a PNG image ({FileMedia.Size(VisionData.Png().Length)}). The current model (test) can't see images. " +
            "Switch to a model that can, or work with it another way.",
            fx.Events.OfType<ToolCallFinished>().Single().Result);
        Assert.IsEmpty(await fx.Store.LoadAttachmentsAsync([1]));
    }

    [TestMethod]
    public async Task ATextOnlyModel_IsToldItCannotReadThePdf()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "results/report.pdf" }).ReplyText("I cannot read it.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["results/report.pdf"] = VisionData.Pdf(pages: 3);
        using var fx = await Fixture(model, sandbox, ModelInputs.Images).InitAsync();

        await fx.RunAsync("look at the report");

        Assert.AreEqual(
            $"This is a PDF ({FileMedia.Size(VisionData.Pdf(pages: 3).Length)}, unknown number of pages). " +
            "The current model (test) can't read PDFs. " +
            "Switch to a model that can, or work with it another way (pypdf in the shell takes its text out).",
            fx.Events.OfType<ToolCallFinished>().Single().Result);
        Assert.IsEmpty(sandbox.Commands, "nothing is loaded for a model that cannot be shown it");
    }

    [TestMethod]
    public async Task AJpeg_GoesBackWithTheSizeItsHeaderHolds()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "inbox/photo.jpg" }).ReplyText("A beach.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["inbox/photo.jpg"] = VisionData.Jpeg();
        using var fx = await Fixture(model, sandbox, ModelInputs.Images | ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at the photo");

        Assert.AreEqual($"[image inbox/photo.jpg, JPEG, 1200x800, {FileMedia.Size(VisionData.Jpeg().Length)}, attached]",
            fx.Events.OfType<ToolCallFinished>().Single().Result);
    }

    [TestMethod]
    public async Task AJpegTooWideForTheModel_IsNotAttached()
    {
        // The Claude API refuses an image over 8,000 pixels on a side, and a JPEG only shows its
        // size further in, so the whole file is walked to its SOF segment.
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "inbox/wide.jpg" }).ReplyText("Too wide.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["inbox/wide.jpg"] = VisionData.Jpeg(width: 9_000, height: 600);
        using var fx = await Fixture(model, sandbox, ModelInputs.Images).InitAsync();

        await fx.RunAsync("look at it");

        StringAssert.StartsWith(fx.Events.OfType<ToolCallFinished>().Single().Result,
            "inbox/wide.jpg is a JPEG image of 9000x600 pixels, over the 8000-pixel limit");
        Assert.IsEmpty(await fx.Store.LoadAttachmentsAsync([1]));
    }

    [TestMethod]
    public async Task AnImageOverTheCap_SaysHowBigItIs_AndHowToMakeOneThatFits()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "inbox/huge.png" }).ReplyText("Too big.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["inbox/huge.png"] = VisionData.Png(fill: FileMedia.MaxImageBytes);
        using var fx = await Fixture(model, sandbox, ModelInputs.Images | ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at it");

        Assert.AreEqual(
            $"inbox/huge.png is a PNG image of {FileMedia.Size(VisionData.Png(fill: FileMedia.MaxImageBytes).Length)}, over the 5 MB limit " +
            "for sending one to you. Pillow can make a smaller copy " +
            "in the shell, and read that instead, or work with the file another way.",
            fx.Events.OfType<ToolCallFinished>().Single().Result);
    }

    [TestMethod]
    public async Task AnImageTooWideForTheModel_IsNotAttached()
    {
        // The Claude API refuses an image over 8,000 pixels on a side, and the refused result would
        // stay in the history, failing every later call.
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "inbox/wide.png" }).ReplyText("Too wide.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["inbox/wide.png"] = VisionData.Png(width: 9_000, height: 600);
        using var fx = await Fixture(model, sandbox, ModelInputs.Images).InitAsync();

        await fx.RunAsync("look at it");

        StringAssert.StartsWith(fx.Events.OfType<ToolCallFinished>().Single().Result,
            "inbox/wide.png is a PNG image of 9000x600 pixels, over the 8000-pixel limit");
        Assert.IsEmpty(await fx.Store.LoadAttachmentsAsync([1]));
    }

    [TestMethod]
    public async Task APdfPageCount_ComesFromPdfium_InTheSandbox()
    {
        // The file's bytes say 2 pages; pdfium in the sandbox says 7.
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "results/report.pdf" }).ReplyText("Seven pages.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["results/report.pdf"] = VisionData.Pdf(pages: 2);
        sandbox.OnExec = command => Task.FromResult(new ExecResult(0, false, "7\n", "", null, null));
        using var fx = await Fixture(model, sandbox, ModelInputs.Images | ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at the report");

        Assert.AreEqual($"[pdf results/report.pdf, PDF, 7 pages, {FileMedia.Size(VisionData.Pdf(pages: 2).Length)}, attached]",
            fx.Events.OfType<ToolCallFinished>().Single().Result);
        StringAssert.Contains(sandbox.Commands.Single(), "pypdfium2");
        var stored = (await fx.Store.GetMessagesAsync("s1")).Where(m => m.Message.Role == ChatRole.Tool)
            .SelectMany(m => m.Message.Contents).OfType<FunctionResultContent>().Single();
        var saved = await fx.Store.LoadAttachmentsAsync(ToolResult.AttachmentIds(stored));
        Assert.AreEqual(7 * 2_000, saved.Single().EstimatedTokens, "the estimate matches the pages reported");
    }

    [TestMethod]
    public async Task APdfOverItsPageLimit_IsNotAttached()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "results/huge.pdf" }).ReplyText("Too long.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["results/huge.pdf"] = VisionData.Pdf(pages: 2);
        sandbox.OnExec = _ => Task.FromResult(new ExecResult(0, false, "150\n", "", null, null));
        using var fx = await Fixture(model, sandbox, ModelInputs.Images | ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at it");

        Assert.AreEqual(
            "results/huge.pdf is a PDF of 150 pages, and you can look at 12 at a time. Read part of it with pages, such as 1-12. " +
            "In the shell, pypdf finds the pages with the words you want, and pypdfium2 can draw small pictures of many " +
            "pages on one sheet, to find a chart or figure that the text doesn't show.",
            fx.Events.OfType<ToolCallFinished>().Single().Result);
        Assert.IsEmpty(await fx.Store.LoadAttachmentsAsync([1]));
    }

    [TestMethod]
    [DataRow(12, true)]
    [DataRow(13, false)]
    public async Task AWholePdf_IsAttached_OnlyWhenItFitsItsShareOfTheContext(int pages, bool attached)
    {
        // A quarter of the fixture's 100,000 tokens, at 2,000 a page.
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "results/report.pdf" }).ReplyText("Done.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["results/report.pdf"] = VisionData.Pdf(pages: pages);
        sandbox.OnExec = _ => Task.FromResult(new ExecResult(0, false, $"{pages}\n", "", null, null));
        using var fx = await Fixture(model, sandbox, ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at the report");

        Assert.HasCount(attached ? 1 : 0, await fx.Store.LoadAttachmentsAsync([1]));
    }

    [TestMethod]
    public async Task PagesOfAPdf_GoBackAsAPdfOfTheirOwn()
    {
        var model = new ScriptedChatClient()
            .CallTool("c1", "read", new() { ["path"] = "results/long.pdf", ["pages"] = "88-90, 3" }).ReplyText("A chart.");
        var part = VisionData.Pdf(pages: 4);
        var sandbox = PagesSandbox(count: 95, part);
        // Over the limit whole, which doesn't matter: only the part is sent.
        sandbox.Binaries["results/long.pdf"] = VisionData.Pdf(fill: FileMedia.MaxPdfBytes);
        using var fx = await Fixture(model, sandbox, ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at page 88");

        Assert.AreEqual($"[pdf results/long.pdf, PDF, pages 3,88-90 of 95, {FileMedia.Size(part.Length)}, attached]",
            fx.Events.OfType<ToolCallFinished>().Single().Result);
        var saved = (await fx.Store.LoadAttachmentsAsync([1], withData: true)).Single();
        CollectionAssert.AreEqual(part, saved.Data);
        Assert.AreEqual(4 * 2_000, saved.EstimatedTokens);
        StringAssert.EndsWith(sandbox.Commands[1], " 3,88,89,90");
        StringAssert.StartsWith(sandbox.Commands[^1], "rm -f .out/pages-", "the part is not left in the workspace");
    }

    [TestMethod]
    public async Task MorePagesThanTheModelShouldTakeAtOnce_AreNotAttached()
    {
        var model = new ScriptedChatClient()
            .CallTool("c1", "read", new() { ["path"] = "results/long.pdf", ["pages"] = "1-40" }).ReplyText("Too many.");
        var sandbox = PagesSandbox(count: 95, VisionData.Pdf());
        sandbox.Binaries["results/long.pdf"] = VisionData.Pdf(pages: 95);
        using var fx = await Fixture(model, sandbox, ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at it");

        StringAssert.StartsWith(fx.Events.OfType<ToolCallFinished>().Single().Result,
            "That is 40 of the 95 pages of results/long.pdf, and you can look at 12 at a time.");
        Assert.IsEmpty(await fx.Store.LoadAttachmentsAsync([1]));
    }

    [TestMethod]
    public async Task PagesThatCannotBeTakenOut_SayWhy()
    {
        var model = new ScriptedChatClient()
            .CallTool("c1", "read", new() { ["path"] = "results/bad.pdf", ["pages"] = "2" }).ReplyText("It failed.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["results/bad.pdf"] = VisionData.Pdf(pages: 5);
        sandbox.OnExec = command => Task.FromResult(command.Contains("import_pages", StringComparison.Ordinal)
            ? new ExecResult(1, false, "", "Traceback\nPdfiumError: broken xref\n", null, null)
            : new ExecResult(0, false, "5\n", "", null, null));
        using var fx = await Fixture(model, sandbox, ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at page 2");

        StringAssert.Contains(fx.Events.OfType<ToolCallFinished>().Single().Result,
            "Could not take those pages out of 'results/bad.pdf': PdfiumError: broken xref");
    }

    [TestMethod]
    [DataRow(1, false, "PdfiumError: Incorrect password error", "PdfiumError: Incorrect password error")]
    [DataRow(null, true, "", "it took too long.")]
    public async Task APdfThatCannotBeOpened_IsNotAttached_AndSaysWhy(int? exitCode, bool timedOut, string stderr, string reason)
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "results/locked.pdf" }).ReplyText("Locked.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["results/locked.pdf"] = VisionData.Pdf(pages: 3);
        sandbox.OnExec = _ => Task.FromResult(new ExecResult(exitCode, timedOut, "", stderr, null, null));
        using var fx = await Fixture(model, sandbox, ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at it");

        StringAssert.EndsWith(fx.Events.OfType<ToolCallFinished>().Single().Result, $"Could not open the PDF 'results/locked.pdf': {reason}");
        Assert.IsEmpty(await fx.Store.LoadAttachmentsAsync([1]));
    }

    [TestMethod]
    public async Task TheReadsOfOneStep_ShareItsPages()
    {
        // Their results are one message, which a compaction can't split, so together they stay in the limit.
        FunctionCallContent Read(string id, string pages) =>
            new(id, "read", new Dictionary<string, object?> { ["path"] = "results/long.pdf", ["pages"] = pages });
        var model = new ScriptedChatClient()
            .Reply(Read("c1", "1-8"), Read("c2", "9-16"), Read("c3", "17-24"))
            .CallTool("c4", "read", new() { ["path"] = "results/long.pdf", ["pages"] = "9-16" })
            .ReplyText("Done.");
        var sandbox = PagesSandbox(count: 95, VisionData.Pdf());
        sandbox.Binaries["results/long.pdf"] = VisionData.Pdf(pages: 95);
        using var fx = await Fixture(model, sandbox, ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at it all");

        var results = fx.Events.OfType<ToolCallFinished>().ToList();
        Assert.HasCount(1, results.Take(3).Where(r => r.Result.EndsWith("attached]", StringComparison.Ordinal)));
        Assert.HasCount(2, results.Take(3).Where(r => r.Result.StartsWith("Not read: ", StringComparison.Ordinal)));
        StringAssert.EndsWith(results[3].Result, "attached]", "the next step has its own allowance");
    }

    /// <summary>A sandbox that counts <paramref name="count"/> pages and takes out <paramref name="part"/>.</summary>
    private static InMemorySandbox PagesSandbox(int count, byte[] part)
    {
        var sandbox = new InMemorySandbox();
        sandbox.OnExec = command =>
        {
            if (System.Text.RegularExpressions.Regex.Match(command, @"\.out/pages-\w+\.pdf") is { Success: true } match)
            {
                if (command.StartsWith("rm", StringComparison.Ordinal))
                    sandbox.Binaries.TryRemove(match.Value, out _);
                else
                    sandbox.Binaries[match.Value] = part;
            }
            return Task.FromResult(new ExecResult(0, false, $"{count}\n", "", null, null));
        };
        return sandbox;
    }

    [TestMethod]
    public async Task APdfOverItsCap_SaysTheSame_ForPdf()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "results/big.pdf" }).ReplyText("Too big.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["results/big.pdf"] = VisionData.Pdf(fill: FileMedia.MaxPdfBytes);
        sandbox.OnExec = _ => Task.FromResult(new ExecResult(0, false, "9\n", "", null, null));
        using var fx = await Fixture(model, sandbox, ModelInputs.Images | ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at it");

        Assert.AreEqual(
            "results/big.pdf is a PDF of 9 pages, over the 8 MB limit for sending to you. Read fewer pages at a time with pages, " +
            "or render them to smaller images with pypdfium2 in the shell and read those.",
            fx.Events.OfType<ToolCallFinished>().Single().Result);
    }

    [TestMethod]
    public async Task TextKeepsComingBackAsNumberedLines()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "notes.md" }).ReplyText("Done.");
        var sandbox = new InMemorySandbox();
        sandbox.Files["notes.md"] = "one\ntwo\n";
        using var fx = await Fixture(model, sandbox, ModelInputs.Images | ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("read the note");

        Assert.AreEqual("     1\tone\n     2\ttwo", fx.Events.OfType<ToolCallFinished>().Single().Result);
    }

    [TestMethod]
    public async Task ATextFileNamedLikeAnImage_IsText()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "notes.png" }).ReplyText("Done.");
        var sandbox = new InMemorySandbox();
        sandbox.Files["notes.png"] = "not a picture\n";
        using var fx = await Fixture(model, sandbox, ModelInputs.Images).InitAsync();

        await fx.RunAsync("read it");

        Assert.AreEqual("     1\tnot a picture", fx.Events.OfType<ToolCallFinished>().Single().Result);
    }

    [TestMethod]
    public async Task AnEmptyFile_SaysItIsEmpty()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "empty.png" }).ReplyText("Done.");
        var sandbox = new InMemorySandbox();
        sandbox.Files["empty.png"] = "";
        using var fx = await Fixture(model, sandbox, ModelInputs.Images).InitAsync();

        await fx.RunAsync("read it");

        Assert.AreEqual("(empty.png is empty)", fx.Events.OfType<ToolCallFinished>().Single().Result);
    }

    /// <summary>A kernel on the alias <c>test</c> with a sandbox and a model that can look at what the tools return.</summary>
    internal static KernelFixture Fixture(ScriptedChatClient model, InMemorySandbox sandbox, ModelInputs inputs)
    {
        var models = new ModelCatalog([new ModelEntry("test", model, 100_000, Inputs: inputs)]);
        return new KernelFixture(model, WorkspaceTools.Create(sandbox, models), models: models, sandbox: sandbox);
    }
}
