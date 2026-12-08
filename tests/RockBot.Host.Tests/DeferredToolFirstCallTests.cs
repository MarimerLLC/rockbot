using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Llm;
using RockBot.Memory;
using RockBot.Skills;

namespace RockBot.Host.Tests;

/// <summary>
/// The first call to a deferred tool, made by name before its family is in the list (#670). The model
/// hasn't seen the schema, so it guesses argument types: on 2026-12-08 a batch of nine
/// <c>edit_memory</c> calls each sent <c>replace_all: "false"</c>, every one failed to bind, and the
/// model was told only "Function failed."
/// </summary>
[TestClass]
public class DeferredToolFirstCallTests
{
    // As a provider hands them over: JSON elements, here a JSON string where the schema says boolean.
    private static Dictionary<string, object?> EditArgs(string id) => new()
    {
        ["id"] = System.Text.Json.JsonSerializer.SerializeToElement(id),
        ["replace_all"] = System.Text.Json.JsonSerializer.SerializeToElement("false"),
    };

    [TestMethod]
    public async Task DeferredToolCalledByName_WithAStringForABoolean_Runs()
    {
        var edited = new List<string>();
        var model = new Scripted(
            new FunctionCallContent("c1", "edit_memory", EditArgs("abc")),
            new FunctionCallContent("c2", "edit_memory", EditArgs("def")));

        await RunAsync(model, AIFunctionFactory.Create(
            (string id, bool replace_all = false) => { edited.Add(id); return $"edited {id} (replace_all={replace_all})"; },
            "edit_memory"));

        CollectionAssert.AreEqual(new[] { "abc", "def" }, edited);
        CollectionAssert.AreEqual(
            new[] { "edited abc (replace_all=False)", "edited def (replace_all=False)" }, Results(model));
    }

    [TestMethod]
    public async Task ToolThatThrows_TellsTheModelWhy()
    {
        var model = new Scripted(new FunctionCallContent("c1", "edit_memory", EditArgs("abc")));

        await RunAsync(model, AIFunctionFactory.Create(
            new Func<string, string>(id => throw new InvalidOperationException($"entry {id} is archived")),
            "edit_memory"));

        StringAssert.Contains(Results(model).Single(), "entry abc is archived");
    }

    private static async Task RunAsync(Scripted model, AIFunction editMemory)
    {
        var options = new ChatOptions
        {
            Tools =
            [
                AIFunctionFactory.Create((string name) => "guide " + name, "get_tool_guide"),
                AIFunctionFactory.Create(() => "x", "save_memory"),
                editMemory,
            ]
        };

        await CreateRunner(model).RunAsync(
            [new(ChatRole.System, "test"), new(ChatRole.User, "edit")],
            options, "session-" + Guid.NewGuid().ToString("N"),
            enableFollowUp: false, enableCompletionEval: false, cancellationToken: CancellationToken.None,
            deferRareTools: true);

        Assert.IsFalse(model.FirstRequestTools!.Contains("edit_memory"), "edit_memory starts out deferred");
    }

    private static List<string> Results(Scripted model) =>
        model.LastMessages!.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Select(r => r.Result?.ToString() ?? string.Empty).ToList();

    private static AgentLoopRunner CreateRunner(IChatClient model)
    {
        var profileOpts = Microsoft.Extensions.Options.Options.Create(new AgentProfileOptions
        {
            BasePath = Path.Combine(Path.GetTempPath(), "rockbot-defer-" + Guid.NewGuid().ToString("N"))
        });
        Directory.CreateDirectory(profileOpts.Value.BasePath);
        var clock = new AgentClock(new ConfigurationBuilder().Build(), profileOpts, NullLogger<AgentClock>.Instance);
        var behavior = new ModelBehavior();
        var hostOptions = Microsoft.Extensions.Options.Options.Create(new AgentHostOptions { DeferRareToolFamilies = true });
        var client = new RockBotFunctionInvokingChatClient(model, null, null, behavior,
            new LlmCostEstimator(
                Microsoft.Extensions.Options.Options.Create(new LlmPricingOptions
                {
                    ConfigPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "p.json")
                }),
                NullLogger<LlmCostEstimator>.Instance),
            null, hostOptions, NullLogger.Instance);

        return new AgentLoopRunner(new Llm(client), new NullWm(), behavior, new NullFeedback(), clock, hostOptions,
            new NullSkills(), Array.Empty<IServiceSearchIndex>(), new NullConv(), NullLogger<AgentLoopRunner>.Instance);
    }

    /// <summary>Answers the first request with <paramref name="calls"/> (one batch), then "done".</summary>
    private sealed class Scripted(params FunctionCallContent[] calls) : IChatClient
    {
        private int _n;
        public List<ChatMessage>? LastMessages { get; private set; }
        public List<string>? FirstRequestTools { get; private set; }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastMessages = messages.ToList();
            FirstRequestTools ??= options?.Tools?.Select(t => t.Name).ToList() ?? [];
            return Task.FromResult(_n++ == 0
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant, [.. calls]))
                : new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class Llm(IChatClient client) : ILlmClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken ct) => client.GetResponseAsync(messages, options, ct);
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ModelTier tier, ChatOptions? options, CancellationToken ct) => client.GetResponseAsync(messages, options, ct);
    }

    private sealed class NullFeedback : IFeedbackStore
    {
        public Task AppendAsync(FeedbackEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<FeedbackEntry>> GetBySessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FeedbackEntry>>([]);
        public Task<IReadOnlyList<FeedbackEntry>> QueryRecentAsync(DateTimeOffset since, int maxResults, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FeedbackEntry>>([]);
    }

    private sealed class NullConv : IConversationMemory
    {
        public Task AddTurnAsync(string sessionId, ConversationTurn turn, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<ConversationTurn>> GetTurnsAsync(string sessionId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ConversationTurn>>([]);
        public Task ClearAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListSessionsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class NullWm : IWorkingMemory
    {
        public Task SetAsync(string key, string value, TimeSpan? ttl = null, string? category = null, IReadOnlyList<string>? tags = null) => Task.CompletedTask;
        public Task<string?> GetAsync(string key) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<WorkingMemoryEntry>> ListAsync(string? prefix = null) => Task.FromResult<IReadOnlyList<WorkingMemoryEntry>>([]);
        public Task DeleteAsync(string key) => Task.CompletedTask;
        public Task ClearAsync(string? prefix = null) => Task.CompletedTask;
        public Task<IReadOnlyList<WorkingMemoryEntry>> SearchAsync(MemorySearchCriteria criteria, string? prefix = null) => Task.FromResult<IReadOnlyList<WorkingMemoryEntry>>([]);
    }

    private sealed class NullSkills : ISkillStore
    {
        public Task SaveAsync(Skill skill) => Task.CompletedTask;
        public Task<Skill?> GetAsync(string name) => Task.FromResult<Skill?>(null);
        public Task<IReadOnlyList<Skill>> ListAsync() => Task.FromResult<IReadOnlyList<Skill>>([]);
        public Task DeleteAsync(string name) => Task.CompletedTask;
        public Task<IReadOnlyList<Skill>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken = default, float[]? queryEmbedding = null) => Task.FromResult<IReadOnlyList<Skill>>([]);
    }
}
