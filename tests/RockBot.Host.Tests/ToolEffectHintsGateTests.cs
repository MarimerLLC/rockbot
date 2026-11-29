using Microsoft.Extensions.Options;
using RockBot.Llm;

namespace RockBot.Host.Tests;

/// <summary>
/// #872: an MCP tool's explicit <c>readOnlyHint</c> / <c>destructiveHint</c> (<see cref="IToolEffectHints"/>)
/// overrides the gate's verb heuristic in both directions, and the operator's
/// <see cref="ConsequentialActionGateOptions.ConsequentialTools"/> globs gate a tool whatever it says.
/// Once a call counts as consequential, the #871 rules apply to it as to any other.
/// </summary>
[TestClass]
public class ToolEffectHintsGateTests
{
    private const string Typed = "foragent__browser_task";
    private static readonly ActionGateScope InfoOnly = new(RunOrigin.UserTurn, UserRequestKind.InformationOnly);

    /// <summary>Hints keyed by server/tool, resolved from typed names and mcp_invoke_tool arguments.</summary>
    private sealed class FixedHints(Dictionary<string, ToolEffect> hints) : IToolEffectHints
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

    private static readonly FixedHints Hints = new(new()
    {
        ["foragent/browser_task"] = ToolEffect.Destructive,
        ["foragent/execute_form_batch"] = ToolEffect.Writes,
        ["foragent/learn_form_schema"] = ToolEffect.ReadOnly,
        ["db/execute_query"] = ToolEffect.ReadOnly,
    });

    // ── Classification ──────────────────────────────────────────────────────

    [TestMethod]
    [DataRow(Typed, null)]
    [DataRow("mcp_invoke_tool", "server_name=foragent, tool_name=browser_task, arguments={}")]
    [DataRow("mcp_invoke_tool", """{"server_name":"foragent","tool_name":"browser_task","arguments":{"task":"post"}}""")]
    [DataRow("mcp_invoke_tool", """{"serverName":"foragent","tool_name":"browser_task"}""")]
    public void AToolAnnotatedAsWriting_IsConsequential_ThoughItsNameHasNoWriteVerb(string tool, string? args)
    {
        Assert.IsFalse(ConsequentialActions.IsConsequential(tool, args), "the name heuristic alone lets it through");
        Assert.IsTrue(ConsequentialActions.IsConsequential(tool, args, null, Hints));
    }

    [TestMethod]
    public void AnExplicitReadOnlyHint_ExemptsAToolWithAWriteVerb()
    {
        Assert.IsTrue(ConsequentialActions.IsConsequential("db__execute_query", null), "'execute' reads as a write");
        Assert.IsFalse(ConsequentialActions.IsConsequential("db__execute_query", null, null, Hints));
        Assert.IsFalse(ConsequentialActions.IsConsequential("foragent__learn_form_schema", null, null, Hints));
    }

    [TestMethod]
    public void NoHint_KeepsTheHeuristic()
    {
        Assert.IsTrue(ConsequentialActions.IsConsequential("calendar-mcp__create_event", null, null, Hints));
        Assert.IsFalse(ConsequentialActions.IsConsequential("calendar-mcp__list_events", null, null, Hints));
        Assert.IsFalse(ConsequentialActions.IsConsequential("mcp_invoke_tool", "server_name=other, tool_name=browser_task", null, Hints));
    }

    [TestMethod]
    public void HintsApplyOnlyToMcpCalls()
    {
        var native = new FixedHints(new() { ["x/send_sms"] = ToolEffect.ReadOnly });
        Assert.IsTrue(ConsequentialActions.IsConsequential("send_sms", null, ["send_sms"], native));
        Assert.IsTrue(ConsequentialActions.IsConsequential("schedule_task", null, null, Hints));
    }

    [TestMethod]
    [DataRow("browser_task", Typed, null)]
    [DataRow("foragent/browser_task", Typed, null)]
    [DataRow("foragent/*", "mcp_invoke_tool", "server_name=foragent, tool_name=browser_task")]
    [DataRow("BROWSER_*", "mcp_invoke_tool", """{"server_name":"foragent","tool_name":"browser_task"}""")]
    public void AConsequentialToolsGlob_GatesANoVerbTool(string pattern, string tool, string? args)
    {
        Assert.IsFalse(ConsequentialActions.IsConsequential(tool, args));
        Assert.IsTrue(ConsequentialActions.IsConsequential(tool, args, null, hints: null, consequentialTools: [pattern]));
    }

    /// <summary>Resolves a sanitized typed name to the real server and tool, as the MCP catalog does.</summary>
    private sealed class ResolvingHints : IToolEffectHints
    {
        public ToolEffect? Lookup(string toolName, string? arguments) => null;

        public (string Server, string Tool)? Resolve(string toolName, string? arguments) =>
            toolName == "microsoft-learn__docs-search" ? ("microsoft.learn", "docs.search") : null;
    }

