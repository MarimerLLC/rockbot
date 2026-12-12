using A2A;

namespace MiniRockBot.TestA2A;

/// <summary>
/// A test A2A agent for scenarios and the bridge's tests. What it does depends on the message:
/// <list type="bullet">
/// <item>"fail": runs as a task that fails.</item>
/// <item>"research" or "slow": runs as a task for <see cref="TestAgentOptions.SlowSeconds"/>, then answers with an artifact.</item>
/// <item>"report": a task that asks which region first (input-required), then answers.</item>
/// <item>anything else: answers at once with a message.</item>
/// </list>
/// </summary>
public sealed class TestAgentOptions
{
    public string Name { get; set; } = "helper";

    public double SlowSeconds { get; set; } = 3;

    /// <summary>A report asks a second question (which year) after the region.</summary>
    public bool AskTwice { get; set; }

    /// <summary>Counts what was started, cancelled and answered, for tests.</summary>
    public int Tasks;

    public int Cancelled;

    public int Answers;

    public AgentCard Card(string url) => new()
    {
        Name = Name,
        Description = $"Test agent {Name}: answers questions, researches topics (slowly), and writes market reports.",
        Version = "1.0",
        Capabilities = new AgentCapabilities { Streaming = false, PushNotifications = false },
        DefaultInputModes = ["text"],
        DefaultOutputModes = ["text"],
        Skills =
        [
            new AgentSkill { Id = "answer", Name = "answer", Description = "Answers a question at once.", Tags = ["qa"] },
            new AgentSkill { Id = "research", Name = "research", Description = "Researches a topic; takes a while.", Tags = ["research"] },
            new AgentSkill { Id = "report", Name = "market report", Description = "Writes a market report; asks which region.", Tags = ["report"] },
        ],
        SupportedInterfaces = [new AgentInterface { Url = url, ProtocolBinding = "JSONRPC", ProtocolVersion = "1.0" }],
    };
}

public sealed class TestAgent(TestAgentOptions options) : IAgentHandler
{
    public async Task ExecuteAsync(RequestContext context, AgentEventQueue queue, CancellationToken ct)
    {
        var text = context.UserText ?? "";
        var updater = new TaskUpdater(queue, context.TaskId, context.ContextId);
        if (context.IsContinuation)
        {
            // The answer to "which region?" (and, asked twice, "which year?").
            if (Interlocked.Increment(ref options.Answers) == 1 && options.AskTwice)
            {
                await updater.RequireInputAsync(Say("Which year should it cover?"), null, ct);
                return;
            }
            await updater.CompleteAsync(Say($"Market report for {text.Trim()}: demand grew 12% this year; two new competitors entered."), null, ct);
            return;
        }
        if (Has(text, "fail"))
        {
            Interlocked.Increment(ref options.Tasks);
            await updater.SubmitAsync(null, ct);
            await updater.StartWorkAsync(null, null, ct);
            await updater.FailAsync(Say("The archive is offline."), null, ct);
            return;
        }
        if (Has(text, "research") || Has(text, "slow"))
        {
            Interlocked.Increment(ref options.Tasks);
            await updater.SubmitAsync(null, ct);
            await updater.StartWorkAsync(null, null, ct);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(options.SlowSeconds), ct);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref options.Cancelled);
                throw;
            }
            await updater.AddArtifactAsync([Part.FromText($"{options.Name} researched it: the Falcon launch is set for 14 March.")],
                null, "research", null, false, true, null, ct);
            await updater.CompleteAsync(null, null, ct);
            return;
        }
        if (Has(text, "report"))
        {
            Interlocked.Increment(ref options.Tasks);
            await updater.SubmitAsync(null, ct);
            await updater.RequireInputAsync(Say("Which region should the report cover: americas, emea or apac?"), null, ct);
            return;
        }
        await queue.EnqueueMessageAsync(new Message
        {
            Role = Role.Agent, MessageId = Guid.NewGuid().ToString("N"), ContextId = context.ContextId,
            Parts = [Part.FromText($"{options.Name} says: you asked \"{text.Trim()}\". The answer is 42.")],
        }, ct);
    }

    public Task CancelAsync(RequestContext context, AgentEventQueue queue, CancellationToken ct)
    {
        Interlocked.Increment(ref options.Cancelled);
        return new TaskUpdater(queue, context.TaskId, context.ContextId).CancelAsync(null, ct).AsTask();
    }

    private static bool Has(string text, string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);

    private static Message Say(string text) => new() { Role = Role.Agent, MessageId = Guid.NewGuid().ToString("N"), Parts = [Part.FromText(text)] };
}
