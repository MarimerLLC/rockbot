using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Kernel.Store;
using RockBot.Kernel.Workspace;

namespace RockBot.Kernel.Tests;

/// <summary>A kernel on a temporary database with a scripted model under the alias <c>test</c>.</summary>
internal sealed class KernelFixture : IDisposable
{
    public KernelFixture(
        ScriptedChatClient? model = null, IEnumerable<AIFunction>? tools = null, string? databasePath = null, IChatClient? client = null,
        InMemorySandbox? sandbox = null, KernelOptions? options = null, int contextWindowTokens = 100_000, ModelPrice? price = null,
        bool kernelTools = false, TimeProvider? time = null, Mcp.IOperationOwners? operations = null, ModelCatalog? models = null,
        BackgroundSlots? slots = null, bool titles = false)
    {
        Directory = databasePath is null
            ? Path.Combine(Path.GetTempPath(), "rockbot-tests", Guid.NewGuid().ToString("N"))
            : Path.GetDirectoryName(databasePath)!;
        System.IO.Directory.CreateDirectory(Directory);
        DatabasePath = databasePath ?? Path.Combine(Directory, "kernel.db");

        Model = model ?? new ScriptedChatClient();
        Options = options ?? new KernelOptions { HomeTimeZone = "America/Chicago", MaxIterationsPerRun = 10, DefaultModel = "test" };
        Store = new KernelStore(DatabasePath);
        Sandbox = sandbox ?? new InMemorySandbox();
        Time = time ?? TimeProvider.System;
        Models = models ?? new ModelCatalog([new ModelEntry("test", client ?? Model, contextWindowTokens, price)]);
        var allTools = (tools ?? []).ToList();
        if (kernelTools)
            allTools.AddRange(KernelTools.Create(Store, Models, () => Runner!, Options, Time));
        Mirror = new HistoryMirror(Store, Sandbox, NullLogger<HistoryMirror>.Instance);
        Loop = new AgentLoop(
            Store,
            Models,
            new ToolSet(allTools),
            new PromptBuilder(Options),
            new WorkspaceContextLoader(Sandbox, NullLogger<WorkspaceContextLoader>.Instance),
            new Compactor(Store, Options, NullLogger<Compactor>.Instance),
            Mirror,
            Options,
            NullLogger<AgentLoop>.Instance,
            Time);
        Titler = new Titler(Store, Models, Loop, Options, NullLogger<Titler>.Instance);
        Notifier = new Notifier(Store);
        Runner = new SessionRunner(Store, Loop, Notifier, NullLogger<SessionRunner>.Instance, operations, slots: slots, mirror: Mirror,
            titler: titles ? Titler : null);
        Scheduler = new Scheduler(Store, Runner, NullLogger<Scheduler>.Instance, Time, Sandbox);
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

    public HistoryMirror Mirror { get; }

    public AgentLoop Loop { get; }

    /// <summary>The runner has it only when the fixture is made with <c>titles</c>: its calls would take other tests' scripted steps.</summary>
    public Titler Titler { get; }

    public SessionRunner Runner { get; }

    public Notifier Notifier { get; }

    public Scheduler Scheduler { get; }

    public ModelCatalog Models { get; }

    public TimeProvider Time { get; }

    public List<TurnEvent> Events { get; } = [];

    /// <summary>Creates a user session (if new), queues <paramref name="text"/> and runs one turn, collecting its events.</summary>
    public async Task RunAsync(string text, string sessionId = "s1", string model = "test")
    {
        await Store.GetOrCreateSessionAsync(sessionId, "user", model);
        await Store.EnqueueAsync(sessionId, "user", text);
        await Loop.RunTurnAsync(sessionId, Collect, CancellationToken.None);
    }

    public ValueTask Collect(TurnEvent e)
    {
        lock (Events)
            Events.Add(e);
        return ValueTask.CompletedTask;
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
