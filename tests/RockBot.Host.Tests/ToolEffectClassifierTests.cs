using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RockBot.Llm;

namespace RockBot.Host.Tests;

/// <summary>
/// #884: every caller that asks "did this call change something?" follows an MCP tool's explicit
/// annotation (#872) and the operator's <see cref="ConsequentialActionGateOptions.ConsequentialTools"/>,
/// as the action gate does. For each caller, an annotated tool with no write verb counts as a change,
/// and an explicitly read-only tool with a write verb doesn't.
/// </summary>
[TestClass]
public class ToolEffectClassifierTests
{
    /// <summary>Annotated as writing; its name has no write verb.</summary>
    private const string Browser = "foragent__browser_task";

    /// <summary>Annotated read-only; "execute" reads as a write.</summary>
    private const string Query = "db__execute_query";

    private const string BrowserViaProxy = "server_name=foragent, tool_name=browser_task";

    /// <summary>Hints keyed by server/tool, resolved from typed names and mcp_invoke_tool arguments.</summary>
    internal sealed class FixedHints(Dictionary<string, ToolEffect> hints) : IToolEffectHints
    {
        public ToolEffect? Lookup(string toolName, string? arguments)
        {
            string key;
            if (toolName == ToolSideEffects.McpInvokeToolName)
            {
                if (!ToolSideEffects.TryParseMcpInvokeTarget(arguments, out var server, out var tool)) return null;
                key = $"{server}/{tool}";
            }
            else
            {
                var sep = toolName.IndexOf("__", StringComparison.Ordinal);
                if (sep < 0) return null;
                key = $"{toolName[..sep]}/{toolName[(sep + 2)..]}";
            }

            return hints.TryGetValue(key, out var effect) ? effect : null;
        }
    }

    internal static readonly FixedHints Hints = new(new()
    {
        ["foragent/browser_task"] = ToolEffect.Destructive,
        ["foragent/get_session_page"] = ToolEffect.Writes,
        ["db/execute_query"] = ToolEffect.ReadOnly,
        ["files/upload_preview"] = ToolEffect.ReadOnly,
    });

    internal static ToolEffectClassifier Classifier(params string[] consequentialTools)
    {
        var host = new AgentHostOptions();
        host.ConsequentialActionGate.ConsequentialTools = [.. consequentialTools];
        return new ToolEffectClassifier(Hints, Options.Create(host));
    }

    private static LoopToolCall Call(string name, string? args = null, bool ok = true) => new(name, args, ok);

    // ── The classifier ──────────────────────────────────────────────────────

    [TestMethod]
    [DataRow(Browser, null)]
    [DataRow("mcp_invoke_tool", BrowserViaProxy)]
    [DataRow("mcp_invoke_tool", """{"server_name":"foragent","tool_name":"browser_task","arguments":{}}""")]
    public void AnAnnotatedWrite_IsSideEffecting_ThoughItsNameHasNoWriteVerb(string tool, string? args)
    {
        Assert.IsFalse(ToolEffectClassifier.Heuristic.IsSideEffecting(tool, args), "the name heuristic reads it as a read");
        Assert.IsTrue(Classifier().IsSideEffecting(tool, args));
        Assert.IsTrue(Classifier().IsConsequential(tool, args));
    }

    [TestMethod]
    [DataRow(Query, null)]
    [DataRow("mcp_invoke_tool", "server_name=db, tool_name=execute_query")]
    public void AnAnnotatedRead_IsNotSideEffecting_ThoughItsNameHasAWriteVerb(string tool, string? args)
    {
        Assert.IsTrue(ToolEffectClassifier.Heuristic.IsSideEffecting(tool, args), "'execute' reads as a write");
        Assert.IsFalse(Classifier().IsSideEffecting(tool, args));
        Assert.IsFalse(Classifier().IsConsequential(tool, args));
    }

    [TestMethod]
    public void StructuredArguments_FollowTheAnnotation()
    {
        var browser = new Dictionary<string, object?>
        {
            ["server_name"] = JsonSerializer.SerializeToElement("foragent"),
            ["tool_name"] = JsonSerializer.SerializeToElement("browser_task"),
        };
        Assert.IsTrue(Classifier().IsSideEffecting("mcp_invoke_tool", browser, out var effective));
        Assert.AreEqual("browser_task", effective);

        var query = new Dictionary<string, object?> { ["server_name"] = "db", ["tool_name"] = "execute_query" };
        Assert.IsFalse(Classifier().IsSideEffecting("mcp_invoke_tool", query, out _));
        Assert.IsFalse(Classifier().IsSideEffecting(Query, (IEnumerable<KeyValuePair<string, object?>>?)null, out _));
    }

