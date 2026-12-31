using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>
/// The feed's way to the Host (the ChatPageTests' fake-Host pattern): what it parses and skips,
/// where it resumes and what it carries — plus the pure helpers behind the badge and the event
/// messages in history.
/// </summary>
[TestClass]
public sealed class FeedTests
{
    private const string Token = "ui-feed-test-token";
    private WebApplication _host = null!;
    private string _hostUrl = "";
    private WebApplicationFactory<Program> _ui = null!;
    private readonly ConcurrentQueue<string?> _queries = new();
    private readonly ConcurrentQueue<string?> _authorizations = new();
    private volatile string? _feed; // null: the one notification below; else these frames
    private volatile int _notifyStatus; // 0: the feed as usual; else the status to answer with

    [TestInitialize]
    public async Task Init()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _host = builder.Build();
        _host.Use(async (context, next) =>
        {
            _authorizations.Enqueue(context.Request.Headers.Authorization.ToString());
            await next();
        });
        _host.MapGet("/agui/notify", async (HttpContext context, long? after) =>
        {
            _queries.Enqueue(context.Request.QueryString.Value);
            if (_notifyStatus != 0)
            {
                context.Response.StatusCode = _notifyStatus;
                return Results.Empty;
            }
            context.Response.ContentType = "text/event-stream";
            if (_feed is { } frames)
            {
                await context.Response.WriteAsync(frames);
                await context.Response.Body.FlushAsync();
                await Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { });
                return Results.Empty;
            }
            // One feed notification, then events that aren't the feed's: only the first is an item.
            const string feedEvent = """
                {"type":"CUSTOM","name":"rockbot.notification","value":{"id":7,"sessionId":"schedule-1","runId":"r1","kind":"schedule","text":"The report is ready.","at":"2026-12-20T10:00:00Z"}}
                """;
            const string otherCustom = """
                {"type":"CUSTOM","name":"rockbot.something_else","value":{}}
                """;
            const string textEvent = """
                {"type":"TEXT_MESSAGE_CONTENT","delta":"x"}
                """;
            await context.Response.WriteAsync($"id: 7\ndata: {feedEvent}\n\n");
            await context.Response.WriteAsync($"data: {otherCustom}\n\n");
            await context.Response.WriteAsync($"data: {textEvent}\n\n");
            return Results.Empty;
        });
        await _host.StartAsync();
        _hostUrl = _host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

        _ui = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Host:Url", _hostUrl);
            b.UseSetting("Host:AccessToken", Token);
        });
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _ui.DisposeAsync();
        await _host.DisposeAsync();
    }

    [TestMethod]
    public async Task FollowNotifications_ParsesTheFeed_SkipsOtherEvents_SendsAfterAndToken()
    {
        var host = _ui.Services.GetRequiredService<HostClient>();
        var notifications = new List<Notification>();
        var opened = false;
        await foreach (var n in host.FollowNotificationsAsync(3, onStreamOpen: () => opened = true))
            notifications.Add(n);

        Assert.IsTrue(opened, "the stream opened");
        Assert.HasCount(1, notifications, "only rockbot.notification events are feed items");
        Assert.AreEqual(7L, notifications[0].Id);
        Assert.AreEqual("schedule-1", notifications[0].SessionId);
        Assert.AreEqual("r1", notifications[0].RunId);
        Assert.AreEqual("schedule", notifications[0].Kind);
        Assert.AreEqual("The report is ready.", notifications[0].Text);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero), notifications[0].At);

        Assert.IsTrue(_queries.TryDequeue(out var query));
        StringAssert.Contains(query, "after=3");
        Assert.IsTrue(_authorizations.TryDequeue(out var auth));
        Assert.AreEqual($"Bearer {Token}", auth);
    }

    [TestMethod]
    [DataRow(401)]
    [DataRow(403)]
    public async Task FollowNotifications_ARefusal_IsTheHostsReasonAndStatus(int status)
    {
        _notifyStatus = status;
        var host = _ui.Services.GetRequiredService<HostClient>();
        var ex = await Assert.ThrowsExactlyAsync<HostRefusedException>(async () =>
        {
            await foreach (var _ in host.FollowNotificationsAsync(0)) { }
        });
        Assert.AreEqual((HttpStatusCode)status, ex.StatusCode);
        StringAssert.Contains(ex.Message, ((int)status).ToString());
    }

    [TestMethod]
    public async Task FeedService_Start_ReplaysFromFiftyBeforeTheReadPoint_NotFromTheLastSeen()
    {
        using var scope = _ui.Services.CreateScope();
        using var feed = scope.ServiceProvider.GetRequiredService<FeedService>();
        // The reader last saw 100 but read only 90: the replay starts at 40, not at 50, so the
        // ten unread between the two replay and count.
        feed.Start(lastSeenId: 100, readId: 90);

        // The loop flies to the Host on its own thread; wait for its request.
        string? query = null;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (query is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
            _queries.TryDequeue(out query);
        }
        StringAssert.Contains(query, "after=40");
        Assert.AreEqual(100L, feed.LastSeenId, "what is remembered stays the newer of the two");
    }

    private static string Frame(long id, string session) =>
        $$$"""data: {"type":"CUSTOM","name":"rockbot.notification","value":{"id":{{{id}}},"sessionId":"{{{session}}}","runId":"r","kind":"user","text":"t","at":"2026-12-20T10:00:00Z"}}""" + "\n\n";

    private async Task<FeedService> FeedWithAsync(IServiceScope scope, params (long Id, string Session)[] items)
    {
        _feed = string.Concat(items.Select(i => Frame(i.Id, i.Session)));
        var feed = scope.ServiceProvider.GetRequiredService<FeedService>();
        feed.Start(0, 0);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (feed.Notifications.Count < items.Length && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.HasCount(items.Length, feed.Notifications);
        return feed;
    }

    [TestMethod]
    public async Task MarkRead_OfTheOpenThread_LeavesTheOtherSessionsUnread()
    {
        using var scope = _ui.Services.CreateScope();
        using var feed = await FeedWithAsync(scope, (1, "main"), (2, "schedule-1"), (3, "main"));

        Assert.IsTrue(feed.MarkRead(n => n.SessionId == "main"));
        Assert.AreEqual(1, feed.UnreadCount, "only the schedule's is still unread");
        Assert.AreEqual(1L, feed.ReadId, "the read point stays before the unread one, so a reload still counts it");

        Assert.IsFalse(feed.MarkRead(n => n.SessionId == "main"), "nothing new");
        Assert.IsTrue(feed.MarkRead(n => n.SessionId == "schedule-1"));
        Assert.AreEqual(0, feed.UnreadCount);
        Assert.AreEqual(3L, feed.ReadId);
    }

    [TestMethod]
    public async Task MarkRead_OfEverything_TakesInWhatWasReadInTheThread()
    {
        using var scope = _ui.Services.CreateScope();
        using var feed = await FeedWithAsync(scope, (1, "schedule-1"), (2, "main"));

        Assert.IsFalse(feed.MarkRead(n => n.SessionId == "main"), "the older one is unread, so the read point stays");
        Assert.AreEqual(1, feed.UnreadCount);
        Assert.IsTrue(feed.MarkRead());
        Assert.AreEqual(0, feed.UnreadCount);
        Assert.AreEqual(2L, feed.ReadId);
    }

    [TestMethod]
    public void EventMessage_SplitsTheEventTheSessionTook()
    {
        Assert.AreEqual(new EventMessage("schedule", "The report is ready."),
            EventMessage.Parse("[Event: schedule]\nThe report is ready."));
        // The newline after the bracket is optional, and only one goes.
        Assert.AreEqual(new EventMessage("watch", "tick"), EventMessage.Parse("[Event: watch]tick"));
        Assert.AreEqual(new EventMessage("run", "\nstill body"), EventMessage.Parse("[Event: run]\n\nstill body"));
    }

    [TestMethod]
    [DataRow("plain words")]
    [DataRow("[Event: ]nothing")]          // no kind
    [DataRow("[Event: no closing bracket")] // unterminated
    [DataRow("")]
    public void EventMessage_WhatIsNotAnEvent_StaysTheUsersOwn(string text) =>
        Assert.IsNull(EventMessage.Parse(text));

    [TestMethod]
    public void CountUnread_CountsWhatCameAfterTheReadPoint()
    {
        var feed = new[] { Notif(5), Notif(3), Notif(1) }; // newest first, as the feed keeps it
        Assert.AreEqual(2, FeedService.CountUnread(feed, 2));
        Assert.AreEqual(3, FeedService.CountUnread(feed, 0));
        Assert.AreEqual(0, FeedService.CountUnread(feed, 5));
    }

    private static Notification Notif(long id) =>
        new(id, "schedule-1", "r1", "schedule", "t", DateTimeOffset.UtcNow);
}
