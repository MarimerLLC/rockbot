namespace RockBot.Kernel.Tests;

/// <summary>The message text a run with attachments carries: the text with the files listed under it.</summary>
[TestClass]
public sealed class UserInputTests
{
    [TestMethod]
    public void WithNoPaths_TheTextIsUnchanged()
    {
        Assert.AreEqual("hi there", UserInput.WithAttachments("hi there", []));
        Assert.AreEqual("", UserInput.WithAttachments(null, []));
    }

    [TestMethod]
    public void WithPaths_TheTextIsFollowedByOneLinePerFile()
    {
        var result = UserInput.WithAttachments("  look  ", ["inbox/uploads/a1/report.pdf", "inbox/uploads/b2/scan.png"]);

        Assert.AreEqual("look\n\nattached: inbox/uploads/a1/report.pdf\nattached: inbox/uploads/b2/scan.png", result);
    }

    [TestMethod]
    public void WithNoText_JustTheLines()
    {
        Assert.AreEqual("attached: inbox/uploads/a1/report.pdf", UserInput.WithAttachments("", ["inbox/uploads/a1/report.pdf"]));
        Assert.AreEqual("attached: inbox/uploads/a1/report.pdf", UserInput.WithAttachments(null, ["inbox/uploads/a1/report.pdf"]));
        Assert.AreEqual("attached: inbox/uploads/a1/report.pdf\nattached: inbox/uploads/b2/scan.png",
            UserInput.WithAttachments("   ", ["inbox/uploads/a1/report.pdf", "inbox/uploads/b2/scan.png"]));
    }
}