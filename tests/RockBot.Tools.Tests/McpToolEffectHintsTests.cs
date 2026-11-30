using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Host;
using RockBot.Tools.Mcp;
using RockBot.Tools.Mcp.Recovery;

namespace RockBot.Tools.Tests;

/// <summary>
/// <see cref="McpToolEffectHints"/> (#872): the bridge's per-tool annotations resolve for a typed
/// wrapper (through the catalog, or by typed name when the catalog doesn't hold it) and for
/// <c>mcp_invoke_tool</c> from its arguments; anything unknown gives null.
/// </summary>
[TestClass]
public class McpToolEffectHintsTests
{
    private static McpServerSummary Foragent() => new()
    {
        ServerName = "foragent",
        ToolNames = ["browser_task", "learn_form_schema", "execute_form_batch", "ping"],
        ToolHints = new()
        {
            ["browser_task"] = new McpToolHints(ReadOnly: false, Destructive: true),
            ["learn_form_schema"] = new McpToolHints(ReadOnly: true, Destructive: null),
            ["execute_form_batch"] = new McpToolHints(ReadOnly: null, Destructive: false),
        },
    };

    private static McpServerIndex Index(params McpServerSummary[] servers)
    {
        var index = new McpServerIndex();
        index.Apply(new McpServersIndexed { Servers = [.. servers] });
        return index;
    }

    [TestMethod]
    public void Hints_ApplyTheSpecDefaults()
    {
        Assert.IsNull(new McpToolHints(null, null).Effect, "no explicit hint: the heuristic decides");
        Assert.AreEqual(ToolEffect.ReadOnly, new McpToolHints(true, null).Effect);
        Assert.AreEqual(ToolEffect.ReadOnly, new McpToolHints(true, true).Effect, "read-only wins");
        Assert.AreEqual(ToolEffect.Destructive, new McpToolHints(false, null).Effect, "destructive defaults to true");
        Assert.AreEqual(ToolEffect.Writes, new McpToolHints(null, false).Effect, "readOnly defaults to false");
    }

    [TestMethod]
    [DataRow("server_name=foragent, tool_name=browser_task, arguments={}", ToolEffect.Destructive)]
    [DataRow("""{"server_name":"foragent","tool_name":"learn_form_schema"}""", ToolEffect.ReadOnly)]
    [DataRow("""{"serverName":"FORAGENT","tool_name":"Execute_Form_Batch"}""", ToolEffect.Writes)]
    public void McpInvokeTool_ResolvesFromItsArguments(string arguments, ToolEffect expected)
    {
        var hints = new McpToolEffectHints(Index(Foragent()));

        Assert.AreEqual(expected, hints.Lookup("mcp_invoke_tool", arguments));
    }

    [TestMethod]
    [DataRow("server_name=foragent, tool_name=ping")]
    [DataRow("server_name=elsewhere, tool_name=browser_task")]
    [DataRow("tool_name=browser_task")]
    [DataRow(null)]
    public void UnknownOrUnannotated_IsNull(string? arguments)
    {
        var hints = new McpToolEffectHints(Index(Foragent()));

        Assert.IsNull(hints.Lookup("mcp_invoke_tool", arguments));
    }

    [TestMethod]
    public void TypedName_IsResolvedAgain_AfterTheIndexChanges()
    {
        // #884: typed-name scans are cached, so the cache must follow index updates both ways.
        var index = Index();
        var hints = new McpToolEffectHints(index);
        var typed = McpWrapperNaming.For("foragent", "browser_task");

        Assert.IsNull(hints.Lookup(typed, null), "not indexed yet");
        index.Apply(new McpServersIndexed { Servers = [Foragent()] });
        Assert.AreEqual(ToolEffect.Destructive, hints.Lookup(typed, null), "a cached miss is dropped on update");

        index.Apply(new McpServersIndexed { Servers = [], RemovedServers = ["foragent"] });
        Assert.IsNull(hints.Resolve(typed, null), "a cached hit is dropped when the server goes");
    }

    [TestMethod]
    public void TypedName_ResolvesByTheNameTheCatalogWouldGive_WhenTheCatalogDoesNotHoldIt()
    {
        var hints = new McpToolEffectHints(Index(Foragent()));

        Assert.AreEqual(ToolEffect.Destructive, hints.Lookup(McpWrapperNaming.For("foragent", "browser_task"), null));
        Assert.AreEqual(ToolEffect.ReadOnly, hints.Lookup(McpWrapperNaming.For("foragent", "learn_form_schema"), null));
        Assert.IsNull(hints.Lookup(McpWrapperNaming.For("foragent", "ping"), null));
        Assert.IsNull(hints.Lookup("web_browse", null), "a native tool has no MCP hints");
    }

    [TestMethod]
    public void Resolve_GivesTheRealNames_ForASanitizedTypedName()
    {
        var hints = new McpToolEffectHints(Index(new McpServerSummary
        {
            ServerName = "microsoft.learn",
            ToolNames = ["docs.search"],
        }));

        Assert.AreEqual(("microsoft.learn", "docs.search"), hints.Resolve("microsoft-learn__docs-search", null));
        Assert.AreEqual(("microsoft.learn", "docs.search"),
            hints.Resolve("mcp_invoke_tool", "server_name=MICROSOFT.LEARN, tool_name=Docs.Search"),
            "the index's own spelling");
        Assert.IsNull(hints.Resolve("web_browse", null));
    }

    [TestMethod]
    public async Task TypedName_ResolvesThroughTheCatalog()
    {
        var summary = Foragent() with { ServerName = "for.agent" };
        var index = Index(summary);
        var cache = ToolSchemaCache.WithPrompts((_, _) => Task.FromResult<McpServerSurface?>(
            new McpServerSurface([new McpToolDefinition { Name = "browser_task", Description = "Drives a browser." }], [])));
        var identity = new AgentIdentity("test-agent");
        var publisher = new TrackingPublisher();
        var proxy = new McpToolProxy(publisher, new StubSubscriber(), identity, NullLogger<McpToolProxy>.Instance);
        var management = new McpManagementExecutor(index, proxy, publisher, new StubSubscriber(), identity,
            NullLogger<McpManagementExecutor>.Instance);
        var catalog = new McpWrapperCatalog(new ToolRegistry(), cache, management,
            Options.Create(new McpToolSurfaceOptions { WrapperMode = McpWrapperMode.Pinned }),
            NullLogger<McpWrapperCatalog>.Instance);
        await catalog.ApplyAsync(new McpServersIndexed { Servers = [summary] }, CancellationToken.None);

        var typed = catalog.Wrappers.Single().Name;
        var hints = new McpToolEffectHints(index, catalog);

        Assert.AreEqual(ToolEffect.Destructive, hints.Lookup(typed, null));
    }
}
