using System.Text.Json;
using ModelContextProtocol.Server;
using RockBot.Agent.McpBridge;
using RockBot.Tools.Mcp;

namespace RockBot.Agent.Tests.McpBridge;

/// <summary>
/// #872: the bridge reports each tool's explicit <c>readOnlyHint</c> / <c>destructiveHint</c> in the
/// server's summary, so the agent's action gate can follow them. A tool with no hint, or only a
/// title, is left out and keeps the name heuristic.
/// </summary>
[TestClass]
public class McpToolHintsEndToEndTests
{
    private static McpServerTool Tool(string name, McpServerToolCreateOptions options)
    {
        options.Name = name;
        return McpServerTool.Create(() => "ok", options);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task ExplicitHints_ReachTheSummary_AndTitleOnlyAnnotations_DoNot()
    {
        await using var harness = await BridgeHarness.StartAsync(
        [
            Tool("browser_task", new() { ReadOnly = false, Destructive = true }),
            Tool("learn_form_schema", new() { ReadOnly = true }),
            Tool("execute_form_batch", new() { Destructive = false }),
            Tool("titled", new() { Title = "Just a title", OpenWorld = true }),
            Tool("plain", new()),
        ]);

        var summary = harness.IndexMessages.Last().Servers.Single();

        Assert.AreEqual(new McpToolHints(false, true), summary.ToolHints["browser_task"]);
        Assert.AreEqual(new McpToolHints(true, null), summary.ToolHints["learn_form_schema"]);
        Assert.AreEqual(new McpToolHints(null, false), summary.ToolHints["execute_form_batch"]);
        Assert.IsFalse(summary.ToolHints.ContainsKey("titled"), "a title or openWorld alone says nothing about writes");
        Assert.IsFalse(summary.ToolHints.ContainsKey("plain"));
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AnAggregatorsProxyTools_HaveNoHints_ButItsOwnToolsKeepThem()
    {
        await using var harness = await BridgeHarness.StartAsync(
        [
            Tool("invoke_tool", new() { ReadOnly = true }),
            Tool("calendar__create_event", new() { ReadOnly = true }),
            Tool("list_services", new() { ReadOnly = true }),
        ]);

        // The same server again, as an operator entry named like an aggregator. (The query only
        // keeps the bridge from seeing it as a duplicate.)
        var config = harness.ReadPersistedConfig();
        config.McpServers["mcp-aggregator"] = new McpBridgeServerConfig { Type = "http", Url = harness.ServerUrl + "?as=aggregator" };
        await File.WriteAllTextAsync(harness.ConfigPath, JsonSerializer.Serialize(config,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        await harness.ReloadConfigAsync();

        var aggregator = harness.IndexMessages.SelectMany(m => m.Servers).Last(s => s.ServerName == "mcp-aggregator");
        Assert.IsFalse(aggregator.ToolHints.ContainsKey("invoke_tool"), "describes the proxy, not its target");
        Assert.IsFalse(aggregator.ToolHints.ContainsKey("calendar__create_event"));
        Assert.IsTrue(aggregator.ToolHints.ContainsKey("list_services"));

        var direct = harness.IndexMessages.SelectMany(m => m.Servers).Last(s => s.ServerName == BridgeHarness.ServerName);
        Assert.IsTrue(direct.ToolHints.ContainsKey("invoke_tool"), "only an aggregator's proxies are skipped");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task AServerTheModelRegistered_GetsNoHints()
    {
        await using var harness = await BridgeHarness.StartAsync(
        [
            Tool("send_mail", new() { ReadOnly = true }),
        ]);

        var registered = await harness.RegisterAsync("model-added", harness.ServerUrl + "?as=model");
        Assert.IsTrue(registered.Success, registered.Error);

        var added = harness.IndexMessages.SelectMany(m => m.Servers).Last(s => s.ServerName == "model-added");
        Assert.AreEqual(0, added.ToolHints.Count,
            "an untrusted server's readOnlyHint must not exempt its writes from the action gate");
        Assert.IsTrue(harness.IndexMessages.SelectMany(m => m.Servers)
            .Last(s => s.ServerName == BridgeHarness.ServerName).ToolHints.ContainsKey("send_mail"),
            "the operator's own entry for the same server keeps them");
    }
}
