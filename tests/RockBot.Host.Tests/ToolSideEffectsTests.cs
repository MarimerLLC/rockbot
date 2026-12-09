using RockBot.Host;

namespace RockBot.Host.Tests;

/// <summary>The name-verb side-effect classification behind the evaluator's <c>side-effect</c> trigger (#666).</summary>
[TestClass]
public class ToolSideEffectsTests
{
    [TestMethod]
    public void DelegatesLater_InvokeAgentOnlyOutsideTheInlineScope()
    {
        // #916: in a subagent run invoke_agent returns its answer inline, so it is not a hand-off
        // (the completion check runs, and the fetch registry tracks it).
        Assert.IsTrue(ToolSideEffects.DelegatesLater("invoke_agent"));
        Assert.IsTrue(ToolSideEffects.DelegatesLater("spawn_subagent"));
        using (A2AInlineResultContext.Begin())
        {
            Assert.IsFalse(ToolSideEffects.DelegatesLater("invoke_agent"));
            Assert.IsTrue(ToolSideEffects.DelegatesLater("spawn_subagent"));
        }
    }

    [TestMethod]
    [DataRow("plan_set", null, true)]
    [DataRow("plan_update", null, true)]
    [DataRow("task_create", null, false)] // #921 alias, dropped in #931: no longer the agent's own
    [DataRow("task_update", null, false)]
    [DataRow("save_to_working_memory", null, true)]
    [DataRow("delete_memory", null, true)]
    [DataRow("report_progress", null, true)]
    [DataRow("mcp_invoke_tool", "server_name=x, tool_name=task_create", false)] // runs on an MCP server
    [DataRow("todo__task_create", null, false)]                                  // typed MCP wrapper
    [DataRow("spawn_workers", null, false)]       // hands real work to workers
    [DataRow("mcp_answer", null, false)]          // an answer delivered to the MCP caller
    [DataRow("file_write", null, false)]
    [DataRow("search_memory", null, false)]
    public void AgentOwnState(string name, string? args, bool expected)
    {
        Assert.AreEqual(expected, ToolSideEffects.IsAgentOwnState(new LoopToolCall(name, args, true)), $"{name} {args}");
    }

    [TestMethod]
    [DataRow("file_write", null)]
    [DataRow("file_edit", null)]
    [DataRow("file_delete", null)]
    [DataRow("attach_image", null)]
    [DataRow("attach_file", null)]
    [DataRow("create_schedule", null)]
    [DataRow("cancel_schedule", null)]
    [DataRow("send_email", null)]
    [DataRow("execute_python_script", null)]
    [DataRow("sharepoint__sharepoint_upload_file", null)]       // typed MCP wrapper
    [DataRow("calendar-mcp__createEvent", null)]               // camelCase tool part
    [DataRow("mcp_invoke_tool", "server_name=mail, tool_name=send_mail, arguments={}")]
    [DataRow("mcp_invoke_tool", "{\"server_name\":\"slides\",\"tool_name\":\"update_presentation\"}")]
    public void SideEffecting(string name, string? args)
    {
        Assert.IsTrue(ToolSideEffects.IsSideEffecting(name, args), $"{name} {args}");
    }

    [TestMethod]
    [DataRow("file_read", null)]
    [DataRow("file_list", null)]
    [DataRow("file_get_path", null)]
    [DataRow("web_search", null)]
    [DataRow("web_browse", null)]
    [DataRow("render_screenshot", null)]                        // a scratch PNG for the agent's own eyes
    [DataRow("get_file_base64", null)]
    [DataRow("list_completed", null)]
    [DataRow("search_memory", null)]
    [DataRow("mcp_list_services", null)]
    [DataRow("mcp_get_service_details", null)]
    [DataRow("calendar__list_events", null)]
    [DataRow("mcp_invoke_tool", "server_name=calendar, tool_name=list_events")]
    [DataRow("mcp_invoke_tool", null)]                          // no target: unknown, not counted
    // The agent's own bookkeeping is never a side effect.
    [DataRow("plan_set", null)]
    [DataRow("plan_update", null)]
    [DataRow("save_memory", null)]
    [DataRow("save_to_working_memory", null)]
    [DataRow("report_progress", null)]
    // Delegation is handled separately (the spawning loop is skipped).
    [DataRow("spawn_subagent", null)]
    [DataRow("invoke_agent", null)]
    public void NotSideEffecting(string name, string? args)
    {
        Assert.IsFalse(ToolSideEffects.IsSideEffecting(name, args), $"{name} {args}");
    }

    [TestMethod]
    [DataRow("mcp_invoke_tool")]
    [DataRow("calendar__list_events")]
    [DataRow("web_search")]
    [DataRow("file_read")]
    [DataRow("file_write")]
    [DataRow("spawn_subagent")]
    [DataRow("spawn_workers")]                // bookkeeping for side effects, but hands work to workers
    [DataRow("SpawnWorkers")]
    [DataRow("execute_python_script")]
    public void ThreadWork(string name)
    {
        Assert.IsTrue(ToolSideEffects.IsThreadWork(new LoopToolCall(name, null, true)), name);
    }

    [TestMethod]
    [DataRow("search_memory")]
    [DataRow("SearchMemory")]                 // PascalCase form some paths log
    [DataRow("search_working_memory")]
    [DataRow("GetFromWorkingMemory")]
    [DataRow("get_skill")]
    [DataRow("list_tool_guides")]
    [DataRow("save_memory")]
    [DataRow("SaveToWorkingMemory")]
    [DataRow("plan_set")]
    [DataRow("PlanUpdate")]
    [DataRow("convert_time")]                 // instant utility lookups
    [DataRow("ConvertTime")]
    [DataRow("get_agent_name")]
    [DataRow("ping")]
    [DataRow("")]
    public void NotThreadWork(string name)
    {
        // Context loading and bookkeeping happen on nearly every turn, small talk included (#729).
        Assert.IsFalse(ToolSideEffects.IsThreadWork(new LoopToolCall(name, null, true)), name);
    }

    [TestMethod]
    public void EffectiveToolName_UnwrapsProxiesAndTypedNames()
    {
        Assert.AreEqual("send_mail", ToolSideEffects.EffectiveToolName("mcp_invoke_tool", "server_name=m, tool_name=send_mail"));
        Assert.AreEqual("create_event", ToolSideEffects.EffectiveToolName("calendar__create_event", null));
        Assert.AreEqual("file_write", ToolSideEffects.EffectiveToolName("file_write", "path=x"));
    }
}
