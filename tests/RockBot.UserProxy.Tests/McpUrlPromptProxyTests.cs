using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Messaging;
using RockBot.UserProxy.Blazor.Services;
using RockBot.UserProxy.ChatState;

namespace RockBot.UserProxy.Tests;

/// <summary>
/// #872: an MCP server's link reaches the Blazor chat as an Open card, its completion closes it,
/// the proxy hands the status to the frontend, and the link is never attached to a later message.
/// </summary>
[TestClass]
public sealed class McpUrlPromptProxyTests
{
    private const string Url = "https://login.example.test/takeover?token=one-time";

    private static AgentReply LinkReply(string id = "e1") => new()
    {
        Content = $"foragent needs you to finish a step in its browser: Sign in. Open: {Url}",
        SessionId = "blazor-session",
        AgentName = "mcp-bridge",
        IsFinal = true,
        MessageId = "m1",
        ContentType = McpUrlPrompt.ContentType,
        StructuredData = JsonSerializer.Serialize(new McpUrlPrompt
        {
            ElicitationId = id, Server = "foragent", Url = Url, Message = "Sign in.", Host = "login.example.test",
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
    };

    [TestMethod]
    public async Task Blazor_ShowsTheLinkAsACard_AndClosesItOnCompletion()
    {
        var chat = new ChatStateService();
        var frontend = new BlazorUserFrontend(chat);
        chat.Apply(new TurnStarted("turn"));

        await frontend.DisplayReplyAsync(LinkReply());

        var card = chat.State.Messages.Single(m => m.Category == MessageCategory.McpUrlPrompt);
        Assert.AreEqual(Url, card.UrlPrompt!.Url);
        Assert.AreEqual("login.example.test", card.UrlPrompt.Host);
        Assert.IsTrue(chat.IsBusy, "a link arrives mid-turn without ending it");

        await frontend.OnMcpUrlPromptStatusAsync(new McpUrlPromptStatus
        {
            SessionId = "blazor-session", ElicitationId = "e1", State = McpUrlPromptState.Completed,
        });

        Assert.IsTrue(chat.State.FindUrlPrompt("e1")!.UrlPromptCompleted);
    }

    [TestMethod]
    public void ALink_IsNeverAttachedToTheNextMessage()
    {
        var tracker = new RelatedReplyTracker();
        tracker.Record(LinkReply() with { SessionId = "scheduled" });

        var (message, _) = tracker.Stamp(new UserMessage
        {
            Content = "hi", SessionId = "blazor-session", UserId = "u",
        }, (_, _) => true);

        Assert.IsTrue(message.RelatedReplies is null or { Count: 0 }, "the model never sees the link");
    }

    [TestMethod]
    public async Task TheProxy_HandsTheStatusToTheFrontend()
    {
        var publisher = new TrackingPublisher();
        var subscriber = new StubSubscriber();
        var frontend = new StubUserFrontend();
        var options = new UserProxyOptions { ProxyId = "test-proxy" };
        var service = new UserProxyService(publisher, subscriber, frontend, options, NullLogger<UserProxyService>.Instance);
        await service.StartAsync(CancellationToken.None);
        try
        {
            var topic = $"{UserProxyTopics.UserResponse}.{options.AgentName}";
            await subscriber.GetHandlerForTopic(topic)!(new McpUrlPromptStatus
            {
                SessionId = "blazor-session", ElicitationId = "e1", State = McpUrlPromptState.Completed,
            }.ToEnvelope<McpUrlPromptStatus>(source: "bridge"), CancellationToken.None);

            for (var i = 0; i < 100 && frontend.UrlPromptStatuses.Count == 0; i++)
                await Task.Delay(10);
            Assert.AreEqual("e1", frontend.UrlPromptStatuses.Single().ElicitationId);
            Assert.AreEqual(0, frontend.DisplayedReplies.Count, "a status is not a chat message");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }
}
