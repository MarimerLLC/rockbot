using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>
/// How the conversation picker groups and labels threads (the plain client's renderThreads does
/// the same): groups by kind — Chats, Schedules, Other agents, Operations — in that order, empty
/// groups left out and a kind the picker doesn't know last, and each option reading its name,
/// its model, its last activity in the browser's zone and whether it is working.
/// </summary>
[TestClass]
public sealed class ThreadListTextTests
{
    private static readonly DateTimeOffset When = new(2026, 12, 20, 13, 45, 0, TimeSpan.Zero);

    private static ThreadInfo Thread(string id, string kind = "user", string model = "strong",
        bool running = false, string? title = null) =>
        new(id, kind, model, When, When, running, title);

    [TestMethod]
    public void Group_KnownKinds_InTheOrderThePlainClientShowsThem()
    {
        var threads = new[]
        {
            Thread("o1", "operations"),
            Thread("s1", "schedule"),
            Thread("a1", "a2a"),
            Thread("u1"),
        };

        var groups = ThreadListText.Group(threads);

        CollectionAssert.AreEqual(
            new[] { "Chats", "Schedules", "Other agents", "Operations" },
            groups.Select(g => g.Label).ToArray(),
            "the groups come in the plain client's sidebar order, not the list's");
        CollectionAssert.AreEqual(new[] { "u1" }, groups[0].Threads.Select(t => t.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "s1" }, groups[1].Threads.Select(t => t.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "a1" }, groups[2].Threads.Select(t => t.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "o1" }, groups[3].Threads.Select(t => t.Id).ToArray());
    }

    [TestMethod]
    public void Group_KeepsTheListsOrder_WithinAGroup()
    {
        var threads = new[] { Thread("u2"), Thread("u1") };

        CollectionAssert.AreEqual(new[] { "u2", "u1" }, ThreadListText.Group(threads).Single().Threads.Select(t => t.Id).ToArray(),
            "the Host lists most recently active first; a group keeps that order");
    }

    [TestMethod]
    public void Group_EmptyGroups_AreLeftOut()
    {
        var threads = new[] { Thread("u1"), Thread("s1", "schedule") };

        CollectionAssert.AreEqual(new[] { "Chats", "Schedules" }, ThreadListText.Group(threads).Select(g => g.Label).ToArray(),
            "a list with no a2a or operations threads shows no empty groups for them");
        Assert.IsEmpty(ThreadListText.Group([]), "nothing to group leaves nothing to show");
    }

    [TestMethod]
    public void Group_UnknownKind_AGroupOfItsOwnLast_LabelledWithTheKind()
    {
        var threads = new[]
        {
            Thread("x1", "webhook"),
            Thread("u1"),
            Thread("x2", "webhook"),
        };

        var groups = ThreadListText.Group(threads);

        CollectionAssert.AreEqual(new[] { "Chats", "webhook" }, groups.Select(g => g.Label).ToArray(),
            "the known kinds keep their places; the unknown kind's group goes last");
        Assert.AreEqual("webhook", groups[^1].Label, "a kind the picker doesn't know is labelled with the kind itself");
        CollectionAssert.AreEqual(new[] { "x1", "x2" }, groups[^1].Threads.Select(t => t.Id).ToArray());
    }

    [TestMethod]
    public void Label_Name_Model_AndWorking()
    {
        var thread = Thread("t1", title: "Trip plan", running: true);

        Assert.AreEqual("Trip plan · strong · 12/20/26 1:45 PM · working", ThreadListText.Label(thread, TimeZoneInfo.Utc));
    }

    [TestMethod]
    public void Label_NoTitle_TheIdNamesIt_NoModel_TheNameAndTimeStand()
    {
        var thread = Thread("t1", model: "");

        Assert.AreEqual("t1 · 12/20/26 1:45 PM", ThreadListText.Label(thread, TimeZoneInfo.Utc),
            "a thread with no model reads its name and last activity, and one not running says no more");
    }

    [TestMethod]
    public void Label_TheTimeInTheZonesGiven()
    {
        var east = TimeZoneInfo.CreateCustomTimeZone("Test +2", TimeSpan.FromHours(2), "Test +2", "Test +2");
        var west = TimeZoneInfo.CreateCustomTimeZone("Test -5", TimeSpan.FromHours(-5), "Test -5", "Test -5");

        Assert.AreEqual("t1 · strong · 12/20/26 3:45 PM", ThreadListText.Label(Thread("t1"), east),
            "the browser's zone shifts the hour ahead of UTC");
        Assert.AreEqual("t1 · strong · 12/20/26 8:45 AM", ThreadListText.Label(Thread("t1"), west),
            "and behind it");
    }
}