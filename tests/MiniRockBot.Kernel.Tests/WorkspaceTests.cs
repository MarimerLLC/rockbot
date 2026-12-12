using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using MiniRockBot.Kernel.Store;
using MiniRockBot.Kernel.Workspace;

namespace MiniRockBot.Kernel.Tests;

[TestClass]
public sealed class WorkspaceTests
{
    [TestMethod]
    public void Read_NumbersLines_AndSaysWhenItShowsOnlySome()
    {
        var text = WorkspaceTools.Read("a.txt", "one\r\ntwo\nthree\n", offset: 2, limit: 1);

        Assert.AreEqual("     2\ttwo\n(lines 2-2 of 3)", text.ReplaceLineEndings("\n"));
    }

    [TestMethod]
    public void Read_PastTheEnd_IsAnError()
    {
        Assert.ThrowsExactly<SandboxException>(() => WorkspaceTools.Read("a.txt", "one\n", offset: 5, limit: 10));
    }

    [TestMethod]
    public void Edit_ReplacesTextThatOccursOnce()
    {
        Assert.AreEqual("a X c", WorkspaceTools.Edit("f", "a b c", "b", "X"));
    }

    [TestMethod]
    public void Edit_RefusesTextThatIsMissingOrRepeated()
    {
        StringAssert.Contains(Assert.ThrowsExactly<SandboxException>(() => WorkspaceTools.Edit("f", "a b", "z", "X")).Message, "not found");
        StringAssert.Contains(Assert.ThrowsExactly<SandboxException>(() => WorkspaceTools.Edit("f", "b b", "b", "X")).Message, "more than once");
    }

    [TestMethod]
    public void Shell_ReportsExitCodeAndStreams_OrTheTimeout()
    {
        var ok = WorkspaceTools.Shell(new ExecResult(2, false, "out\n", "err\n", null, null), 120);
        var late = WorkspaceTools.Shell(new ExecResult(null, true, "", "", null, null), 5);

        Assert.AreEqual("exit code: 2\nstdout:\nout\nstderr:\nerr", ok.ReplaceLineEndings("\n"));
        StringAssert.StartsWith(late, "timed out after 5 seconds");
    }

    [TestMethod]
    public async Task TheModel_WritesThenEditsThenReadsAFile_ThroughTheTools()
    {
        var model = new ScriptedChatClient()
            .CallTool("c1", "write", new() { ["path"] = "notes/a.md", ["content"] = "hello world\n" })
            .CallTool("c2", "edit", new() { ["path"] = "notes/a.md", ["old_text"] = "world", ["new_text"] = "there" })
            .CallTool("c3", "read", new() { ["path"] = "notes/a.md" })
            .ReplyText("Done.");
        var sandbox = new InMemorySandbox();
        using var fx = await new KernelFixture(model, WorkspaceTools.Create(sandbox), sandbox: sandbox).InitAsync();

        await fx.RunAsync("make a note");

        Assert.AreEqual("hello there\n", sandbox.Files["notes/a.md"]);
        var results = fx.Events.OfType<ToolCallFinished>().Select(e => e.Result).ToList();
        Assert.AreEqual("     1\thello there", results[2]);
    }

    [TestMethod]
    public async Task Shell_TellsTheCommandItsSessionAndRun_ForRb()
    {
        var model = new ScriptedChatClient().CallTool("c1", "shell", new() { ["command"] = "rb mcp search mail" }).ReplyText("Done.");
        var sandbox = new InMemorySandbox();
        using var fx = await new KernelFixture(model, WorkspaceTools.Create(sandbox), sandbox: sandbox).InitAsync();

        await fx.RunAsync("find mail tools");

        var environment = sandbox.Environments.Single()!;
        var started = fx.Events.OfType<RunStarted>().Single();
        Assert.AreEqual(started.SessionId, environment["MINIROCKBOT_SESSION"]);
        Assert.AreEqual(started.RunId, environment["MINIROCKBOT_RUN"]);
    }

    [TestMethod]
    public async Task AToolError_ReachesTheModelAsTheResult()
    {
        var model = new ScriptedChatClient().CallTool("c4", "read", new() { ["path"] = "missing.md" }).ReplyText("It is missing.");
        var sandbox = new InMemorySandbox();
        using var fx = await new KernelFixture(model, WorkspaceTools.Create(sandbox), sandbox: sandbox).InitAsync();

        await fx.RunAsync("read it");

        Assert.AreEqual("Error: 'missing.md' does not exist.", fx.Events.OfType<ToolCallFinished>().Single().Result);
    }

    [TestMethod]
    public async Task TheContext_ReadsAgentsMemoryAndSkillFrontMatter()
    {
        var sandbox = new InMemorySandbox();
        sandbox.Files["AGENTS.md"] = "Be brief.";
        sandbox.Files["memory/MEMORY.md"] = "- [color](color.md)";
        sandbox.Files["skills/brew/SKILL.md"] = "---\nname: brew-coffee\ndescription: \"Make coffee\"\n---\nSteps";
        sandbox.Files["skills/bare/SKILL.md"] = "Just steps";
        sandbox.Files["skills/empty/notes.txt"] = "no skill file";

        var context = await Loader(sandbox).LoadAsync(CancellationToken.None);

        Assert.AreEqual("Be brief.", context.Agents);
        Assert.AreEqual("- [color](color.md)", context.Memory);
        CollectionAssert.AreEqual(
            new[] { new SkillSummary("bare", "(no description)", "skills/bare/SKILL.md"), new SkillSummary("brew-coffee", "Make coffee", "skills/brew/SKILL.md") },
            context.Skills.ToArray());
    }