    [TestMethod]
    public void AConsequentialToolsMatch_IsAChange_EvenOverAReadOnlyAnnotation()
    {
        var effects = Classifier("db/execute_query", "send_sms");

        Assert.IsTrue(effects.IsSideEffecting(Query));
        Assert.IsTrue(effects.IsSideEffecting("send_sms"), "a local tool listed by the operator");
        Assert.IsFalse(effects.IsKnownReadOnly("db", "execute_query"));
    }

    [TestMethod]
    public void LocalTools_KeepTheirNameReading()
    {
        var effects = Classifier();

        Assert.IsTrue(effects.IsSideEffecting("file_write", "path=a.md"));
        Assert.IsFalse(effects.IsSideEffecting("save_memory"), "the agent's own bookkeeping");
        Assert.IsFalse(effects.IsSideEffecting("file_read"));
        Assert.IsNull(effects.Explicit("file_write", "path=a.md"));
    }

    [TestMethod]
    public void IsKnownReadOnly_AnnotationsOnlyTighten()
    {
        // #848's check runs unreviewed: a server's readOnlyHint can't admit a tool named as a write.
        var effects = Classifier();

        Assert.IsFalse(effects.IsKnownReadOnly("db", "execute_query"), "annotated read-only, named as a write");
        Assert.IsFalse(effects.IsKnownReadOnly(null, Query));

        Assert.IsTrue(ToolEffectClassifier.Heuristic.IsKnownReadOnly("foragent", "get_session_page"));
        Assert.IsFalse(effects.IsKnownReadOnly("foragent", "get_session_page"), "annotated as writing");
        Assert.IsFalse(effects.IsKnownReadOnly(null, "foragent__get_session_page"), "a typed name resolves without a server");
        Assert.IsFalse(Classifier("mail/search_messages").IsKnownReadOnly("mail", "search_messages"), "listed by the operator");

        Assert.IsTrue(effects.IsKnownReadOnly("mail", "search_messages"), "no annotation: the name decides");
    }

    [TestMethod]
    [DataRow("calendar__create_event", null)]
    [DataRow("calendar__list_events", null)]
    [DataRow("mcp_invoke_tool", "server_name=m, tool_name=send_mail")]
    [DataRow("file_write", "path=x")]
    [DataRow("create_schedule", null)]
    [DataRow("spawn_workers", null)]
    public void TheHeuristicClassifier_MatchesTheStaticHelpers(string tool, string? args)
    {
        var call = Call(tool, args);
        Assert.AreEqual(ToolSideEffects.IsSideEffecting(tool, args), ToolEffectClassifier.Heuristic.IsSideEffecting(tool, args));
        Assert.AreEqual(ToolSideEffects.IsSideEffecting(call), ToolEffectClassifier.Heuristic.IsSideEffecting(call));
        Assert.AreEqual(ConsequentialActions.IsConsequential(tool, args), ToolEffectClassifier.Heuristic.IsConsequential(tool, args));
        Assert.AreEqual(ConsequentialActions.IsSucceededConsequential(call), ToolEffectClassifier.Heuristic.IsSucceededConsequential(call));
    }

    // ── Completion evaluator ────────────────────────────────────────────────

    private const string NeutralReply = "Here is what the page shows about the order.";

    [TestMethod]
    public void Decide_AnAnnotatedWrite_TriggersTheSideEffectCheck()
    {
        IReadOnlyList<LoopToolCall> calls = [Call(Browser)];

        Assert.AreNotEqual(CompletionEvalTrigger.SideEffect,
            CompletionEvalTriggers.Decide(NeutralReply, "what does the page say?", calls, false));
        Assert.AreEqual(CompletionEvalTrigger.SideEffect,
            CompletionEvalTriggers.Decide(NeutralReply, "what does the page say?", calls, false, effects: Classifier()));
    }

    [TestMethod]
    public void Decide_AnAnnotatedRead_DoesNotTriggerTheSideEffectCheck()
    {
        IReadOnlyList<LoopToolCall> calls = [Call(Query)];

        Assert.AreEqual(CompletionEvalTrigger.SideEffect,
            CompletionEvalTriggers.Decide(NeutralReply, "how many orders?", calls, false));
        Assert.AreNotEqual(CompletionEvalTrigger.SideEffect,
            CompletionEvalTriggers.Decide(NeutralReply, "how many orders?", calls, false, effects: Classifier()));
    }

