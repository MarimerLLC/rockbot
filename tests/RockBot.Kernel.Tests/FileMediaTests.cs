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
        Assert.IsNull(FileMedia.Dimensions("jpeg", VisionData.Jpeg()));
    }

    [TestMethod]
    public void Estimate_CountsPixelsAndPages_NotTheBase64()
    {
        // 1,200 by 800 pixels is worth 1,280 tokens; a bigger image stops at the cap.
        Assert.AreEqual(1_280, FileMedia.Estimate("image/png", VisionData.Png()));
        Assert.AreEqual(1_600, FileMedia.Estimate("image/png", VisionData.Png(width: 10_000, height: 10_000)));
        Assert.AreEqual(1_600, FileMedia.Estimate("image/jpeg", VisionData.Jpeg()));
        Assert.AreEqual(2_000, FileMedia.Estimate(FileMedia.PdfMediaType, VisionData.Pdf(pages: 1)));
        Assert.AreEqual(6_000, FileMedia.Estimate(FileMedia.PdfMediaType, VisionData.Pdf(pages: 3)));
    }

    [TestMethod]
    public void Pages_CountThePageObjects_NotTheTreeOfThem()
    {
        Assert.AreEqual(1, FileMedia.PageCount(VisionData.Pdf(pages: 1)));
        Assert.AreEqual(4, FileMedia.PageCount(VisionData.Pdf(pages: 4)));
        Assert.AreEqual(1, FileMedia.PageCount(Encoding.ASCII.GetBytes("%PDF-1.7\nnothing to count\n")));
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
}
