using System.Text.Json;
using AGUI.Abstractions;

namespace RockBot.UserProxy.AgUi.Tests;

/// <summary>
/// #872: an MCP server's link goes into the thread's open run as <c>CUSTOM rockbot.mcp_url</c>, or,
/// with no run open (or from a broadcast session), to the notify stream; its completion goes to the
/// notify stream as <c>rockbot.mcp_url_status</c>.
/// </summary>
[TestClass]
public sealed class McpUrlPromptRoutingTests
{
    private const string Phone = "phone";
    private const string Laptop = "laptop";

    private NotifyHub _hub = null!;
    private McpQuestionRegistry _registry = null!;
    private NotifySubscription _phone = null!;
    private NotifySubscription _laptop = null!;

    [TestInitialize]
    public void Init()
    {
        var options = new AgUiOptions();
        options.AllowedThreadIds.AddRange([Phone, Laptop]);
        _hub = new NotifyHub(options, TimeProvider.System, epoch: "e1");
        _registry = new McpQuestionRegistry(options, _hub);
        _phone = _hub.Subscribe(Phone, "e1-0")!;
        _laptop = _hub.Subscribe(Laptop, "e1-0")!;
    }

    [TestCleanup]
    public void Cleanup()
    {
        _phone.Dispose();
        _laptop.Dispose();
    }

    private static AgentReply Link(string sessionId = Phone) => new()
    {
        Content = "foragent needs you to finish a step in its browser: Sign in. Open: https://login.example.test/t",
        SessionId = sessionId,
        AgentName = "mcp-bridge",
        IsFinal = true,
        ContentType = McpUrlPrompt.ContentType,
        StructuredData = JsonSerializer.Serialize(new McpUrlPrompt
        {
            ElicitationId = "e1", Server = "foragent", Url = "https://login.example.test/t",
            Message = "Sign in.", Host = "login.example.test",
        }, TurnEventMapper.PayloadJson),
    };

    private static List<JsonElement> Customs(NotifySubscription subscription, string name)
    {
        var found = new List<JsonElement>();
        while (subscription.Reader.TryRead(out var frame))
        {
            var e = JsonDocument.Parse(frame.Json).RootElement.Clone();
            if (Sse.Str(e, "name") == name)
                found.Add(e.GetProperty("value"));
        }
        return found;
    }

    [TestMethod]
    public void WithNoRunOpen_TheLinkGoesToItsThreadsNotifyStream()
    {
        _registry.OnUrlPrompt(Link());

        var value = Customs(_phone, TurnEventMapper.CustomNames.McpUrl).Single();
        Assert.AreEqual("e1", value.GetProperty("prompt").GetProperty("elicitationId").GetString());
        StringAssert.Contains(value.GetProperty("text").GetString(), "https://login.example.test/t");
        Assert.AreEqual(0, Customs(_laptop, TurnEventMapper.CustomNames.McpUrl).Count, "another thread's link");
    }

    [TestMethod]
    [DataRow((int)QuestionMode.None)]
    [DataRow((int)QuestionMode.Custom)]
    [DataRow((int)QuestionMode.Interrupt)]
    public void WithARunOpen_TheLinkGoesIntoTheRun_WhateverItsQuestionMode(int mode)
    {
        var events = new List<BaseEvent>();
        var run = _registry.TryBeginRun(Phone, (QuestionMode)mode, new TurnEventEmitter(Phone, "run-1", events.Add), out _);
        Assert.IsNotNull(run);

        _registry.OnUrlPrompt(Link());

        var custom = events.OfType<CustomEvent>().Single();
        Assert.AreEqual(TurnEventMapper.CustomNames.McpUrl, custom.Name);
        Assert.AreEqual(0, Customs(_phone, TurnEventMapper.CustomNames.McpUrl).Count, "not twice");
    }

    [TestMethod]
    public void ALinkFromABackgroundRun_GoesToEveryThread()
    {
        _registry.OnUrlPrompt(Link(sessionId: "scheduled"));

        Assert.AreEqual(1, Customs(_phone, TurnEventMapper.CustomNames.McpUrl).Count);
        Assert.AreEqual(1, Customs(_laptop, TurnEventMapper.CustomNames.McpUrl).Count);
    }

    [TestMethod]
    public async Task TheFrontend_SendsTheStatus_ToTheNotifyStream()
    {
        var frontend = new AgUiUserFrontend(_hub, _registry,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgUiUserFrontend>.Instance);

        await frontend.OnMcpUrlPromptStatusAsync(new McpUrlPromptStatus
        {
            SessionId = Phone, ElicitationId = "e1", State = McpUrlPromptState.Completed,
        });

        var value = Customs(_phone, TurnEventMapper.CustomNames.McpUrlStatus).Single();
        Assert.AreEqual("completed", value.GetProperty("state").GetString());
    }

    [TestMethod]
    public async Task TheFrontend_RoutesALinkReply_ThroughTheRegistry_NotAsAPlainReply()
    {
        var frontend = new AgUiUserFrontend(_hub, _registry,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgUiUserFrontend>.Instance);

        await frontend.DisplayReplyAsync(Link());

        Assert.AreEqual(1, Customs(_phone, TurnEventMapper.CustomNames.McpUrl).Count);
    }
}
