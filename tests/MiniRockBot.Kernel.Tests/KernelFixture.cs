using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using MiniRockBot.Kernel.Store;
using MiniRockBot.Kernel.Workspace;

namespace MiniRockBot.Kernel.Tests;

/// <summary>A kernel on a temporary database with a scripted model under the alias <c>test</c>.</summary>
internal sealed class KernelFixture : IDisposable
{
    public KernelFixture(ScriptedChatClient? model = null, IEnumerable<AIFunction>? tools = null, string? databasePath = null, IChatClient? client = null, InMemorySandbox? sandbox = null)
    {
        Directory = databasePath is null
            ? Path.Combine(Path.GetTempPath(), "minirockbot-tests", Guid.NewGuid().ToString("N"))
            : Path.GetDirectoryName(databasePath)!;
        System.IO.Directory.CreateDirectory(Directory);
        DatabasePath = databasePath ?? Path.Combine(Directory, "kernel.db");

        Model = model ?? new ScriptedChatClient();
        Options = new KernelOptions { HomeTimeZone = "America/Chicago", MaxIterationsPerRun = 10, DefaultModel = "test" };
        Store = new KernelStore(DatabasePath);
        Sandbox = sandbox ?? new InMemorySandbox();
        Loop = new AgentLoop(
            Store,
            new ModelCatalog([new ModelEntry("test", client ?? Model, 100_000)]),
            new ToolSet(tools ?? []),
            new PromptBuilder(Options),
            new WorkspaceContextLoader(Sandbox, NullLogger<WorkspaceContextLoader>.Instance),
            Options,
            NullLogger<AgentLoop>.Instance);
    }

    /// <summary>Creates the database; call once before use.</summary>
    public async Task<KernelFixture> InitAsync()
    {
        await Store.InitializeAsync();
        return this;
    }

    public string Directory { get; }

    public string DatabasePath { get; }

    public ScriptedChatClient Model { get; }

    public KernelOptions Options { get; }

    public KernelStore Store { get; }

    public InMemorySandbox Sandbox { get; }

    public AgentLoop Loop { get; }

    public List<TurnEvent> Events { get; } = [];

    /// <summary>Creates a user session (if new) and runs one turn, collecting its events.</summary>
    public async Task RunAsync(string text, string sessionId = "s1", string model = "test")
    {
        await Store.GetOrCreateSessionAsync(sessionId, "user", model);
        await Loop.RunAsync(sessionId, text, e =>
        {
            lock (Events)
                Events.Add(e);
            return ValueTask.CompletedTask;
        }, CancellationToken.None);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