    [TestMethod]
    public void ExternalChanges_FollowTheAnnotations()
    {
        IReadOnlyList<LoopToolCall> calls = [Call(Browser), Call(Query), Call("mcp_invoke_tool", BrowserViaProxy)];

        var heuristic = CompletionEvalTriggers.ExternalChanges(calls);
        CollectionAssert.AreEqual(new[] { $"{Query} → execute_query" }, heuristic.ToArray());

        var annotated = CompletionEvalTriggers.ExternalChanges(calls, effects: Classifier());
        CollectionAssert.AreEqual(new[] { $"{Browser} → browser_task", "mcp_invoke_tool → browser_task" }, annotated.ToArray());
    }

    [TestMethod]
    public void SummarizeForRelay_MarksAnnotatedChanges()
    {
        IReadOnlyList<LoopToolCall> calls = [Call(Browser), Call(Query)];

        var summary = CompletionEvalTriggers.SummarizeForRelay(calls, effects: Classifier());

        Assert.IsTrue(summary[0].ChangesState, Browser);
        Assert.IsFalse(summary[1].ChangesState, Query);
        Assert.IsTrue(ConsequentialActions.IsSucceededConsequential(summary[0]), "the relayed scope sees it as a change");
        Assert.IsFalse(ConsequentialActions.IsSucceededConsequential(summary[1]));
    }

    [TestMethod]
    public void ExternalChanges_ByASubagent_IncludeOperatorListedTools()
    {
        var host = new AgentHostOptions();
        host.ConsequentialActionGate.ExternalTools = ["post_webhook"];
        host.ConsequentialActionGate.ConsequentialTools = ["send_sms"];
        var effects = new ToolEffectClassifier(Hints, Options.Create(host));
        IReadOnlyList<LoopToolCall> own = [Call("post_webhook", "url=x"), Call("send_sms", "to=x"), Call("file_write", "path=x")];
        var relayed = new RelayedSubagentWork("t1",
            CompletionEvalTriggers.SummarizeForRelay(own, effects: effects), null);

        var changes = CompletionEvalTriggers.ExternalChanges([], [relayed], effects);

        CollectionAssert.AreEqual(new[] { "subagent t1: post_webhook", "subagent t1: send_sms" }, changes.ToArray());
        Assert.AreEqual(changes.Count, CompletionEvalTriggers.ExternalChanges(own, effects: effects).Count,
            "the same calls made by the agent itself");
        Assert.AreEqual(0, CompletionEvalTriggers.ExternalChanges([], [relayed]).Count, "the heuristic counts MCP calls only");
    }

    [TestMethod]
    public void TheEvaluatorMessage_TagsAnnotatedChanges()
    {
        var input = new CompletionEvalTriggers.EvaluatorInput(
            ["post the form"], null, null, NeutralReply, [Call(Browser), Call(Query)],
            CompletionEvalTrigger.SideEffect, Effects: Classifier());

        var message = CompletionEvalTriggers.BuildEvaluatorUserMessage(input);

        StringAssert.Contains(message, $"- {Browser} → browser_task (ok, changes state)");
        StringAssert.Contains(message, $"- {Query} → execute_query (ok)");
    }

    [TestMethod]
    public void RepromptGuidance_ForABareClaim_CountsAnAnnotatedWrite()
    {
        IReadOnlyList<LoopToolCall> calls = [Call(Browser)];

        StringAssert.Contains(CompletionEvalTriggers.RepromptGuidance(CompletionEvalTrigger.BareClaim, calls),
            "no tool call this turn changed anything");
        Assert.AreEqual(string.Empty,
            CompletionEvalTriggers.RepromptGuidance(CompletionEvalTrigger.BareClaim, calls, effects: Classifier()));
    }

    [TestMethod]
    public void TheCompletionCheckRequest_MarksAnnotatedChanges()
    {
        var request = CompletionCheckClassifier.BuildRequest(NeutralReply, "post it", [Call(Browser), Call(Query)], Classifier());

        var calls = (List<string>)((IDictionary<string, object?>)request.State)["tool_calls_this_turn"]!;
        CollectionAssert.AreEqual(
            new[] { "browser_task: succeeded, changed state", "execute_query: succeeded" },
            calls.ToArray());
    }

    // ── Tier escalation ─────────────────────────────────────────────────────

    [TestMethod]
    public void TierEscalation_AnAnnotatedWrite_Escalates()
    {
        var typed = new TierEscalationContext.State(ModelTier.Low, effects: Classifier());
        typed.ObserveToolCall(Browser, null);
        Assert.AreEqual(ModelTier.Balanced, typed.EscalatedTo);

        var proxied = new TierEscalationContext.State(ModelTier.Low, effects: Classifier());
        proxied.ObserveToolCall("mcp_invoke_tool",
            new Dictionary<string, object?> { ["server_name"] = "foragent", ["tool_name"] = "browser_task" });
        Assert.AreEqual(ModelTier.Balanced, proxied.EscalatedTo);

        var heuristic = new TierEscalationContext.State(ModelTier.Low);
        heuristic.ObserveToolCall(Browser, null);
        Assert.IsNull(heuristic.EscalatedTo, "the name alone reads as a read");
    }

