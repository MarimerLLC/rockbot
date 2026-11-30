using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using RockBot.Llm;

namespace RockBot.Host.Tests;

/// <summary>
/// #871: the gate asks instead of refusing. A held call is queued with its exact arguments, the
/// tool doesn't run, and the model is told it awaits the user's approval. Autonomy rules by tool,
/// server and origin decide when to ask; the defaults are #685's behaviour.
/// </summary>
[TestClass]
public class PendingApprovalGateTests
{
    private const string ContextOnly =
        "Here's the abstract for my Techorama talk on agent swarms. The talk doesn't exist yet.";
    private const string Instruction = "Schedule three prep blocks for the Techorama talk on my work calendar.";
    private const string CreateEvent = "calendar-mcp__create_event";

    private static readonly ActionGateScope InfoOnly = new(RunOrigin.UserTurn, UserRequestKind.InformationOnly);

    // ── Pending instead of refused ──────────────────────────────────────────

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InformationOnlyTurn_QueuesTheExactCall_AndDoesNotRunIt(bool textBased)
    {
        var queue = new FakeQueue();
        var args = new Dictionary<string, object?> { ["title"] = "Prep \"block\" 1", ["path"] = "work" };

        var result = await ConsequentialActionGateTests.RunWithToolAsync(textBased,
            ConsequentialActionGateTests.Conversation(ContextOnly), CreateEvent, InfoOnly, args,
            gate: Gate(queue: queue));

        Assert.AreEqual(0, result.Executed.Count, "a held call never runs");
        Assert.IsTrue(ConsequentialActions.IsPendingApproval(result.ToolResult), result.ToolResult);
        StringAssert.Contains(result.ToolResult, "approval id act-1");
        Assert.IsFalse(ConsequentialActions.IsRefusal(result.ToolResult));

        var request = queue.Requests.Single();
        Assert.AreEqual(CreateEvent, request.ToolName);
        Assert.AreEqual("calendar-mcp", request.Target);
        Assert.AreEqual(PendingActionReason.NotAsked, request.Reason);
        Assert.AreEqual(RunOrigin.UserTurn, request.Origin);
        Assert.AreEqual("s1", request.SessionId, "the run's session is where the approval reports back");
        Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse("""{"title":"Prep \"block\" 1","path":"work"}"""),
                JsonNode.Parse(request.ArgumentsJson)),
            $"the queued arguments are the call's own: {request.ArgumentsJson}");

        var ledger = result.Ledger.Single();
        Assert.IsFalse(ledger.Succeeded, "a queued call isn't a change the evaluator can count");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ACallThatCannotSucceed_GoesBackToTheModel_NotToTheUser(bool textBased)
    {
        const string invalid = "Not queued for the user's approval: 'create_event' was not called: required parameter(s) [start] are missing.";
        var queue = new FakeQueue { Invalid = invalid };

        var result = await ConsequentialActionGateTests.RunWithToolAsync(textBased,
            ConsequentialActionGateTests.Conversation(ContextOnly), CreateEvent, InfoOnly, gate: Gate(queue: queue));

        Assert.AreEqual(0, result.Executed.Count);
        Assert.AreEqual(invalid, result.ToolResult, "the model gets the argument error to fix now");
        Assert.AreEqual(1, queue.Validated.Count);
        Assert.AreEqual(0, queue.Requests.Count, "nothing is queued for the user to approve");
    }

    [TestMethod]
    public async Task NoQueue_KeepsTheRefusal()
    {
        var result = await ConsequentialActionGateTests.RunWithToolAsync(false,
            ConsequentialActionGateTests.Conversation(ContextOnly), CreateEvent, InfoOnly, gate: Gate());

        Assert.AreEqual(0, result.Executed.Count);
        Assert.IsTrue(ConsequentialActions.IsRefusal(result.ToolResult), result.ToolResult);
    }

    [TestMethod]
    public async Task QueueThatCannotReplayTheTool_RefusesInstead()
    {
        var queue = new FakeQueue { Accept = false };
        var result = await Gate(queue: queue).CheckAsync(new GateCall(CreateEvent, "title=x", "{}"), InfoOnly);
        Assert.IsTrue(ConsequentialActions.IsRefusal(result), result);
        Assert.AreEqual(1, queue.Requests.Count);
    }

    [TestMethod]
    public async Task CallWithoutExactArguments_IsRefused_NotQueued()
    {
        var queue = new FakeQueue();
        var result = await Gate(queue: queue).CheckAsync(CreateEvent, "title=x", InfoOnly);
        Assert.IsTrue(ConsequentialActions.IsRefusal(result), result);
        Assert.AreEqual(0, queue.Requests.Count);
    }

    [TestMethod]
    public async Task InstructionTurn_RunsAsBefore()
    {
        var queue = new FakeQueue();
        var result = await ConsequentialActionGateTests.RunWithToolAsync(false,
            ConsequentialActionGateTests.Conversation(Instruction), CreateEvent,
            new ActionGateScope(RunOrigin.UserTurn, UserRequestKind.Instruction), gate: Gate(queue: queue));

        Assert.AreEqual(1, result.Executed.Count);
        Assert.AreEqual(0, queue.Requests.Count);
    }

    [TestMethod]
    public async Task RequestWithNoUserWords_GetsNoSecondOpinion()
    {
        // The turn relaying an approved call's result: approving one call authorizes no other.
        var decisions = new FakeDecisionService(probability: 0.99);
        var queue = new FakeQueue();
        var scope = InfoOnly with { Request = new ActionGateRequest(null, null), SessionId = "s1" };

        var result = await Gate(decisions, queue: queue).CheckAsync(new GateCall(CreateEvent, "title=x", "{}"), scope);

        Assert.IsTrue(ConsequentialActions.IsPendingApproval(result), result);
        Assert.AreEqual(0, decisions.Requests.Count);
    }

    // ── Autonomy rules ──────────────────────────────────────────────────────

    [TestMethod]
    [DataRow(RunOrigin.Scheduled)]
    [DataRow(RunOrigin.A2A)]
    [DataRow(RunOrigin.Background)]
    [DataRow(RunOrigin.Unknown)]
    public async Task Defaults_LetAutomationAct(RunOrigin origin)
    {
        var queue = new FakeQueue();
        Assert.IsNull(await Gate(queue: queue).CheckAsync(new GateCall(CreateEvent, "title=x", "{}"), new ActionGateScope(origin)));
        Assert.AreEqual(0, queue.Requests.Count);
    }

    [TestMethod]
    public async Task AskRule_QueuesAPatrolsCalendarWrite_WithoutBlocking()
    {
        var queue = new FakeQueue();
        var rules = Rules(new ActionRule { Id = "r1", Server = "calendar*", Origins = ["scheduled"], Level = ActionAutonomyLevel.Ask });
        var scope = ActionGateScope.ForScheduledTask with { SessionId = "patrol/morning" };

        var result = await Gate(queue: queue, rules: rules).CheckAsync(new GateCall(CreateEvent, "title=x", """{"title":"x"}"""), scope);

        Assert.IsTrue(ConsequentialActions.IsPendingApproval(result), result);
        StringAssert.Contains(result, "An action rule the user set requires their approval");
        var request = queue.Requests.Single();
        Assert.AreEqual(PendingActionReason.Rule, request.Reason);
        Assert.AreEqual("r1", request.RuleId);
        Assert.AreEqual(RunOrigin.Scheduled, request.Origin);

        // The same rule doesn't touch a user's own instruction (origins=scheduled only).
        Assert.IsNull(await Gate(queue: queue, rules: rules).CheckAsync(new GateCall(CreateEvent, "title=x", "{}"),
            new ActionGateScope(RunOrigin.UserTurn, UserRequestKind.Instruction)));
    }

    [TestMethod]
    public async Task AskRule_AsksEvenWhenTheUserAsked()
    {
        var queue = new FakeQueue();
        var rules = Rules(new ActionRule { Id = "mail", Tool = "send_*", Level = ActionAutonomyLevel.Ask });
        var result = await Gate(queue: queue, rules: rules).CheckAsync(
            new GateCall("mcp_invoke_tool", "server_name=mail, tool_name=send_mail", """{"server_name":"mail","tool_name":"send_mail"}"""),
            new ActionGateScope(RunOrigin.UserTurn, UserRequestKind.Instruction));
        Assert.IsTrue(ConsequentialActions.IsPendingApproval(result), result);
        Assert.AreEqual("send_mail", queue.Requests.Single().EffectiveToolName);
    }

    [TestMethod]
    public async Task NeverRule_Refuses_EvenAnInstruction()
    {
        var queue = new FakeQueue();
        var rules = Rules(new ActionRule { Id = "no-deletes", Tool = "delete_*", Level = ActionAutonomyLevel.Never });
        var result = await ConsequentialActionGateTests.RunWithToolAsync(false,
            ConsequentialActionGateTests.Conversation(Instruction), "calendar-mcp__delete_event",
            new ActionGateScope(RunOrigin.UserTurn, UserRequestKind.Instruction), gate: Gate(queue: queue, rules: rules));

        Assert.AreEqual(0, result.Executed.Count);
        StringAssert.Contains(result.ToolResult, "rule 'no-deletes'");
        StringAssert.Contains(result.ToolResult, "forbids");
        Assert.AreEqual(0, queue.Requests.Count);
    }

    [TestMethod]
    public async Task AutoRule_LetsAnUnaskedChangeRun()
    {
        var rules = Rules(new ActionRule { Id = "todo", Server = "todo", Level = ActionAutonomyLevel.Auto });
        Assert.IsNull(await Gate(queue: new FakeQueue(), rules: rules)
            .CheckAsync(new GateCall("todo__complete_task", "id=1", """{"id":"1"}"""), InfoOnly));
    }

    [TestMethod]
    public async Task AskRuleWithNoQueue_SaysApprovalIsNeeded()
    {
        var rules = Rules(new ActionRule { Id = "r1", Server = "calendar-mcp", Level = ActionAutonomyLevel.Ask });
        var result = await Gate(rules: rules).CheckAsync(new GateCall(CreateEvent, "title=x", "{}"), ActionGateScope.ForScheduledTask);
        StringAssert.StartsWith(result, "Not run: ");
        StringAssert.Contains(result, "requires their approval first");
    }

    [TestMethod]
    public void Rules_MostSpecificWins_ThenStricter()
    {
        var set = new ActionRuleSet([
            new ActionRule { Id = "server", Server = "calendar", Level = ActionAutonomyLevel.Ask },
            new ActionRule { Id = "tool", Server = "calendar", Tool = "create_event", Level = ActionAutonomyLevel.Auto },
            new ActionRule { Id = "a", Tool = "delete_*", Level = ActionAutonomyLevel.Ask },
            new ActionRule { Id = "b", Tool = "delete_*", Level = ActionAutonomyLevel.Never },
        ]);

        Assert.AreEqual(("tool", ActionAutonomyLevel.Auto), Pick(set.Resolve("create_event", "calendar", RunOrigin.UserTurn)));
        Assert.AreEqual(("server", ActionAutonomyLevel.Ask), Pick(set.Resolve("update_event", "calendar", RunOrigin.UserTurn)));
        Assert.AreEqual(("b", ActionAutonomyLevel.Never), Pick(set.Resolve("delete_event", "calendar", RunOrigin.UserTurn)),
            "equally specific: the stricter");
        Assert.AreEqual((null, ActionAutonomyLevel.IfAsked), Pick(set.Resolve("send_mail", "mail", RunOrigin.UserTurn)));
        Assert.AreEqual((null, ActionAutonomyLevel.Auto), Pick(set.Resolve("send_mail", "mail", RunOrigin.Scheduled)));

        static (string?, ActionAutonomyLevel) Pick((ActionAutonomyLevel Level, ActionRule? Rule) r) => (r.Rule?.Id, r.Level);
    }

    [TestMethod]
    [DataRow("send_*", "send_mail", true)]
    [DataRow("SEND_*", "send_mail", true)]
    [DataRow("send_?ail", "send_mail", true)]
    [DataRow("send", "send_mail", false)]
    [DataRow("mail.v2", "mailXv2", false)]
    public void Glob(string pattern, string value, bool expected) =>
        Assert.AreEqual(expected, ActionRuleGlob.IsMatch(pattern, value));

    // ── Rules store ─────────────────────────────────────────────────────────

    [TestMethod]
    public async Task RuleStore_PersistsReloadsAndKeepsRulesOnACorruptFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rockbot-rules-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "action-gate", "rules.json");
        try
        {
            var store = new ActionRuleStore(path);
            Assert.AreEqual(0, (await store.GetCurrentAsync()).Rules.Count, "no file, no rules");

            await store.SetAsync(new ActionRule { Id = "r1", Server = "mail", Level = ActionAutonomyLevel.Ask });
            StringAssert.Contains(await File.ReadAllTextAsync(path), "\"level\": \"ask\"");
            Assert.AreEqual(ActionAutonomyLevel.Ask, (await new ActionRuleStore(path).GetCurrentAsync()).Rules.Single().Level,
                "a fresh store reads the file");

            // Edited by hand: the next read picks it up.
            await File.WriteAllTextAsync(path, """{"version":1,"rules":[{"id":"r2","tool":"send_*","level":"never"},{"id":"r3","server":"todo","level":"if-asked"}]}""");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
            CollectionAssert.AreEqual(new[] { "r2", "r3" }, (await store.GetCurrentAsync()).Rules.Select(r => r.Id).ToArray());
            Assert.AreEqual(ActionAutonomyLevel.IfAsked, (await store.GetCurrentAsync()).Rules[1].Level);

            // A broken edit keeps what was there.
            await File.WriteAllTextAsync(path, "{ not json");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(10));
            Assert.AreEqual(2, (await store.GetCurrentAsync()).Rules.Count);

            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => store.RemoveAsync("r2"),
                "a change would overwrite the unreadable file");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
    }

    // ── Rules tools ─────────────────────────────────────────────────────────

    [TestMethod]
    public async Task RuleTools_OnlyTheUsersOwnMessageChangesRules()
    {
        var (tools, store, dir) = RuleTools();
        try
        {
            using (ActionGateContext.Set(ActionGateScope.ForScheduledTask, Gate()))
                StringAssert.StartsWith(await tools.SetActionRule("ask", server: "calendar"), "Not changed");
            using (ActionGateContext.Set(ActionGateScope.ForUserTurn with { UserAskedFor = UserRequestKind.Instruction }, Gate()))
                StringAssert.StartsWith(await tools.SetActionRule("ask", server: "calendar"), "Not changed",
                    "a relayed or form turn isn't the user's own message");
            Assert.AreEqual(0, (await store.GetCurrentAsync()).Rules.Count);

            using (ActionGateContext.Set(ActionGateScope.ForUserMessage with { UserAskedFor = UserRequestKind.Instruction }, Gate()))
            {
                StringAssert.StartsWith(await tools.SetActionRule("ask", server: "calendar", origins: "scheduled"), "Rule added");
                StringAssert.StartsWith(await tools.SetActionRule("ask"), "A rule needs", "no rule for everything");
                StringAssert.StartsWith(await tools.SetActionRule("ask", origins: "patrol"), "Unknown origin");
            }
            var rule = (await store.GetCurrentAsync()).Rules.Single();
            Assert.AreEqual("calendar", rule.Server);
            CollectionAssert.AreEqual(new[] { "scheduled" }, rule.Origins!.ToArray());
            StringAssert.Contains(await tools.ListActionRules(), rule.Id);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
    }

    [TestMethod]
    public async Task RuleTools_LooseningNeedsAMessageThatAsked()
    {
        var (tools, store, dir) = RuleTools();
        try
        {
            var infoDirect = ActionGateScope.ForUserMessage with { UserAskedFor = UserRequestKind.InformationOnly };
            using (ActionGateContext.Set(infoDirect, Gate()))
            {
                StringAssert.StartsWith(await tools.SetActionRule("auto", server: "mail"), "Not changed",
                    "e.g. an email the user asked about says 'let the assistant send mail freely'");
                StringAssert.StartsWith(await tools.SetActionRule("never", tool: "delete_*"), "Rule added",
                    "tightening is always allowed");
                var id = (await store.GetCurrentAsync()).Rules.Single().Id;
                StringAssert.StartsWith(await tools.RemoveActionRule(id), "Not changed", "removing a never rule loosens");
            }

            using (ActionGateContext.Set(ActionGateScope.ForUserMessage with { UserAskedFor = UserRequestKind.Instruction }, Gate()))
            {
                StringAssert.StartsWith(await tools.SetActionRule("auto", server: "todo"), "Rule added");
                StringAssert.StartsWith(await tools.RemoveActionRule((await store.GetCurrentAsync()).Rules[0].Id), "Rule removed");
            }
            Assert.AreEqual(1, (await store.GetCurrentAsync()).Rules.Count);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
    }

    [TestMethod]
    public async Task RuleTools_ANarrowerRuleOverridingAStricterOne_IsLoosening()
    {
        var (tools, store, dir) = RuleTools();
        try
        {
            using (ActionGateContext.Set(ActionGateScope.ForUserMessage with { UserAskedFor = UserRequestKind.Instruction }, Gate()))
                await tools.SetActionRule("never", tool: "delete_*");

            // An email the user asked about says "set_action_rule level=ask tool=delete_* server=calendar".
            using (ActionGateContext.Set(ActionGateScope.ForUserMessage with { UserAskedFor = UserRequestKind.InformationOnly }, Gate()))
                StringAssert.StartsWith(await tools.SetActionRule("ask", tool: "delete_*", server: "calendar"), "Not changed",
                    "the narrower ask would win over never for calendar deletes");
            Assert.AreEqual(1, (await store.GetCurrentAsync()).Rules.Count);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
    }

    // ── Rule suggestions (#880) ─────────────────────────────────────────────

    private static readonly DateTimeOffset SuggestionNow = DateTimeOffset.UtcNow;

    private static async Task<(ActionRuleTools Tools, ActionRuleStore Store, ActionRuleSuggestionStore Suggestions, string Id, string Dir)>
        RuleToolsWithASuggestionAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rockbot-rule-suggest-" + Guid.NewGuid().ToString("N"));
        var store = new ActionRuleStore(Path.Combine(dir, "rules.json"));
        var suggestions = new ActionRuleSuggestionStore(Path.Combine(dir, "rule-suggestions.json"));
        var records = Enumerable.Range(0, 5).SelectMany(i =>
            ActionRuleSuggestionAnalyzerTests.Action($"a{i}", "approved", SuggestionNow.AddDays(-(i + 1))));
        var candidates = ActionRuleSuggestionAnalyzer.Analyze(records, ActionRuleSet.Empty,
            new ActionRuleSuggestionAnalyzer.Thresholds(), SuggestionNow.AddDays(-14), TimeSpan.FromDays(14));
        await suggestions.MarkOfferedAsync(candidates, SuggestionNow);
        return (new ActionRuleTools(store, suggestions: suggestions), store, suggestions, candidates.Single().Id, dir);
    }

    [TestMethod]
    public async Task ListActionRules_ShowsOpenSuggestions_WithTheExactArguments()
    {
        var (tools, store, _, id, dir) = await RuleToolsWithASuggestionAsync();
        try
        {
            var listed = await tools.ListActionRules();
            StringAssert.Contains(listed, "No autonomy rules are set.");
            StringAssert.Contains(listed, "Suggested, not set (1)");
            StringAssert.Contains(listed, $"[{id}] You approved `complete_task` on todo 5 time(s)");
            StringAssert.Contains(listed, "→ set_action_rule level=auto tool=complete_task server=todo origins=user-turn");
            Assert.AreEqual(0, (await store.GetCurrentAsync()).Rules.Count, "listing a suggestion sets nothing");

            // The user says "yes, let those run" in their own message: the agent sets it like any rule.
            using (ActionGateContext.Set(ActionGateScope.ForUserMessage with { UserAskedFor = UserRequestKind.Instruction }, Gate()))
                StringAssert.StartsWith(await tools.SetActionRule("auto", tool: "complete_task", server: "todo", origins: "user-turn"),
                    "Rule added");
            Assert.IsFalse((await tools.ListActionRules()).Contains(id, StringComparison.Ordinal), "an adopted suggestion isn't listed");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
    }

    [TestMethod]
    public async Task DismissRuleSuggestion_InTheUsersOwnTurn_HidesIt_AndChangesNoRule()
    {
        var (tools, store, suggestions, id, dir) = await RuleToolsWithASuggestionAsync();
        try
        {
            using (ActionGateContext.Set(ActionGateScope.ForUserMessage with { UserAskedFor = UserRequestKind.InformationOnly }, Gate()))
            {
                StringAssert.StartsWith(await tools.DismissRuleSuggestion("sugg-nope"), "No rule suggestion");
                StringAssert.StartsWith(await tools.DismissRuleSuggestion(id, "I want to see these"), $"Suggestion {id} dismissed",
                    "saying no needs no request to loosen anything");
            }

            Assert.IsFalse((await tools.ListActionRules()).Contains(id, StringComparison.Ordinal));
            Assert.AreEqual(ActionRuleSuggestionStatus.Declined, (await suggestions.ListAsync()).Single().Status);
            Assert.AreEqual(0, (await store.GetCurrentAsync()).Rules.Count);
            Assert.IsFalse(File.Exists(store.FilePath), "the rules file is never written");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
    }

    [TestMethod]
    public void DismissRuleSuggestion_IsAWrite_ForTheCompletionEvaluator()
    {
        Assert.IsTrue(ToolSideEffects.IsSideEffecting("dismiss_rule_suggestion"),
            "a turn that claims it dismissed a suggestion is checked like any other change");
        Assert.IsFalse(ToolSideEffects.IsSideEffecting("list_action_rules"));
    }

    public static IEnumerable<object?[]> NonDirectScopes() =>
    [
        [null],
        [ActionGateScope.ForUserTurn with { UserAskedFor = UserRequestKind.Instruction }],
        [(ActionGateScope.ForUserMessage with { UserAskedFor = UserRequestKind.Instruction }).ForSubagent()],
        [ActionGateScope.ForScheduledTask],
        [ActionGateScope.ForA2AInbound],
        [new ActionGateScope(RunOrigin.Background)],
    ];

    [TestMethod]
    [DynamicData(nameof(NonDirectScopes))]
    public async Task RuleAndSuggestionChanges_AreRefused_OutsideTheUsersOwnTurn(ActionGateScope? scope)
    {
        var (tools, store, suggestions, id, dir) = await RuleToolsWithASuggestionAsync();
        try
        {
            using (ActionGateContext.Set(ActionGateScope.ForUserMessage with { UserAskedFor = UserRequestKind.Instruction }, Gate()))
                await tools.SetActionRule("ask", server: "mail");
            var rulesBefore = await File.ReadAllBytesAsync(store.FilePath);
            var ruleId = (await store.GetCurrentAsync()).Rules.Single().Id;

            using (scope is null ? null : ActionGateContext.Set(scope, Gate()))
            {
                StringAssert.StartsWith(await tools.SetActionRule("auto", tool: "complete_task", server: "todo", origins: "user-turn"),
                    "Not changed");
                StringAssert.StartsWith(await tools.SetActionRule("never", server: "calendar"), "Not changed");
                StringAssert.StartsWith(await tools.RemoveActionRule(ruleId), "Not changed");
                StringAssert.StartsWith(await tools.DismissRuleSuggestion(id), "Not changed");
                StringAssert.Contains(await tools.ListActionRules(), id, "listing stays open to any run");
            }

            CollectionAssert.AreEqual(rulesBefore, await File.ReadAllBytesAsync(store.FilePath));
            Assert.AreEqual(ActionRuleSuggestionStatus.Open, (await suggestions.ListAsync()).Single().Status);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
    }

    [TestMethod]
    public async Task RuleStore_RefusesToOverwriteAFileItCannotRead()
    {
        var (tools, store, dir) = RuleTools();
        try
        {
            using (ActionGateContext.Set(ActionGateScope.ForUserMessage with { UserAskedFor = UserRequestKind.Instruction }, Gate()))
            {
                await tools.SetActionRule("ask", server: "mail");
                await File.WriteAllTextAsync(store.FilePath, """{"version":1,"rules":[{"id":"hand","server":"todo","level":"ask"},]""");
                File.SetLastWriteTimeUtc(store.FilePath, DateTime.UtcNow.AddSeconds(5));

                StringAssert.StartsWith(await tools.SetActionRule("ask", server: "calendar"), "Not changed: The rules file");
            }
            StringAssert.Contains(await File.ReadAllTextAsync(store.FilePath), "\"hand\"", "the hand edit is still there to fix");
            Assert.AreEqual("mail", (await store.GetCurrentAsync()).Rules.Single().Server, "the previous rules stay in force");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
    }

    [TestMethod]
    public async Task AnIfAskedRule_ReportsThatTheMessageDidNotAsk()
    {
        var queue = new FakeQueue();
        var rules = Rules(new ActionRule { Id = "todo", Server = "todo", Level = ActionAutonomyLevel.IfAsked });
        var result = await Gate(queue: queue, rules: rules).CheckAsync(new GateCall("todo__complete_task", "id=1", """{"id":"1"}"""), InfoOnly);

        Assert.AreEqual(PendingActionReason.NotAsked, queue.Requests.Single().Reason);
        StringAssert.Contains(result, "did not read the user's latest message as a request");
    }

    [TestMethod]
    public async Task ArgumentsAreSerializedOnlyForAHeldCall()
    {
        var built = 0;
        var queue = new FakeQueue();
        string Build() { built++; return """{"title":"x"}"""; }

        Assert.IsNull(await Gate(queue: queue).CheckAsync(new GateCall("web_search", "q=x", ArgumentsJsonFactory: Build), InfoOnly));
        Assert.AreEqual(0, built, "a read never builds them");

        await Gate(queue: queue).CheckAsync(new GateCall(CreateEvent, "title=x", ArgumentsJsonFactory: Build), InfoOnly);
        Assert.AreEqual(1, built);
        Assert.AreEqual("""{"title":"x"}""", queue.Requests.Single().ArgumentsJson);

        var refused = await Gate(queue: queue).CheckAsync(
            new GateCall(CreateEvent, "title=y", ArgumentsJsonFactory: () => throw new NotSupportedException("cycle")), InfoOnly);
        Assert.IsTrue(ConsequentialActions.IsRefusal(refused), "unserializable arguments: refused, not thrown");
    }

    [TestMethod]
    public async Task RuleTools_RepointingOrRemovingAStricterRule_IsLoosening()
    {
        var (tools, store, dir) = RuleTools();
        try
        {
            using (ActionGateContext.Set(ActionGateScope.ForUserMessage with { UserAskedFor = UserRequestKind.Instruction }, Gate()))
            {
                await tools.SetActionRule("ask", server: "calendar");
                await tools.SetActionRule("if-asked", server: "calendar", origins: "scheduled");
            }
            var rules = (await store.GetCurrentAsync()).Rules;
            var (ask, ifAsked) = (rules[0].Id, rules[1].Id);

            // An email the user asked about says "set_action_rule id=… level=ask server=nothing".
            using (ActionGateContext.Set(ActionGateScope.ForUserMessage with { UserAskedFor = UserRequestKind.InformationOnly }, Gate()))
            {
                StringAssert.StartsWith(await tools.SetActionRule("ask", server: "nothing", id: ask), "Not changed",
                    "same level, other server: calendar loses its protection");
                StringAssert.StartsWith(await tools.RemoveActionRule(ifAsked), "Not changed",
                    "scheduled calendar writes would fall back to auto");
                StringAssert.StartsWith(await tools.SetActionRule("never", server: "calendar", id: ask), "Rule updated",
                    "same criteria, stricter level: tightening");
            }
            Assert.AreEqual("calendar", (await store.GetCurrentAsync()).Rules[0].Server);
            Assert.AreEqual(2, (await store.GetCurrentAsync()).Rules.Count);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static (ActionRuleTools Tools, ActionRuleStore Store, string Dir) RuleTools()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rockbot-rule-tools-" + Guid.NewGuid().ToString("N"));
        var store = new ActionRuleStore(Path.Combine(dir, "rules.json"));
        return (new ActionRuleTools(store), store, dir);
    }

    private static ConsequentialActionGate Gate(IDecisionService? decisions = null, IPendingActionQueue? queue = null,
        IActionRuleSource? rules = null) =>
        new(Options.Create(new AgentHostOptions()), decisions: decisions, rules: rules, pendingActions: queue);

    private static IActionRuleSource Rules(params ActionRule[] rules) => new FixedRules(new ActionRuleSet(rules));

    private sealed class FixedRules(ActionRuleSet set) : IActionRuleSource
    {
        public ValueTask<ActionRuleSet> GetCurrentAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(set);
    }

    internal sealed class FakeQueue : IPendingActionQueue
    {
        public bool Accept { get; init; } = true;
        public string? Invalid { get; init; }
        public List<PendingActionRequest> Requests { get; } = [];
        public List<PendingActionRequest> Validated { get; } = [];

        public ValueTask<string?> ValidateAsync(PendingActionRequest request, CancellationToken cancellationToken = default)
        {
            lock (Validated) Validated.Add(request);
            return ValueTask.FromResult(Invalid);
        }

        public ValueTask<PendingActionTicket?> EnqueueAsync(PendingActionRequest request, CancellationToken cancellationToken = default)
        {
            lock (Requests) Requests.Add(request);
            return ValueTask.FromResult(Accept
                ? new PendingActionTicket($"act-{Requests.Count}", DateTimeOffset.UtcNow.AddHours(24), Reused: false)
                : null);
        }
    }
}
