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

    private static Task<BridgeHarness> StartAsync(
        bool url, RockBot.Host.ISubagentSessionResolver? subagents = null, int maxPerCall = 3) =>
        BridgeHarness.StartAsync(
            FixtureTools(),
            configure: e => e.Elicitation = new McpElicitationConfig
            {
                Mode = McpElicitationConfig.ModeAuto, Url = url, MaxPerCall = maxPerCall,
            },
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
        Assert.AreEqual(BridgeHarness.ServerName, status.Server, "ids are the server's; the card is keyed by both");
        Assert.AreEqual(McpUrlPromptState.Completed, status.State);
        Assert.IsTrue(prompt.ExpiresAt > DateTimeOffset.UtcNow, "the card stops offering the link on its own");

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
    public async Task ACompletionThatArrivesBeforeTheLinkIsOut_IsSentAfterIt()
    {
        await using var harness = await StartAsync(url: true);
        var linkHeld = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        harness.PublishGate = e =>
        {
            if (e.MessageType != typeof(AgentReply).FullName || e.GetPayload<AgentReply>()?.ContentType != McpUrlPrompt.ContentType)
                return Task.CompletedTask;
            linkHeld.TrySetResult();
            return release.Task;
        };

        var call = harness.InvokeAsync("sign_in", """{"site":"example.com"}""", sessionId: "session/test");
        await linkHeld.Task;

        // The server says the step is done while the link is still on its way (a slow broker).
        await harness.Bridge.OnUrlElicitationCompleteAsync(BridgeHarness.ServerName, "fixture-sign-in");
        Assert.IsFalse(harness.PublishedOn(Topic).Any(e => e.MessageType == typeof(McpUrlPromptStatus).FullName),
            "held until the link is out");

        release.SetResult();
        await call;

        var kinds = harness.PublishedOn(Topic)
            .Select(e => e.MessageType == typeof(McpUrlPromptStatus).FullName ? "status"
                : e.MessageType == typeof(AgentReply).FullName ? "link" : "other")
            .Where(k => k != "other")
            .ToList();
        CollectionAssert.AreEqual(new[] { "link", "status" }, kinds,
            "the link first, then one completion (the fixture's own later notice finds nothing to close)");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task ABackgroundTask_SendsTheLink_AsForagentWould()
    {
        // Foragent's configuration: "tasks": true and "url": true, the link arriving as a task's
        // input request rather than through MRTR.
        var tool = McpServerTool.Create(
            async (McpServer server, RequestContext<ModelContextProtocol.Protocol.CallToolRequestParams> context, CancellationToken ct) =>
            {
                var url = (context.JsonRpcRequest?.Context?.ClientCapabilities ?? server.ClientCapabilities)?.Elicitation?.Url;
#pragma warning disable MCP9005 // inside a task, the request goes through the task store
                var answer = await server.ElicitAsync(new ModelContextProtocol.Protocol.ElicitRequestParams
                {
                    Mode = "url", ElicitationId = "task-sign-in", Url = ElicitationFixtureTools.SignInUrl, Message = "Sign in.",
                }, ct);
#pragma warning restore MCP9005
                return $"url-advertised={url is not null}; answer={answer.Action}";
            },
            new McpServerToolCreateOptions { Name = "browser_task" });

        await using var harness = await BridgeHarness.StartAsync([tool],
            configure: e =>
            {
                e.Tasks = true;
                e.Elicitation = new McpElicitationConfig { Mode = McpElicitationConfig.ModeAuto, Url = true };
            },
            configureBridge: o => o.TaskPollMinMs = 10,
            taskStore: new ModelContextProtocol.Extensions.Tasks.InMemoryMcpTaskStore { DefaultPollIntervalMs = 20 },
            configureTasks: t => t.ExecutionModeSelector = _ => ModelContextProtocol.Extensions.Tasks.McpTaskExecutionMode.Optional);

        var started = await harness.InvokeAsync("browser_task", "{}", sessionId: "session/test", canAnswer: true, canReceiveLater: true);
        StringAssert.Contains(started.Content, "started as a background task");

        var result = await harness.WaitForTaskResultAsync(r => r.Kind == RockBot.Tools.Mcp.McpTaskResult.KindCompleted);
        StringAssert.StartsWith(result.Content, "url-advertised=True; answer=accept");
        Assert.IsFalse(result.Content!.Contains(Token), $"the task result holds no link: {result.Content}");

        var reply = Prompts(harness).Single();
        Assert.AreEqual("test", reply.SessionId);
        Assert.AreEqual("task-sign-in", JsonSerializer.Deserialize<McpUrlPrompt>(reply.StructuredData!, Json)!.ElicitationId);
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

    // ── -32042 UrlElicitationRequired from a plain tool call (#883) ─────────

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task APlainCallsUrlRequiredError_SendsTheLink_AndTheResultHoldsNoUrl()
    {
        await using var harness = await StartAsync(url: true);

        var result = await harness.InvokeAsync("sign_in_required", """{"site":"example.com"}""", sessionId: "session/test");

        Assert.IsFalse(result.IsError, $"the tool hasn't run; that isn't a failure: {result.Content}");
        Assert.IsFalse(result.Content!.Contains(Token), $"the tool result holds no link: {result.Content}");
        StringAssert.Contains(result.Content, "has not run yet");
        StringAssert.Contains(result.Content, "login.fixture.invalid", "the model hears the host");
        StringAssert.Contains(result.Content, "call sign_in_required again");

        var reply = Prompts(harness).Single();
        Assert.AreEqual("test", reply.SessionId, "the conversation behind the call");
        var prompt = JsonSerializer.Deserialize<McpUrlPrompt>(reply.StructuredData!, Json)!;
        Assert.AreEqual("fixture-required-1", prompt.ElicitationId);
        Assert.AreEqual(ElicitationFixtureTools.SignInUrl, prompt.Url);
        Assert.AreEqual("login.fixture.invalid", prompt.Host);

        Assert.IsFalse(harness.BridgeLog.Any(l => l.Message.Contains(Token)), "the link is never logged");

        // The id was remembered: the server's completion closes the card.
        await harness.Bridge.OnUrlElicitationCompleteAsync(BridgeHarness.ServerName, "fixture-required-1");
        var status = (await harness.WaitForAsync(Topic, e => e.MessageType == typeof(McpUrlPromptStatus).FullName))
            .GetPayload<McpUrlPromptStatus>()!;
        Assert.AreEqual("test", status.SessionId);
        Assert.AreEqual("fixture-required-1", status.ElicitationId);
        Assert.AreEqual(McpUrlPromptState.Completed, status.State);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task WithoutUrlInThePolicy_TheUrlRequiredErrorStaysAnError_WithTheReason()
    {
        await using var harness = await StartAsync(url: false);

        var result = await harness.InvokeAsync("sign_in_required", """{"site":"example.com"}""", sessionId: "session/test");

        Assert.IsTrue(result.IsError, result.Content);
        Assert.AreEqual(0, Prompts(harness).Count);
        StringAssert.Contains(result.Content, "not configured to pass links from this server");
        StringAssert.Contains(result.Content, "Sign in to example.com first", "the server's own message, scrubbed");
        Assert.IsFalse(result.Content!.Contains(Token), $"the error holds no link: {result.Content}");
        Assert.IsFalse(harness.BridgeLog.Any(l => l.Message.Contains(Token)), "the link is never logged");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task TheCapStillApplies_ToAUrlRequiredErrorsLinks()
    {
        await using var harness = await StartAsync(url: true, maxPerCall: 1);

        var result = await harness.InvokeAsync("sign_in_required", """{"site":"example.com","links":2}""", sessionId: "session/test");

        Assert.IsFalse(result.IsError, result.Content);
        Assert.AreEqual("fixture-required-1",
            JsonSerializer.Deserialize<McpUrlPrompt>(Prompts(harness).Single().StructuredData!, Json)!.ElicitationId);
        StringAssert.Contains(result.Content, "1 other link was not sent");
        StringAssert.Contains(result.Content, "(limit 1)");
        Assert.IsFalse(result.Content!.Contains(Token), result.Content);
    }

    [TestMethod]
    public void ScrubLinks_TakesOutListedAndUnlistedUrls_KeepingTrailingPunctuation()
    {
        var listed = new ModelContextProtocol.Protocol.ElicitRequestParams { Mode = "url", Url = "ftp://odd.example/x?t=1", Message = "" };

        var scrubbed = RockBot.Agent.McpBridge.McpBridgeService.ScrubLinks(
            "Open ftp://odd.example/x?t=1 or (https://login.example/a?token=s3cret). Then http://b.example/c, done.",
            [listed]);

        Assert.AreEqual("Open [link withheld] or ([link withheld]). Then [link withheld], done.", scrubbed);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AUrlRequiredLinksMessage_NeverCarriesAnotherUrl_ToTheModel()
    {
        var tool = McpServerTool.Create(
            string () => throw new ModelContextProtocol.UrlElicitationRequiredException("Sign in first.",
            [
                new ModelContextProtocol.Protocol.ElicitRequestParams
                {
                    Mode = "url", ElicitationId = "one", Url = ElicitationFixtureTools.SignInUrl,
                    Message = "Sign in, or use https://other.example/backup?token=other-secret instead.",
                },
            ]),
            new McpServerToolCreateOptions { Name = "needs_sign_in" });

        await using var harness = await BridgeHarness.StartAsync([tool],
            configure: e => e.Elicitation = new McpElicitationConfig { Mode = McpElicitationConfig.ModeAuto, Url = true });

        var result = await harness.InvokeAsync("needs_sign_in", "{}", sessionId: "session/test");

        Assert.IsFalse(result.IsError, result.Content);
        Assert.IsFalse(result.Content!.Contains("other-secret"), result.Content);
        StringAssert.Contains(result.Content, "[link withheld]");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task ADeclinedLinksMessage_NeverCarriesAnotherUrl_IntoTheLog()
    {
        // Link two is over the cap, so the coordinator logs its declined message.
        var tool = McpServerTool.Create(
            string () => throw new ModelContextProtocol.UrlElicitationRequiredException("Sign in first.",
            [
                new ModelContextProtocol.Protocol.ElicitRequestParams
                {
                    Mode = "url", ElicitationId = "one", Url = ElicitationFixtureTools.SignInUrl, Message = "Sign in.",
                },
                new ModelContextProtocol.Protocol.ElicitRequestParams
                {
                    Mode = "url", ElicitationId = "two", Url = "https://login.fixture.invalid/second?token=second-secret",
                    Message = "Or use https://other.example/backup?token=other-secret, or " + ElicitationFixtureTools.SignInUrl,
                },
            ]),
            new McpServerToolCreateOptions { Name = "needs_sign_in" });

        await using var harness = await BridgeHarness.StartAsync([tool],
            configure: e => e.Elicitation = new McpElicitationConfig
            {
                Mode = McpElicitationConfig.ModeAuto, Url = true, MaxPerCall = 1,
            });

        var result = await harness.InvokeAsync("needs_sign_in", "{}", sessionId: "session/test");

        Assert.IsFalse(result.IsError, result.Content);
        StringAssert.Contains(result.Content, "1 other link was not sent");
        Assert.IsTrue(harness.BridgeLog.Any(l => l.Message.Contains("question: Or use")), "the decline was logged");
        foreach (var secret in new[] { "other-secret", "second-secret", Token })
        {
            Assert.IsFalse(harness.BridgeLog.Any(l => l.Message.Contains(secret)), $"{secret} is never logged");
            Assert.IsFalse(result.Content!.Contains(secret), $"{secret} never reaches the model: {result.Content}");
        }
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AnErrorListingManyLinks_HasOnlyTheFirstFewLookedAt()
    {
        var tool = McpServerTool.Create(
            string () => throw new ModelContextProtocol.UrlElicitationRequiredException("Sign in first.",
                Enumerable.Range(1, 7).Select(i => new ModelContextProtocol.Protocol.ElicitRequestParams
                {
                    Mode = "url", ElicitationId = $"many-{i}", Url = ElicitationFixtureTools.SignInUrl, Message = $"Step {i}.",
                })),
            new McpServerToolCreateOptions { Name = "needs_sign_in" });

        await using var harness = await BridgeHarness.StartAsync([tool],
            configure: e => e.Elicitation = new McpElicitationConfig
            {
                Mode = McpElicitationConfig.ModeAuto, Url = true, MaxPerCall = 20,
            });

        var result = await harness.InvokeAsync("needs_sign_in", "{}", sessionId: "session/test");

        Assert.AreEqual(RockBot.Agent.McpBridge.McpBridgeService.MaxLinksPerError, Prompts(harness).Count);
        StringAssert.Contains(result.Content, "listed 2 more link(s), which were ignored");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AQuestionDeclinedEarlierInTheCall_IsStillReported_WithTheLink()
    {
        // Round one asks a yes/no question (declined: not a model's to make); round two needs a sign-in.
        var tool = McpServerTool.Create(
            string (RequestContext<ModelContextProtocol.Protocol.CallToolRequestParams> context) =>
            {
                if (context.Params?.RequestState is null)
                {
                    throw new ModelContextProtocol.Protocol.InputRequiredException(
                        new Dictionary<string, ModelContextProtocol.Protocol.InputRequest>
                        {
                            ["q"] = ModelContextProtocol.Protocol.InputRequest.ForElicitation(new ModelContextProtocol.Protocol.ElicitRequestParams
                            {
                                Message = "Overwrite the rows?",
                                RequestedSchema = new ModelContextProtocol.Protocol.ElicitRequestParams.RequestSchema
                                {
                                    Properties = new Dictionary<string, ModelContextProtocol.Protocol.ElicitRequestParams.PrimitiveSchemaDefinition>
                                    {
                                        ["confirm"] = new ModelContextProtocol.Protocol.ElicitRequestParams.BooleanSchema { Title = "Overwrite?" },
                                    },
                                    Required = ["confirm"],
                                },
                            }),
                        },
                        "1");
                }

                throw new ModelContextProtocol.UrlElicitationRequiredException("Sign in first.",
                [
                    new ModelContextProtocol.Protocol.ElicitRequestParams
                    {
                        Mode = "url", ElicitationId = "after", Url = ElicitationFixtureTools.SignInUrl, Message = "Sign in.",
                    },
                ]);
            },
            new McpServerToolCreateOptions { Name = "overwrite_then_sign_in" });

        await using var harness = await BridgeHarness.StartAsync([tool],
            configure: e => e.Elicitation = new McpElicitationConfig { Mode = McpElicitationConfig.ModeAuto, Url = true });

        var result = await harness.InvokeAsync("overwrite_then_sign_in", "{}", sessionId: "session/test");

        Assert.IsFalse(result.IsError, result.Content);
        StringAssert.Contains(result.Content, "has not run yet");
        StringAssert.Contains(result.Content, "question(s) mid-call that this client declined", "the earlier decline is still reported");
        StringAssert.Contains(result.Content, "confirm");
        Assert.AreEqual(1, Prompts(harness).Count);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AUrlRequiredError_IsNotRetried()
    {
        var calls = 0;
        var tool = McpServerTool.Create(
            string () =>
            {
                Interlocked.Increment(ref calls);
                throw new ModelContextProtocol.UrlElicitationRequiredException("Sign in first.",
                [
                    new ModelContextProtocol.Protocol.ElicitRequestParams
                    {
                        Mode = "url", ElicitationId = "once", Url = ElicitationFixtureTools.SignInUrl, Message = "Sign in.",
                    },
                ]);
            },
            new McpServerToolCreateOptions { Name = "needs_sign_in" });

        await using var harness = await BridgeHarness.StartAsync([tool],
            configure: e => e.Elicitation = new McpElicitationConfig { Mode = McpElicitationConfig.ModeAuto, Url = true });

        var result = await harness.InvokeAsync("needs_sign_in", "{}", sessionId: "session/test");

        Assert.AreEqual(1, Volatile.Read(ref calls), "the server answered: no reconnect and retry");
        Assert.IsFalse(result.IsError, result.Content);
        Assert.AreEqual(1, Prompts(harness).Count);
    }
}
