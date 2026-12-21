using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>
/// Which conversation the chat page opens (the plain client's start does the same): the thread this
/// browser last had open while the Host's list still carries it as a user thread, else the newest
/// user thread, else a new conversation.
/// </summary>
[TestClass]
public sealed class ThreadChoiceTests
{
    private static ThreadInfo Thread(string id, string kind = "user", DateTimeOffset? lastActivity = null) =>
        new(id, kind, "strong", DateTimeOffset.UtcNow, lastActivity ?? DateTimeOffset.UtcNow, false);

    [TestMethod]
    public void Choose_TheRememberedThread_WhenTheHostStillCarriesIt()
    {
        var now = DateTimeOffset.UtcNow;
        var threads = new[] { Thread("newer", lastActivity: now), Thread("older", lastActivity: now.AddHours(-2)) };

        Assert.AreEqual("older", ThreadChoice.Choose(threads, "older"), "the remembered thread opens even when a newer one exists");
    }

    [TestMethod]
    public void Choose_RememberedThreadGone_TheNewestUserThread()
    {
        var now = DateTimeOffset.UtcNow;
        var threads = new[] { Thread("newer", lastActivity: now), Thread("older", lastActivity: now.AddHours(-2)) };

        Assert.AreEqual("newer", ThreadChoice.Choose(threads, "gone"), "a thread the Host no longer has falls back to the newest user thread");
    }

    [TestMethod]
    public void Choose_RememberedThreadNotAUserThread_TheNewestUserThread()
    {
        var now = DateTimeOffset.UtcNow;
        var threads = new[]
        {
            Thread("newer", lastActivity: now),
            Thread("s1", "schedule", lastActivity: now.AddHours(-1)),
        };

        Assert.AreEqual(
            "newer", ThreadChoice.Choose(threads, "s1"),
            "a remembered schedule thread is not the reader's conversation to reopen: the newest user thread is");
    }

    [TestMethod]
    public void Choose_NoRememberedThread_TheNewestUserThread()
    {
        var threads = new[] { Thread("only") };

        Assert.AreEqual("only", ThreadChoice.Choose(threads, null), "a fresh browser opens the newest user thread");
        Assert.AreEqual("only", ThreadChoice.Choose(threads, "  "), "and a blank remembered id is no remembered id");
    }

    [TestMethod]
    public void Choose_OnlyNonUserThreads_ANewConversation()
    {
        var threads = new[] { Thread("s1", "schedule"), Thread("a1", "a2a"), Thread("o1", "operations") };

        Assert.IsNull(ThreadChoice.Choose(threads, null), "nothing of the user's to open");
        Assert.IsNull(ThreadChoice.Choose(threads, "gone"), "and nothing remembered to open either");
    }

    [TestMethod]
    public void Choose_EmptyList_ANewConversation() =>
        Assert.IsNull(ThreadChoice.Choose([], null), "the first conversation the deployment ever sees is a new one");

    [TestMethod]
    public void Choose_Newest_ByLastActivity_NotByListOrder()
    {
        var now = DateTimeOffset.UtcNow;
        // The Host lists most recently active first; a stale order must not win over the times.
        var threads = new[]
        {
            Thread("stale", lastActivity: now.AddHours(-5)),
            Thread("newest", lastActivity: now),
            Thread("middle", lastActivity: now.AddHours(-1)),
        };

        Assert.AreEqual("newest", ThreadChoice.Choose(threads, null));
    }

    [TestMethod]
    public void Choose_EqualLastActivity_KeepsTheListsOrder()
    {
        var now = DateTimeOffset.UtcNow;
        var threads = new[] { Thread("first", lastActivity: now), Thread("second", lastActivity: now) };

        Assert.AreEqual("first", ThreadChoice.Choose(threads, null), "the Host lists newest first; a tie keeps that order");
    }

    [TestMethod]
    public void NewThreadId_TheFormsNewConversationsCarry() =>
        // The same web-YYYY-MM-DD-hex id NewThreadAsync's new conversation carries.
        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(
            ThreadChoice.NewThreadId(), @"^web-\d{4}-\d{2}-\d{2}-[0-9a-f]{8}$"));
}