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
            $"This is a PDF ({FileMedia.Size(VisionData.Pdf(pages: 3).Length)}, 3 pages). The current model (test) can't read PDFs. " +
            "Switch to a model that can, or work with it another way (pdftotext in the shell takes its text out).",
            fx.Events.OfType<ToolCallFinished>().Single().Result);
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
