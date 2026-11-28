extern alias fixture;

using System.Reflection;
using System.Text.Json;
using fixture::McpServer.ElicitationFixture.Tools;
using ModelContextProtocol.Server;
using RockBot.Messaging;
using RockBot.Tools.Mcp.Elicitation;
using RockBot.UserProxy;

namespace RockBot.Agent.Tests.McpBridge;

/// <summary>
/// URL-mode elicitation through the real bridge (#872): a server whose own policy allows links
/// gets URL support advertised, its link goes to the right session as an <see cref="McpUrlPrompt"/>
/// and its completion closes the card. The link never reaches the tool result, the model or the log.
/// </summary>
[TestClass]
public class UrlElicitationEndToEndTests
{
    private const string Topic = "user.response.test-agent";
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private const string Token = "fixture-one-time-token";

    private static IEnumerable<McpServerTool> FixtureTools() =>
        typeof(ElicitationFixtureTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .Select(m => McpServerTool.Create(m, target: null));

    private static Task<BridgeHarness> StartAsync(bool url, RockBot.Host.ISubagentSessionResolver? subagents = null) =>
        BridgeHarness.StartAsync(
            FixtureTools(),
            configure: e => e.Elicitation = new McpElicitationConfig { Mode = McpElicitationConfig.ModeAuto, Url = url },
            subagentSessions: subagents);

    private static List<AgentReply> Prompts(BridgeHarness harness) =>
        [.. harness.PublishedOn(Topic)
            .Where(e => e.MessageType == typeof(AgentReply).FullName)
            .Select(e => e.GetPayload<AgentReply>()!)
            .Where(r => r.ContentType == McpUrlPrompt.ContentType)];

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task UrlSupport_IsAdvertised_OnlyToAServerWhosePolicyAllowsIt()
    {
        await using (var allowed = await StartAsync(url: true))
            StringAssert.Contains((await allowed.InvokeAsync("client_elicitation", "{}")).Content, "url=True");

        await using var plain = await StartAsync(url: false);
        StringAssert.Contains((await plain.InvokeAsync("client_elicitation", "{}")).Content, "url=False");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AUserCall_SendsTheLinkToItsConversation_AndTheModelNeverSeesIt()
    {
        await using var harness = await StartAsync(url: true);

        var result = await harness.InvokeAsync("sign_in", """{"site":"example.com"}""", sessionId: "session/test");

        StringAssert.StartsWith(result.Content, "Signed in to example.com.");
        Assert.IsFalse(result.Content!.Contains(Token), $"the tool result holds no link: {result.Content}");
        StringAssert.Contains(result.Content, "login.fixture.invalid", "the model hears the host");

        var reply = Prompts(harness).Single();
        Assert.AreEqual("test", reply.SessionId, "the conversation behind the call");
        StringAssert.Contains(reply.Content, ElicitationFixtureTools.SignInUrl,
            "a client without the content type still shows the link");
        var prompt = JsonSerializer.Deserialize<McpUrlPrompt>(reply.StructuredData!, Json)!;
        Assert.AreEqual("fixture-sign-in", prompt.ElicitationId);
        Assert.AreEqual(BridgeHarness.ServerName, prompt.Server);
        Assert.AreEqual(ElicitationFixtureTools.SignInUrl, prompt.Url);
        Assert.AreEqual("login.fixture.invalid", prompt.Host);

        // The server reports the step done: the card closes.
        var status = (await harness.WaitForAsync(Topic, e => e.MessageType == typeof(McpUrlPromptStatus).FullName))
            .GetPayload<McpUrlPromptStatus>()!;
        Assert.AreEqual("test", status.SessionId);
        Assert.AreEqual("fixture-sign-in", status.ElicitationId);
        Assert.AreEqual(McpUrlPromptState.Completed, status.State);

        Assert.IsFalse(harness.BridgeLog.Any(l => l.Message.Contains(Token)), "the link is never logged");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task APatrolCall_SendsTheLinkToTheBackgroundTasksSession()
    {
        await using var harness = await StartAsync(url: true);

        await harness.InvokeAsync("sign_in", """{"site":"example.com"}""", sessionId: "patrol/linkedin-digest");

        Assert.AreEqual(RockBot.Host.WellKnownSessions.Scheduled, Prompts(harness).Single().SessionId);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task ASubagentCall_SendsTheLinkToItsPrimarysConversation()
    {
        var subagents = new McpHandbackEscalationTests.FakeSubagentSessions().Running("subagent/t1", "session/primary-chat");
        await using var harness = await StartAsync(url: true, subagents);

        await harness.InvokeAsync("sign_in", """{"site":"example.com"}""", sessionId: "subagent/t1");

        Assert.AreEqual("primary-chat", Prompts(harness).Single().SessionId);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task WithoutUrlInThePolicy_TheLinkIsDeclined_AndNothingReachesTheUser()
    {
        await using var harness = await StartAsync(url: false);

        var result = await harness.InvokeAsync("sign_in", """{"site":"example.com"}""", sessionId: "session/test");

        Assert.IsFalse(result.Content!.Contains("Signed in to example.com."), result.Content);
        Assert.AreEqual(0, Prompts(harness).Count);
    }
}
