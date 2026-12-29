using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Kernel.Store;
using RockBot.Kernel.Workspace;

namespace RockBot.Kernel.Tests;

[TestClass]
public sealed class FileMediaTests
{
    [TestMethod]
    public void Kind_IsToldByTheFirstBytes_NotByTheName()
    {
        Assert.AreEqual("png", FileMedia.Kind(VisionData.Png()));
        Assert.AreEqual("jpeg", FileMedia.Kind(VisionData.Jpeg()));
        Assert.AreEqual("gif", FileMedia.Kind(VisionData.Gif()));
        Assert.AreEqual("webp", FileMedia.Kind(VisionData.Webp()));
        Assert.AreEqual("pdf", FileMedia.Kind(VisionData.Pdf()));
        Assert.IsNull(FileMedia.Kind(Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'></svg>")));
        Assert.IsNull(FileMedia.Kind([]));
    }

    [TestMethod]
    public void Kind_NeedsEnoughBytes_ToSAY()
    {
        // A file shorter than a signature cannot be one of them.
        Assert.IsNull(FileMedia.Kind([0x89, 0x50]));
        Assert.IsNull(FileMedia.Kind([0x25, 0x50, 0x44, 0x46]));
    }

    [TestMethod]
    public void Dimensions_ComeFromTheHeader_WhenTheyAreEasyToRead()
    {
        Assert.AreEqual((1200, 800), FileMedia.Dimensions("png", VisionData.Png()));
        Assert.AreEqual((320, 200), FileMedia.Dimensions("gif", VisionData.Gif()));
        Assert.AreEqual((640, 480), FileMedia.Dimensions("webp", VisionData.Webp()));
        Assert.AreEqual((1200, 800), FileMedia.Dimensions("jpeg", VisionData.Jpeg()));
        Assert.AreEqual((9_000, 600), FileMedia.Dimensions("jpeg", VisionData.Jpeg(width: 9_000, height: 600)));
    }

    [TestMethod]
    public void JpegDimensions_NeedAWellFormedSegment_ToSAY()
    {
        // A truncated SOF, a JPEG with no SOF before the end, or one that lost sync: no size.
        Assert.IsNull(FileMedia.Dimensions("jpeg", [0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x05, 0x08, 0x01, 0x02]));
        Assert.IsNull(FileMedia.Dimensions("jpeg", [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, 0xFF, 0xD9]));
        Assert.IsNull(FileMedia.Dimensions("jpeg", [0xFF, 0xD8, 0x00, 0x01]));
    }

    [TestMethod]
    public void Estimate_CountsPixelsAndPages_NotTheBase64()
    {
        // 1,200 by 800 pixels is worth 1,280 tokens; a bigger image stops at the cap.
        Assert.AreEqual(1_280, FileMedia.Estimate("image/png", VisionData.Png()));
        Assert.AreEqual(1_600, FileMedia.Estimate("image/png", VisionData.Png(width: 10_000, height: 10_000)));
        Assert.AreEqual(1_280, FileMedia.Estimate("image/jpeg", VisionData.Jpeg()));
        Assert.AreEqual(2_000, FileMedia.Estimate(FileMedia.PdfMediaType, VisionData.Pdf(pages: 1)));
        Assert.AreEqual(6_000, FileMedia.Estimate(FileMedia.PdfMediaType, VisionData.Pdf(pages: 3)));
        // A page count known beyond the bytes (pypdf's) is what counts.
        Assert.AreEqual(14_000, FileMedia.Estimate(FileMedia.PdfMediaType, VisionData.Pdf(pages: 2), pages: 7));
    }

    [TestMethod]
    public void Pages_CountThePageObjects_NotTheTreeOfThem()
    {
        Assert.AreEqual(1, FileMedia.PageCount(VisionData.Pdf(pages: 1)));
        Assert.AreEqual(4, FileMedia.PageCount(VisionData.Pdf(pages: 4)));
        Assert.AreEqual(1, FileMedia.PageCount(Encoding.ASCII.GetBytes("%PDF-1.7\nnothing to count\n")));
    }

    [TestMethod]
    public void Pages_FallBackToTheTreeCount_WhenThePagesAreCompressed()
    {
        // A PDF 1.5 and later can hold its pages in object streams: the scan sees no page object,
        // so the tree's /Count is what there is to count.
        Assert.AreEqual(5, FileMedia.PageCount(VisionData.PdfObjectStreams(pages: 5)));
        Assert.AreEqual(1, FileMedia.PageCount(VisionData.PdfObjectStreams(pages: 1)));
        // The larger of the two counts wins.
        Assert.AreEqual(9, FileMedia.PageCount(VisionData.Pdf(pages: 9)
            .Concat(VisionData.PdfObjectStreams(pages: 9)).ToArray()));
    }

    [TestMethod]
    public async Task Estimate_CountsAnAttachmentByWhatItIsWorth()
    {
        using var fx = await new KernelFixture().InitAsync();
        await fx.Store.GetOrCreateSessionAsync("s1", "user", "test");
        var id = await fx.Store.SaveAttachmentAsync("s1", new ToolAttachment("image/png", VisionData.Png(), 1_280, "inbox/a.png"));
        var message = new ChatMessage(ChatRole.Tool,
            [VisionData.WithIds(new FunctionResultContent("c1", "[image inbox/a.png, PNG, 1200x800, 64 KB, attached]"), [id])]);

        var without = Compactor.Estimate(message);
        var with = await new Compactor(fx.Store, fx.Options, NullLogger<Compactor>.Instance).EstimateAsync([message], CancellationToken.None);

        Assert.AreEqual(without + 1_280, with);
    }

    [TestMethod]
    [DataRow("7", "7")]
    [DataRow("12-14", "12-14")]
    [DataRow(" 9, 2-3 ,3-4,", "2-4,9")]
    [DataRow("18-99", "18-20")]
    public void Pages_AreReadInOrderAndOnce_AndStopAtTheLastPage(string text, string expected) =>
        Assert.AreEqual(expected, FileMedia.Ranges(FileMedia.Pages(text, count: 20)));

    [TestMethod]
    [DataRow("0", "not a page")]
    [DataRow("5-2", "not a page")]
    [DataRow("1-2-3", "not a page")]
    [DataRow("-4", "not a page")]
    [DataRow("all", "not a page")]
    [DataRow("21-30", "There is no page 21: the PDF has 20 pages")]
    [DataRow(",", "No pages were named")]
    public void Pages_ThatNameNone_SayWhatIsWrong(string text, string expected) =>
        StringAssert.Contains(Assert.ThrowsExactly<SandboxException>(() => FileMedia.Pages(text, count: 20)).Message, expected);

    [TestMethod]
    [DataRow(262_144, 32)]
    [DataRow(200_000, 25)]
    [DataRow(4_000, 1)]
    [DataRow(1_000_000, FileMedia.MaxPdfPages)]
    public void MostPages_IsAQuarterOfTheContext_WithinThePageLimit(int window, int expected) =>
        Assert.AreEqual(expected, FileMedia.MostPages(new ModelEntry("m", new ScriptedChatClient(), window)));
}