    [TestMethod]
    public async Task AnUnreadableSkill_IsListedWithTheReason_AndTheRestStillLoad()
    {
        var sandbox = new FailingPathSandbox("skills/bad/SKILL.md", "passes through a link");
        sandbox.Files["AGENTS.md"] = "Be brief.";
        sandbox.Files["skills/bad/SKILL.md"] = "x";
        sandbox.Files["skills/good/SKILL.md"] = "---\ndescription: works\n---";

        var context = await Loader(sandbox).LoadAsync(CancellationToken.None);

        Assert.IsNull(context.Error);
        Assert.AreEqual("Be brief.", context.Agents);
        Assert.AreEqual("(unreadable: passes through a link)", context.Skills.Single(s => s.Name == "bad").Description);
        Assert.AreEqual("works", context.Skills.Single(s => s.Name == "good").Description);
    }

    [TestMethod]
    public void Read_StopsBeforeItsCharacterCap_AndSaysWhereToGoOn()
    {
        var line = new string('x', 1000);
        var text = string.Join("\n", Enumerable.Repeat(line, 200));

        var result = WorkspaceTools.Read("big.txt", text, offset: 1, limit: 2000);

        Assert.IsLessThanOrEqualTo(WorkspaceTools.MaxReadChars + 100, result.Length);
        StringAssert.EndsWith(result, " of 200)");
    }

    [TestMethod]
    public async Task ParallelEditsToOneFile_AllLand()
    {
        var model = new ScriptedChatClient()
            .Reply(
                new FunctionCallContent("e1", "edit", new Dictionary<string, object?> { ["path"] = "f.md", ["old_text"] = "a", ["new_text"] = "A" }),
                new FunctionCallContent("e2", "edit", new Dictionary<string, object?> { ["path"] = "f.md", ["old_text"] = "b", ["new_text"] = "B" }),
                new FunctionCallContent("e3", "edit", new Dictionary<string, object?> { ["path"] = "f.md", ["old_text"] = "c", ["new_text"] = "C" }))
            .ReplyText("Done.");
        var sandbox = new SlowSandbox();
        sandbox.Files["f.md"] = "a b c";
        using var fx = await new KernelFixture(model, WorkspaceTools.Create(sandbox), sandbox: sandbox).InitAsync();

        await fx.RunAsync("capitalize");

        Assert.AreEqual("A B C", sandbox.Files["f.md"]);
    }

    /// <summary>Reads take a moment, so unserialized edits would interleave.</summary>
    private sealed class SlowSandbox : InMemorySandbox
    {
        public override async Task<string?> ReadFileAsync(string path, CancellationToken ct)
        {
            var text = await base.ReadFileAsync(path, ct);
            await Task.Delay(50, ct);
            return text;
        }
    }

    private sealed class FailingPathSandbox(string failingPath, string message) : InMemorySandbox
    {
        public override Task<string?> ReadFileAsync(string path, CancellationToken ct) =>
            path == failingPath ? throw new SandboxException(message) : base.ReadFileAsync(path, ct);
    }

    [TestMethod]
    public async Task AnUnreachableWorkspace_GivesAContextThatSaysSo()
    {
        var sandbox = new InMemorySandbox { Unreachable = "connection refused" };

        var context = await Loader(sandbox).LoadAsync(CancellationToken.None);

        Assert.AreEqual("connection refused", context.Error);
    }

    [TestMethod]
    public async Task TheSystemPrompt_CarriesTheWorkspaceFiles_ReadFreshForEachModelCall()
    {
        var model = new ScriptedChatClient()
            .CallTool("c5", "write", new() { ["path"] = "AGENTS.md", ["content"] = "Answer in French." })
            .ReplyText("D'accord.");
        var sandbox = new InMemorySandbox();
        sandbox.Files["memory/MEMORY.md"] = "- favorite color: blue";
        using var fx = await new KernelFixture(model, WorkspaceTools.Create(sandbox), sandbox: sandbox).InitAsync();

        await fx.RunAsync("from now on, French");

        var first = model.Requests[0][0].Text.ReplaceLineEndings("\n");
        var second = model.Requests[1][0].Text.ReplaceLineEndings("\n");
        StringAssert.Contains(first, "- favorite color: blue");
        StringAssert.Contains(first, "# AGENTS.md\n\n(The file does not exist yet.)");
        StringAssert.Contains(second, "# AGENTS.md\n\nAnswer in French.");
    }

    [TestMethod]
    public async Task ALongFile_IsCutInThePrompt()
    {
        var sandbox = new InMemorySandbox();
        sandbox.Files["AGENTS.md"] = new string('x', WorkspaceContextLoader.MaxFileChars + 10);

        var context = await Loader(sandbox).LoadAsync(CancellationToken.None);

        StringAssert.EndsWith(context.Agents, "read the rest with the read tool.]");
    }

    [TestMethod]
    public void AnUnreadableWorkspace_IsNamedInThePrompt()
    {
        var builder = new PromptBuilder(new KernelOptions { HomeTimeZone = "UTC" });
        var session = new SessionInfo("s1", "user", null, "test", DateTimeOffset.UnixEpoch);

        var system = builder.Build(session, [], WorkspaceContext.Empty with { Error = "down" }, DateTimeOffset.UnixEpoch)[0].Text;

        StringAssert.Contains(system, "The workspace could not be read for this prompt: down");
    }

    private static WorkspaceContextLoader Loader(ISandbox sandbox) => new(sandbox, NullLogger<WorkspaceContextLoader>.Instance);
}