    [TestMethod]
    public void TierEscalation_AnAnnotatedRead_DoesNotEscalate()
    {
        var annotated = new TierEscalationContext.State(ModelTier.Low, effects: Classifier());
        annotated.ObserveToolCall(Query, null);
        Assert.IsNull(annotated.EscalatedTo);

        var heuristic = new TierEscalationContext.State(ModelTier.Low);
        heuristic.ObserveToolCall(Query, null);
        Assert.AreEqual(ModelTier.Balanced, heuristic.EscalatedTo, "'execute' reads as a write");
    }

    // ── Run fetch registry ──────────────────────────────────────────────────

    private static Dictionary<string, object?> Args(string query) => new() { ["query"] = query };

    [TestMethod]
    public void RunFetchRegistry_AnAnnotatedWrite_ForgetsItsServersReads()
    {
        foreach (var (effects, forgets) in new[] { (ToolEffectClassifier.Heuristic, false), (Classifier(), true) })
        {
            var registry = new RunFetchRegistry(TimeProvider.System, effects);
            registry.Observe("foragent__get_page", Args("orders"), true, "by A");
            registry.Observe(Browser, Args("submit the form"), true, "by A");

            var repeat = registry.Observe("foragent__get_page", Args("orders"), true, "by B", origin: null);
            Assert.AreEqual(forgets, repeat is null, forgets ? "annotated: the page may have changed" : "heuristic");
        }
    }

    [TestMethod]
    public void RunFetchRegistry_AnAnnotatedRead_IsTrackedAsAFetch()
    {
        foreach (var (effects, read) in new[] { (ToolEffectClassifier.Heuristic, false), (Classifier(), true) })
        {
            var registry = new RunFetchRegistry(TimeProvider.System, effects);
            registry.Observe("db__list_tables", Args("x"), true, "by A");
            registry.Observe(Query, Args("select 1"), true, "by A");

            Assert.AreEqual(read, registry.Observe("db__list_tables", Args("x"), true, "by B") is not null,
                read ? "a read-only query keeps the server's reads" : "heuristic: 'execute' forgets them");
            Assert.AreEqual(read, registry.Observe(Query, Args("select 1"), true, "by B") is not null,
                "a repeated read-only query is a duplicate fetch");
        }
    }

    // ── Session work registry ───────────────────────────────────────────────

    [TestMethod]
    public void SessionWork_AReadOnlyAnnotatedUpload_IsNotRecorded()
    {
        var args = new Dictionary<string, object?> { ["local_path"] = "drafts/deck.md", ["remote_path"] = "/deck.md" };

        Assert.AreEqual(1, SessionWorkRegistry.ClassifyToolCall("files__upload_preview", args).Count);
        Assert.AreEqual(0, SessionWorkRegistry.ClassifyToolCall("files__upload_preview", args, Classifier()).Count);

        var registry = new SessionWorkRegistry(toolEffects: Classifier());
        registry.RecordToolCall("s1", "files__upload_preview", args, succeeded: true);
        Assert.AreEqual(0, registry.GetSnapshot("s1").Artifacts.Count);
    }

    // ── Wiring ──────────────────────────────────────────────────────────────

    [TestMethod]
    public void TheHost_RegistersAClassifier_OverTheRegisteredHints()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRockBotHost(agent => agent.WithIdentity("my-agent"));
        services.AddSingleton<IToolEffectHints>(Hints);

        using var provider = services.BuildServiceProvider();
        var effects = provider.GetRequiredService<ToolEffectClassifier>();

        Assert.AreSame(Hints, effects.Hints);
        Assert.IsTrue(effects.IsSideEffecting(Browser));
    }

    // ── Action gate ─────────────────────────────────────────────────────────

    [TestMethod]
    public async Task TheGate_UsesTheSharedClassifier()
    {
        var host = new AgentHostOptions();
        var queue = new PendingApprovalGateTests.FakeQueue();
        var gate = new ConsequentialActionGate(Options.Create(host), pendingActions: queue, toolEffects: Classifier());
        var scope = new ActionGateScope(RunOrigin.UserTurn, UserRequestKind.InformationOnly);

        var held = await gate.CheckAsync(new GateCall(Browser, "task=post", """{"task":"post"}"""), scope);
        Assert.IsTrue(ConsequentialActions.IsPendingApproval(held), held);

        Assert.IsNull(await gate.CheckAsync(new GateCall(Query, "sql=x", """{"sql":"x"}"""), scope));
    }
}
