namespace RockBot.Agent.Tests;

/// <summary>#872: the browser-task starter guide is seeded and says what the agent must not get wrong.</summary>
[TestClass]
public class BrowserTaskSkillProviderTests
{
    [TestMethod]
    public void TheGuide_IsNamedForTheStarterSkillStore()
    {
        // StarterSkillService seeds every registered IToolSkillProvider under its Name (covered in
        // RockBot.Host.Tests); Program.cs registers this one.
        var provider = new BrowserTaskSkillProvider();

        Assert.AreEqual("browser-task", provider.Name);
        StringAssert.Contains(provider.Summary, "browser_task");
        StringAssert.StartsWith(provider.GetDocument().TrimStart(), "# Browser Tasks Guide");
    }

    [TestMethod]
    [DataRow("foragent://credentials")]
    [DataRow("mcp_read_resource")]
    [DataRow("allowedHosts")]
    [DataRow("sessionRef")]
    [DataRow("web_browse")]
    [DataRow("Never ask for the password")]
    public void TheGuide_CoversWhatTheAgentMustKnow(string text)
    {
        StringAssert.Contains(new BrowserTaskSkillProvider().GetDocument(), text);
    }
}
