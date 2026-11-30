namespace RockBot.Host.Tests;

/// <summary>
/// #880: the approval audit to rule suggestions. Counting is deterministic: final outcome per
/// action, grouped by tool, target and origin, judged against the rules in force.
/// </summary>
[TestClass]
public sealed class ActionRuleSuggestionAnalyzerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromDays(14);
    private static readonly DateTimeOffset Since = Now - Window;
    private static readonly ActionRuleSuggestionAnalyzer.Thresholds Defaults = new();

    internal static ActionGateAuditRecord Line(string id, string @event, DateTimeOffset at,
        string tool = "complete_task", string target = "todo", string origin = "user-turn",
        string? session = "blazor-session", string? summary = "complete_task on todo (id)") => new()
    {
        ActionId = id,
        Event = @event,
        At = at,
        Tool = tool,
        Target = target,
        Origin = origin,
        SessionId = session,
        Summary = summary,
    };

    /// <summary>One action's life: pending, then <paramref name="outcome"/> (and executed after an approval).</summary>
    internal static IEnumerable<ActionGateAuditRecord> Action(string id, string outcome, DateTimeOffset at,
        string tool = "complete_task", string target = "todo", string origin = "user-turn", string? session = "blazor-session")
    {
        yield return Line(id, "pending", at.AddMinutes(-5), tool, target, origin, session);
        yield return Line(id, outcome, at, tool, target, origin, session);
        if (outcome == "approved")
            yield return Line(id, "executed", at.AddSeconds(5), tool, target, origin, session);
    }

    private static IEnumerable<ActionGateAuditRecord> Many(int count, string outcome, string prefix = "a",
        string tool = "complete_task", string target = "todo", string origin = "user-turn", string? session = "blazor-session",
        int startDay = 1) =>
        Enumerable.Range(0, count).SelectMany(i =>
            Action($"{prefix}{i}", outcome, Now.AddDays(-(startDay + i)), tool, target, origin, session));

    private static IReadOnlyList<ActionRuleSuggestionAnalyzer.Candidate> Analyze(
        IEnumerable<ActionGateAuditRecord> records, params ActionRule[] rules) =>
        ActionRuleSuggestionAnalyzer.Analyze(records, new ActionRuleSet(rules), Defaults, Since, Window);

    // ── Loosening ───────────────────────────────────────────────────────────

    [TestMethod]
    public void FiveApprovals_FromChatTurns_SuggestAuto()
    {
        var c = Analyze(Many(5, "approved")).Single();

        Assert.AreEqual(ActionRuleSuggestionKind.Loosen, c.Kind);
        Assert.AreEqual(ActionAutonomyLevel.IfAsked, c.CurrentLevel, "the chat-turn default");
        Assert.AreEqual(ActionAutonomyLevel.Auto, c.Level);
        Assert.AreEqual("complete_task", c.Tool);
        Assert.AreEqual("todo", c.Server);
        Assert.AreEqual("user-turn", c.Origin);
        Assert.AreEqual(5, c.Approvals);
        StringAssert.Contains(c.Summary, "You approved `complete_task` on todo 5 time(s) in the last 14 days (0 rejected), from your chat turns.");
        StringAssert.Contains(c.Summary, "Want todo `complete_task` from your chat turns to run without asking?");
        Assert.AreEqual("level=auto tool=complete_task server=todo origins=user-turn",
            ActionRuleSuggestionAnalyzer.SetActionRuleArguments(c.Tool, c.Server, c.Origin, c.Level));
    }

    [TestMethod]
    public void FourApprovals_AreBelowTheThreshold() =>
        Assert.AreEqual(0, Analyze(Many(4, "approved")).Count);

    [TestMethod]
    public void MixedApprovalsAndRejections_SuggestNothing() =>
        Assert.AreEqual(0, Analyze([.. Many(6, "approved"), .. Many(3, "rejected", "r")]).Count);

    [TestMethod]
    public void ReusedAndExecutedLines_CountOnce()
    {
        // Four actions, each audited pending, reused, reused, approved, executed, and an approval line repeated.
        var records = Enumerable.Range(0, 4).SelectMany(i =>
        {
            var at = Now.AddDays(-(i + 1));
            return new[]
            {
                Line($"a{i}", "pending", at.AddMinutes(-3)),
                Line($"a{i}", "reused", at.AddMinutes(-2)),
                Line($"a{i}", "reused", at.AddMinutes(-1)),
                Line($"a{i}", "approved", at),
                Line($"a{i}", "approved", at),
                Line($"a{i}", "executed", at.AddSeconds(3)),
            };
        });

        Assert.AreEqual(0, Analyze(records).Count, "four actions, not twenty-four decisions");
        Assert.AreEqual(5, Analyze([.. records, .. Action("a4", "approved", Now.AddDays(-6))]).Single().Approvals);
    }

    [TestMethod]
    public void AFailedRunAfterAnApproval_StillCountsAsApproved()
    {
        var records = Enumerable.Range(0, 5).SelectMany(i => new[]
        {
            Line($"a{i}", "pending", Now.AddDays(-(i + 1)).AddMinutes(-1)),
            Line($"a{i}", "approved", Now.AddDays(-(i + 1))),
            Line($"a{i}", "failed", Now.AddDays(-(i + 1)).AddSeconds(2)),
        });

        Assert.AreEqual(5, Analyze(records).Single().Approvals);
    }

    [TestMethod]
    public void EditedApprovals_DoNotArgueForAskingLess()
    {
        // Five approvals, the user corrected the arguments of one of them first.
        var records = Many(5, "approved").Select(r =>
            r.ActionId == "a2" && r.Event is "approved" or "executed" ? r with { EditedBy = "rocky", OriginalArgumentsFingerprint = "abc" } : r);
        Assert.AreEqual(0, Analyze(records).Count, "running uncorrected calls would be wrong");

        // Six plain approvals plus one edited: still not.
        Assert.AreEqual(0, Analyze([.. Many(6, "approved"), .. EditedApproval("e0", Now.AddDays(-8))]).Count);

        // Corrected every time: not a "no" either.
        Assert.AreEqual(0, Analyze([.. Many(3, "rejected"), .. EditedApproval("e0", Now.AddDays(-8))]).Count,
            "an edited approval is still an approval, so the rejections are mixed");
    }

    [TestMethod]
    public void ARefusedEdit_CountsAsAnEditedApproval()
    {
        var refused = new[]
        {
            Line("x0", "pending", Now.AddDays(-9)),
            Line("x0", "edit-refused", Now.AddDays(-9).AddMinutes(1)) with { EditedBy = "rocky" },
            Line("x0", "approved", Now.AddDays(-9).AddMinutes(2)),
        };

        Assert.AreEqual(0, Analyze([.. Many(5, "approved"), .. refused]).Count,
            "the user wanted different arguments, whatever they approved in the end");
    }

    private static IEnumerable<ActionGateAuditRecord> EditedApproval(string id, DateTimeOffset at) =>
        Action(id, "approved", at).Select(r => r.Event == "pending" ? r : r with { EditedBy = "rocky" });

    [TestMethod]
    public void OnlyDecisionsUnderTheRuleInForceNow_Count()
    {
        // The user adopted ask → if-asked six days ago; the approvals that led to it came before.
        var adopted = new ActionRule
        {
            Id = "r1", Tool = "complete_task", Server = "todo", Origins = ["user-turn"],
            Level = ActionAutonomyLevel.IfAsked, CreatedAt = Now.AddDays(-6),
        };
        Assert.AreEqual(0, Analyze(Many(5, "approved", startDay: 7), adopted).Count,
            "the same approvals must not go on to suggest auto");

        // Five new approvals under if-asked (days 0–4) do.
        var c = Analyze([.. Many(5, "approved", "old", startDay: 7), .. Many(5, "approved", "new", startDay: 0)], adopted).Single();
        Assert.AreEqual(ActionAutonomyLevel.Auto, c.Level);
        Assert.AreEqual(5, c.Approvals);
    }

    [TestMethod]
    public async Task AnActionDecidedBeforeTheWindow_DoesNotCount_EvenIfItRanInside()
    {
        // Four approvals well inside, and one approved just before the window that executed just inside it.
        var straddling = new[]
        {
            Line("s0", "pending", Since.AddMinutes(-2)),
            Line("s0", "approved", Since.AddMinutes(-1)),
            Line("s0", "executed", Since.AddSeconds(30)),
        };
        var path = Path.Combine(Path.GetTempPath(), $"rb-audit-read-{Guid.NewGuid():N}.jsonl");
        try
        {
            var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
            await File.WriteAllLinesAsync(path,
                [.. Many(4, "approved").Concat(straddling).Select(r => System.Text.Json.JsonSerializer.Serialize(r, options)), "not json"]);

            var read = await ActionGateAuditReader.ReadAllAsync(path, CancellationToken.None);

            Assert.AreEqual(4 * 3 + 3, read.Count, "every line, however old; only the unparseable one is skipped");
            Assert.AreEqual(0, Analyze(read).Count, "the action was decided before the window, so it is not the fifth approval");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void UndecidedActions_AreIgnored() =>
        Assert.AreEqual(0, Analyze(Enumerable.Range(0, 9).Select(i => Line($"p{i}", "pending", Now.AddDays(-1)))).Count);

    [TestMethod]
    public void AnAskRule_OnChatTurns_LoosensOneStepToIfAsked()
    {
        var c = Analyze(Many(5, "approved"), new ActionRule { Id = "r1", Server = "todo", Level = ActionAutonomyLevel.Ask }).Single();

        Assert.AreEqual(ActionAutonomyLevel.Ask, c.CurrentLevel);
        Assert.AreEqual(ActionAutonomyLevel.IfAsked, c.Level);
    }

    [TestMethod]
    public void AnAskRule_OnPatrol_LoosensToAuto()
    {
        var c = Analyze(Many(5, "approved", origin: "scheduled", session: "patrol/todo-sweep"),
            new ActionRule { Id = "r1", Server = "todo", Origins = ["scheduled"], Level = ActionAutonomyLevel.Ask }).Single();

        Assert.AreEqual(ActionAutonomyLevel.Auto, c.Level, "if-asked still asks on a run no user message started");
        Assert.AreEqual("scheduled", c.Origin);
    }

    [TestMethod]
    public void ARuleThatAlreadyCoversIt_IsSkipped()
    {
        Assert.AreEqual(0, Analyze(Many(6, "approved"),
            new ActionRule { Id = "r1", Server = "todo", Level = ActionAutonomyLevel.Auto }).Count, "already auto");
        Assert.AreEqual(0, Analyze(Many(6, "approved"),
            new ActionRule { Id = "r2", Tool = "complete_*", Level = ActionAutonomyLevel.Never }).Count,
            "the user said never; approvals from before that don't argue with it");
        Assert.AreEqual(0, Analyze(Many(3, "rejected"),
            new ActionRule { Id = "r3", Server = "todo", Level = ActionAutonomyLevel.Never }).Count, "already never");
    }

    // ── Tightening ──────────────────────────────────────────────────────────

    [TestMethod]
    public void ThreeRejections_SuggestNever_ScopedNarrowly()
    {
        var c = Analyze(Many(3, "rejected", tool: "send_mail", target: "mail")).Single();

        Assert.AreEqual(ActionRuleSuggestionKind.Tighten, c.Kind);
        Assert.AreEqual(ActionAutonomyLevel.Never, c.Level);
        Assert.AreEqual("send_mail", c.Tool);
        Assert.AreEqual("mail", c.Server);
        Assert.AreEqual("user-turn", c.Origin);
        StringAssert.Contains(c.Summary, "You rejected `send_mail` on mail 3 time(s)");
    }

    [TestMethod]
    public void PatrolExpiries_SuggestNever_AndNameTheTask()
    {
        var records = Many(3, "expired", tool: "create_event", target: "calendar", origin: "scheduled",
            session: "patrol/concert-sweep");
        var c = Analyze(records,
            new ActionRule { Id = "r1", Server = "calendar", Origins = ["scheduled"], Level = ActionAutonomyLevel.Ask }).Single();

        Assert.AreEqual(ActionRuleSuggestionKind.ExpiryNoise, c.Kind);
        Assert.AreEqual(ActionAutonomyLevel.Never, c.Level);
        Assert.AreEqual("scheduled", c.Origin);
        Assert.AreEqual("concert-sweep", c.TaskName);
        StringAssert.Contains(c.Summary, "expired 3 time(s)");
        StringAssert.Contains(c.Summary, "mostly from the scheduled task 'concert-sweep'");
        StringAssert.Contains(c.Summary, "Or turn the task 'concert-sweep' off.");
    }

    [TestMethod]
    public void ChatTurnExpiries_AreNotNoise() =>
        Assert.AreEqual(0, Analyze(Many(5, "expired")).Count, "the user saw those cards; an ignored card isn't a no");

    // ── Window and shape ────────────────────────────────────────────────────

    [TestMethod]
    public void DecisionsBeforeTheWindow_DoNotCount()
    {
        var records = Many(3, "approved", startDay: 1).Concat(Many(2, "approved", "old", startDay: 15));

        Assert.AreEqual(0, Analyze(records).Count);
        Assert.AreEqual(5, ActionRuleSuggestionAnalyzer.Analyze(records, ActionRuleSet.Empty, Defaults,
            Now - TimeSpan.FromDays(30), TimeSpan.FromDays(30)).Single().Approvals);
    }

    [TestMethod]
    public void ANonServerTarget_GivesAToolOnlyRule()
    {
        var c = Analyze(Many(5, "approved", tool: "schedule_task", target: ConsequentialActions.AutomationTarget)).Single();

        Assert.IsNull(c.Server);
        Assert.AreEqual("level=auto tool=schedule_task origins=user-turn",
            ActionRuleSuggestionAnalyzer.SetActionRuleArguments(c.Tool, c.Server, c.Origin, c.Level));
        StringAssert.Contains(c.Summary, "on your scheduled tasks");
        Assert.IsFalse(c.Summary.Contains("automation that would later act", StringComparison.Ordinal));
    }

    [TestMethod]
    public void TheId_IsStable_AndDiffersByLevel()
    {
        var a = Analyze(Many(5, "approved")).Single().Id;
        var b = Analyze(Many(7, "approved", "b")).Single().Id;

        Assert.AreEqual(a, b, "the same pattern always has the same id");
        StringAssert.StartsWith(a, "sugg-");
        Assert.AreNotEqual(a, ActionRuleSuggestionAnalyzer.SuggestionId("complete_task", "todo", "user-turn", ActionAutonomyLevel.IfAsked));
    }

    [TestMethod]
    public void RecentEvidence_IsTheLastThree_NewestFirst()
    {
        var recent = ActionRuleSuggestionAnalyzer.RecentEvidence(Analyze(Many(5, "approved")).Single());

        CollectionAssert.AreEqual(new[]
        {
            "2026-11-28 complete_task on todo (id)",
            "2026-11-27 complete_task on todo (id)",
            "2026-11-26 complete_task on todo (id)",
        }, recent.ToArray());
    }

    // ── Repeat policy ───────────────────────────────────────────────────────

    private static ActionRuleSuggestion Stored(string status, DateTimeOffset offeredAt, DateTimeOffset? declinedAt = null) => new()
    {
        Id = "sugg-x",
        Tool = "complete_task",
        Target = "todo",
        Server = "todo",
        Origins = ["user-turn"],
        Level = ActionAutonomyLevel.Auto,
        Kind = ActionRuleSuggestionKind.Loosen,
        OfferedAt = offeredAt,
        DeclinedAt = declinedAt,
        Status = status,
    };

    private static bool IsDue(ActionRuleSuggestion? existing, IEnumerable<ActionGateAuditRecord> records,
        TimeSpan? quietAfterDecline = null) =>
        ActionRuleSuggestionStore.IsDue(Analyze(records).Single(), existing, Defaults,
            repeatAfter: TimeSpan.FromDays(7), quietAfterDecline: quietAfterDecline ?? Window, Now);

    [TestMethod]
    public void IsDue_NewOrRepeatedOnlyOnNewEvidenceAfterRepeatAfter()
    {
        var evidence = Many(5, "approved").ToList();
        Assert.IsTrue(IsDue(null, evidence), "never offered");

        var offered = Stored(ActionRuleSuggestionStatus.Open, Now.AddDays(-8));
        Assert.IsFalse(IsDue(offered, Many(5, "approved", startDay: 9)), "no decision since it was offered");
        Assert.IsTrue(IsDue(offered, evidence), "five approvals since the offer, and a week has passed");
        Assert.IsFalse(IsDue(Stored(ActionRuleSuggestionStatus.Open, Now.AddDays(-6)), evidence), "not a week yet");
        Assert.IsTrue(IsDue(Stored(ActionRuleSuggestionStatus.Lapsed, Now.AddDays(-8)), evidence));
    }

    [TestMethod]
    public void IsDue_DeclinedStaysQuietForTheWindow_ThenNeedsNewDecisions()
    {
        var declined = Stored(ActionRuleSuggestionStatus.Declined, Now.AddDays(-20), Now.AddDays(-10));
        var quiet = TimeSpan.FromDays(7);
        var beforeTheNo = Many(3, "approved", "old", startDay: 11).ToList();

        Assert.IsFalse(IsDue(declined, Many(6, "approved")),
            "declined ten days ago: quiet for the 14-day window whatever happens");
        Assert.IsFalse(IsDue(declined, [.. beforeTheNo, .. Many(2, "approved")], quiet),
            "past a 7-day quiet period, but only two decisions since the no");
        Assert.IsTrue(IsDue(declined, [.. beforeTheNo, .. Many(5, "approved")], quiet),
            "past the quiet period, with five approvals since the no");
    }
}
