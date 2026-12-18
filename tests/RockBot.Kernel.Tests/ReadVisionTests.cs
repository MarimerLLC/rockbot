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
            "Switch to a model that can, or work with it another way (pdftotext in the shell takes its text out).",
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
    public async Task APdfPageCount_ComesFromPypdf_WhenTheSandboxAnswers()
    {
        // The file's bytes say 2 pages; pypdf in the sandbox says 7, object streams and all.
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "results/report.pdf" }).ReplyText("Seven pages.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["results/report.pdf"] = VisionData.Pdf(pages: 2);
        sandbox.OnExec = command => Task.FromResult(new ExecResult(0, false, "7\n", "", null, null));
        using var fx = await Fixture(model, sandbox, ModelInputs.Images | ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at the report");

        Assert.AreEqual($"[pdf results/report.pdf, PDF, 7 pages, {FileMedia.Size(VisionData.Pdf(pages: 2).Length)}, attached]",
            fx.Events.OfType<ToolCallFinished>().Single().Result);
        StringAssert.Contains(sandbox.Commands.Single(), "pypdf");
        var stored = (await fx.Store.GetMessagesAsync("s1")).Where(m => m.Message.Role == ChatRole.Tool)
            .SelectMany(m => m.Message.Contents).OfType<FunctionResultContent>().Single();
        var saved = await fx.Store.LoadAttachmentsAsync(ToolResult.AttachmentIds(stored));
        Assert.AreEqual(7 * 2_000, saved.Single().EstimatedTokens, "the estimate matches the pages reported");
    }

    [TestMethod]
    public async Task APdfPageCount_FallsBackToTheScan_WhenTheSandboxCannotAnswer()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "results/report.pdf" }).ReplyText("Three pages.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["results/report.pdf"] = VisionData.Pdf(pages: 3);
        sandbox.OnExec = _ => Task.FromResult(new ExecResult(1, false, "", "python3: no pypdf", null, null));
        using var fx = await Fixture(model, sandbox, ModelInputs.Images | ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at the report");

        Assert.AreEqual($"[pdf results/report.pdf, PDF, 3 pages, {FileMedia.Size(VisionData.Pdf(pages: 3).Length)}, attached]",
            fx.Events.OfType<ToolCallFinished>().Single().Result);
    }

    [TestMethod]
    public async Task APdfWithObjectStreams_CountsTheTree_WhenTheSandboxCannotAnswer()
    {
        // The pages are compressed away, so the byte scan has only the tree's /Count to read.
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "results/report.pdf" }).ReplyText("Five pages.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["results/report.pdf"] = VisionData.PdfObjectStreams(pages: 5);
        sandbox.OnExec = _ => Task.FromResult(new ExecResult(127, false, "", "python3: not found", null, null));
        using var fx = await Fixture(model, sandbox, ModelInputs.Images | ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at the report");

        Assert.AreEqual($"[pdf results/report.pdf, PDF, 5 pages, {FileMedia.Size(VisionData.PdfObjectStreams(pages: 5).Length)}, attached]",
            fx.Events.OfType<ToolCallFinished>().Single().Result);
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
            $"results/huge.pdf is a PDF of 150 pages, over the 100-page limit for sending one to you. " +
            "pypdf can split it into smaller files in the shell, and read those instead.",
            fx.Events.OfType<ToolCallFinished>().Single().Result);
        Assert.IsEmpty(await fx.Store.LoadAttachmentsAsync([1]));
    }

    [TestMethod]
    public async Task APdfOverItsCap_SaysTheSame_ForPdf()
    {
        var model = new ScriptedChatClient().CallTool("c1", "read", new() { ["path"] = "results/big.pdf" }).ReplyText("Too big.");
        var sandbox = new InMemorySandbox();
        sandbox.Binaries["results/big.pdf"] = VisionData.Pdf(fill: FileMedia.MaxPdfBytes);
        using var fx = await Fixture(model, sandbox, ModelInputs.Images | ModelInputs.Pdfs).InitAsync();

        await fx.RunAsync("look at it");

        Assert.AreEqual(
            $"results/big.pdf is a PDF of {FileMedia.Size(VisionData.Pdf(fill: FileMedia.MaxPdfBytes).Length)}, over the 8 MB limit " +
            "for sending one to you. pypdf can split it into smaller files " +
            "in the shell, and read that instead, or work with the file another way.",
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
