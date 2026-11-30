using Microsoft.Extensions.Options;
using RockBot.Host;
using RockBot.Tools;

namespace RockBot.Wisp.Tests;

/// <summary>
/// #884: the wisp paths follow an MCP tool's explicit annotation (#872) and the operator's
/// <c>ConsequentialTools</c>, as the action gate does, when they ask whether a call changes something.
/// </summary>
[TestClass]
public sealed class WispToolEffectsTests
{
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

    private static ToolEffectClassifier Classifier(params string[] consequentialTools)
    {
        var host = new AgentHostOptions();
        host.ConsequentialActionGate.ConsequentialTools = [.. consequentialTools];
        return new ToolEffectClassifier(new FixedHints(new()
        {
            ["foragent/browser_task"] = ToolEffect.Destructive,
            ["mail/execute_query"] = ToolEffect.ReadOnly,
            ["mail/get_session_page"] = ToolEffect.Writes,
        }), Options.Create(host));
    }

    private static WispDefinition Def(params WispStep[] steps) => new() { Description = "gate", Steps = steps };

    private static WispStep Mcp(string id, string tool) =>
        new() { Id = id, Mode = StepMode.Direct, Gateway = GatewayType.Mcp, Server = "mail", Tool = tool };

    [TestMethod]
    public void SavedWisp_AReadOnlyAnnotation_DoesNotAdmitAToolNamedAsAWrite()
    {
        // The gate runs unreviewed (#848): annotations are the server's hints, so they only tighten.
        var def = Def(Mcp("query", "execute_query"));

        Assert.IsFalse(SavedWispRunner.InspectDefinition(def).ReadOnly, "'execute' is not named as a read");
        Assert.IsFalse(SavedWispRunner.InspectDefinition(def, Classifier()).ReadOnly);
    }

    [TestMethod]
    public void SavedWisp_AStepAnnotatedAsWriting_IsRefused_ThoughNamedAsARead()
    {
        var def = Def(Mcp("get", "get_session_page"));

        Assert.IsTrue(SavedWispRunner.InspectDefinition(def).ReadOnly, "the name reads as a read");
        var check = SavedWispRunner.InspectDefinition(def, Classifier());
        Assert.IsFalse(check.ReadOnly);
        StringAssert.Contains(check.Reason, "get_session_page");
    }

    [TestMethod]
    public void SavedWisp_AConsequentialToolsMatch_IsRefused_ThoughNamedAsARead()
    {
        var def = Def(Mcp("search", "search_messages"));

        Assert.IsTrue(SavedWispRunner.InspectDefinition(def, Classifier()).ReadOnly);
        Assert.IsFalse(SavedWispRunner.InspectDefinition(def, Classifier("mail/search_messages")).ReadOnly);
    }

    [TestMethod]
    public void AllStateChangesFailed_CountsAnAnnotatedWrite()
    {
        IReadOnlyList<LoopToolCall> calls = [new("foragent__browser_task", null, false)];

        Assert.IsNull(WispExecutor.AllStateChangesFailed(calls), "the name alone reads as a read");
        Assert.IsNotNull(WispExecutor.AllStateChangesFailed(calls, Classifier()));
    }

    [TestMethod]
    public void AllStateChangesFailed_IgnoresAReadOnlyAnnotatedCall()
    {
        IReadOnlyList<LoopToolCall> calls = [new("mail__execute_query", null, false)];

        Assert.IsNotNull(WispExecutor.AllStateChangesFailed(calls), "'execute' reads as a write");
        Assert.IsNull(WispExecutor.AllStateChangesFailed(calls, Classifier()));
    }
}