    [TestMethod]
    [DataRow("microsoft.learn/docs.search")]
    [DataRow("docs.search")]
    [DataRow("microsoft.learn/*")]
    public void AConsequentialToolsGlob_MatchesATypedCall_ByTheRealNames(string pattern)
    {
        Assert.IsFalse(ConsequentialActions.IsConsequential("microsoft-learn__docs-search", null, null, hints: null, [pattern]),
            "the sanitized name alone doesn't match");
        Assert.IsTrue(ConsequentialActions.IsConsequential("microsoft-learn__docs-search", null, null, new ResolvingHints(), [pattern]));
        Assert.IsTrue(ConsequentialActions.IsConsequential("mcp_invoke_tool",
            "server_name=microsoft.learn, tool_name=docs.search", null, hints: null, [pattern]));
    }

    [TestMethod]
    public void AConsequentialToolsGlob_WinsOverAReadOnlyHint()
    {
        Assert.IsTrue(ConsequentialActions.IsConsequential("db__execute_query", null, null, Hints, ["db/execute_query"]));
        Assert.IsFalse(ConsequentialActions.IsConsequential("db__execute_query", null, null, Hints, ["other/*"]));
    }

    [TestMethod]
    public void TheSharedParser_ReadsBothArgumentForms()
    {
        Assert.IsTrue(ToolSideEffects.TryParseMcpInvokeTarget("server_name=foragent, tool_name=browser_task", out var s1, out var t1));
        Assert.AreEqual(("foragent", "browser_task"), (s1, t1));
        Assert.IsTrue(ToolSideEffects.TryParseMcpInvokeTarget("""{"serverName":"foragent","tool_name":"browser_task"}""", out var s2, out var t2));
        Assert.AreEqual(("foragent", "browser_task"), (s2, t2));
        Assert.IsFalse(ToolSideEffects.TryParseMcpInvokeTarget("tool_name=browser_task", out _, out _));
    }

    // ── The gate ────────────────────────────────────────────────────────────

    [TestMethod]
    public async Task TheGate_HoldsAnAnnotatedBrowserTask_OnAnInformationOnlyTurn()
    {
        var queue = new PendingApprovalGateTests.FakeQueue();
        var gate = Gate(queue: queue, hints: Hints);

        var result = await gate.CheckAsync(new GateCall(Typed, "task=post", """{"task":"post"}"""), InfoOnly);

        Assert.IsTrue(ConsequentialActions.IsPendingApproval(result), result);
        Assert.AreEqual("browser_task", queue.Requests.Single().EffectiveToolName);
    }

    [TestMethod]
    public async Task WithoutHints_TheGate_LetsBrowserTaskThrough_AsBefore()
    {
        Assert.IsNull(await Gate(queue: new PendingApprovalGateTests.FakeQueue())
            .CheckAsync(new GateCall(Typed, "task=post", """{"task":"post"}"""), InfoOnly));
    }

    [TestMethod]
    public async Task AnAskRuleOnBrowserTask_HoldsIt_EvenWhenTheUserAskedForIt()
    {
        var queue = new PendingApprovalGateTests.FakeQueue();
        var rules = new FixedRules(new ActionRuleSet([new ActionRule { Id = "browse", Tool = "browser_task", Level = ActionAutonomyLevel.Ask }]));
        var gate = Gate(queue: queue, hints: Hints, rules: rules);

        var result = await gate.CheckAsync(
            new GateCall("mcp_invoke_tool", "server_name=foragent, tool_name=browser_task",
                """{"server_name":"foragent","tool_name":"browser_task","arguments":{"task":"post"}}"""),
            new ActionGateScope(RunOrigin.UserTurn, UserRequestKind.Instruction));

        Assert.IsTrue(ConsequentialActions.IsPendingApproval(result), result);
        Assert.AreEqual("browse", queue.Requests.Single().RuleId);
    }

    [TestMethod]
    public async Task AScheduledRun_StillRunsAnAnnotatedBrowserTask_ByDefault()
    {
        var queue = new PendingApprovalGateTests.FakeQueue();

        Assert.IsNull(await Gate(queue: queue, hints: Hints)
            .CheckAsync(new GateCall(Typed, "task=post", """{"task":"post"}"""), ActionGateScope.ForScheduledTask));
        Assert.AreEqual(0, queue.Requests.Count);
    }

    [TestMethod]
    public async Task TheConsequentialToolsOption_GatesThroughTheGate()
    {
        var host = new AgentHostOptions();
        host.ConsequentialActionGate.ConsequentialTools = ["foragent/browser_task"];
        var queue = new PendingApprovalGateTests.FakeQueue();
        var gate = new ConsequentialActionGate(Options.Create(host), pendingActions: queue);

        var result = await gate.CheckAsync(new GateCall(Typed, "task=post", """{"task":"post"}"""), InfoOnly);

        Assert.IsTrue(ConsequentialActions.IsPendingApproval(result), result);
    }

    private static ConsequentialActionGate Gate(
        PendingApprovalGateTests.FakeQueue? queue = null, IToolEffectHints? hints = null, IActionRuleSource? rules = null) =>
        new(Options.Create(new AgentHostOptions()), rules: rules, pendingActions: queue, effectHints: hints);

    private sealed class FixedRules(ActionRuleSet set) : IActionRuleSource
    {
        public ValueTask<ActionRuleSet> GetCurrentAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(set);
    }
}
