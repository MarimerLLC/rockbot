using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RockBot.Kernel.Store;

namespace RockBot.Kernel;

/// <summary>
/// Keeps a session inside its model's context window: when the prompt is estimated past the
/// threshold, the older messages are summarized, the summary is stored on the session and those
/// messages are marked compacted. They stay in the database and the JSONL history. What decides that
/// compaction is due, and how much is kept, is the session's own model; the summary itself may be
/// written by a model that took its place (see <see cref="AgentLoop.SummarizeAsync"/>).
/// </summary>
public sealed class Compactor(KernelStore store, KernelOptions options, ILogger<Compactor> logger)
{
    /// <summary>Share of the context window kept as recent messages after a compaction.</summary>
    public const double KeepFraction = 0.25;

    /// <summary>Characters of one tool result carried into the text being summarized.</summary>
    public const int MaxResultChars = 2_000;

    private const string Instructions = """
        You are compacting the history of your own conversation so that it fits your context window.
        Write a summary that the rest of the conversation can rely on in place of these messages:
        the user's goals and requests, what was done and with what result, decisions, facts learned
        (names, numbers, paths, ids), what is still open or in progress, and anything the user asked
        you to remember. Keep specifics; leave out pleasantries. If an earlier summary comes first,
        fold it in. Write plain text with no preamble.
        """;

    /// <summary>A rough token count: characters over three, which errs high for prose and code.</summary>
    public static int Estimate(IEnumerable<ChatMessage> messages) => messages.Sum(Estimate);

    /// <summary>
    /// The same count for a prompt whose tool results carry attachments: each one costs what it is
    /// worth (an image its pixels, a PDF its pages), not the length of its base64.
    /// </summary>
    public async Task<int> EstimateAsync(IEnumerable<ChatMessage> messages, CancellationToken ct)
    {
        var looked = await LoadAsync(messages, ct);
        return messages.Sum(m => Estimate(m) + AttachmentTokens(m, looked));
    }

    public static int Estimate(ChatMessage message) => message.Contents.Sum(c => TextOf(c).Length) / 3 + 4;

    /// <summary>What a message's attachments cost, by what each is stored as worth.</summary>
    private static int AttachmentTokens(ChatMessage message, IReadOnlyDictionary<long, StoredAttachment> looked) =>
        message.Contents.OfType<FunctionResultContent>()
            .SelectMany(ToolResult.AttachmentIds)
            .Where(id => looked.ContainsKey(id))
            .Distinct()
            .Sum(id => looked[id].EstimatedTokens);

    /// <summary>The attachments these messages' results refer to, without their bytes.</summary>
    private async Task<Dictionary<long, StoredAttachment>> LoadAsync(IEnumerable<ChatMessage> messages, CancellationToken ct) =>
        (await store.LoadAttachmentsAsync(messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .SelectMany(ToolResult.AttachmentIds), ct: ct))
            .ToDictionary(a => a.Id);

    /// <summary>
    /// True when the prompt is past the threshold and compaction can help: the fixed part (the
    /// system message, <paramref name="prompt"/>[0]) leaves room for history under the threshold.
    /// <paramref name="tokens"/> is the estimate to use when it is known already, attachments counted;
    /// <paramref name="isMain"/> gives the session the lower Main limit (<see cref="KernelOptions.MainCompactAtTokens"/>).
    /// </summary>
    public bool IsDue(ModelEntry model, IReadOnlyList<ChatMessage> prompt, int? tokens = null, bool isMain = false)
    {
        var total = tokens ?? Estimate(prompt);
        var fixedTokens = Estimate(prompt[0]);
        if (total <= Threshold(model, fixedTokens, isMain))
            return false;
        if (Room(model, fixedTokens, isMain) > 0)
            return true;
        logger.LogWarning("The fixed prompt alone is past the compaction threshold of {Alias}; compacting cannot help", model.Alias);
        return false;
    }

    // A Main limit the fixed prompt has outgrown is ignored: it would leave nothing to compact to.
    private double Threshold(ModelEntry model, int fixedTokens, bool isMain) =>
        isMain && options.MainCompactAtTokens > fixedTokens
            ? Math.Min(model.ContextWindowTokens * options.CompactAtFraction, options.MainCompactAtTokens)
            : model.ContextWindowTokens * options.CompactAtFraction;

    /// <summary>Tokens of history allowed under the threshold beside a fixed part of <paramref name="fixedTokens"/>.</summary>
    private double Room(ModelEntry model, int fixedTokens, bool isMain) => Threshold(model, fixedTokens, isMain) - fixedTokens;

    /// <summary>
    /// Compacts the older part of <paramref name="history"/>. Returns false when nothing could be
    /// compacted (the recent part alone is too large) or the model gave no summary, which is not
    /// retried. <paramref name="summarize"/> makes the summary call on the prompt it is given.
    /// </summary>
    public async Task<bool> CompactAsync(
        SessionInfo session, ModelEntry model, IReadOnlyList<StoredMessage> history, int fixedTokens, bool isMain,
        Func<List<ChatMessage>, CancellationToken, Task<ChatResponse>> summarize, CancellationToken ct)
    {
        // Keep at most half the room, so the next compaction waits for the history to grow by the other half.
        var keep = (int)Math.Min(model.ContextWindowTokens * KeepFraction, Room(model, fixedTokens, isMain) / 2);
        var looked = await LoadAsync(history.Select(stored => stored.Message), ct);
        var estimates = history.Select(stored => Estimate(stored.Message) + AttachmentTokens(stored.Message, looked)).ToList();
        var cut = CutIndex(history, keep, estimates);
        if (cut <= 0)
            return false;

        var transcript = Transcript(session.Summary, history.Take(cut), looked, maxChars: model.ContextWindowTokens * 2);
        var response = await summarize(
            [new ChatMessage(ChatRole.System, Instructions), new ChatMessage(ChatRole.User, transcript)], ct);

        var summary = response.Text.Trim();
        if (summary.Length == 0)
        {
            logger.LogWarning("Compaction of session {SessionId} got an empty summary; nothing was compacted", session.Id);
            return false;
        }

        await store.CompactAsync(session.Id, history[cut - 1].Sequence, summary, ct);
        logger.LogInformation("Compacted session {SessionId} through message {Sequence}", session.Id, history[cut - 1].Sequence);
        return true;
    }

    /// <summary>
    /// The index of the first message kept: the recent messages that fit in
    /// <paramref name="keepTokens"/>, moved so a tool result never loses its call. 0 means none.
    /// </summary>
    internal static int CutIndex(IReadOnlyList<StoredMessage> history, int keepTokens, IReadOnlyList<int>? estimates = null)
    {
        var cut = history.Count;
        var kept = 0;
        int Tokens(int index) => estimates is null ? Estimate(history[index].Message) : estimates[index];
        while (cut > 0 && kept + Tokens(cut - 1) <= keepTokens)
            kept += Tokens(--cut);

        if (cut == history.Count)
            cut = history.Count - 1; // the last message alone is over the budget; keep it anyway
        while (cut > 0 && history[cut].Message.Role == ChatRole.Tool)
            cut--;
        return Math.Max(cut, 0);
    }

    internal static string Transcript(
        string? summary, IEnumerable<StoredMessage> messages, IReadOnlyDictionary<long, StoredAttachment> looked, int maxChars)
    {
        var text = new StringBuilder();
        if (summary is not null)
            text.Append("Earlier summary:\n").Append(summary).Append("\n\nMessages since then:\n");
        foreach (var stored in messages)
        {
            text.Append($"\n[{stored.CreatedAt:yyyy-MM-dd HH:mm}Z] {stored.Message.Role.Value}:");
            foreach (var content in stored.Message.Contents)
            {
                var part = TextOf(content);
                // What the model looked at is not in the result's text, and the summary needs it.
                if (content is FunctionResultContent result && LookedAt(result, looked) is { } seen)
                    part = part.Length == 0 ? seen : $"{part} {seen}";
                if (content is FunctionResultContent && part.Length > MaxResultChars)
                    part = part[..MaxResultChars] + " [cut]";
                text.Append(' ').Append(content switch
                {
                    FunctionCallContent call => $"(called {part})",
                    FunctionResultContent => $"(result: {part})",
                    _ => part,
                });
            }
        }

        if (text.Length <= maxChars)
            return text.ToString();
        var half = maxChars / 2;
        return $"{text.ToString(0, half)}\n[... the middle of the history is left out here ...]\n{text.ToString(text.Length - half, half)}";
    }

    /// <summary>What a result showed, for the transcript: <c>(looked at image/png)</c>; null when it showed nothing.</summary>
    private static string? LookedAt(
        FunctionResultContent result, IReadOnlyDictionary<long, StoredAttachment> looked)
    {
        var kinds = ToolResult.AttachmentIds(result)
            .Select(id => looked.TryGetValue(id, out var attachment) ? attachment.MediaType : null)
            .Where(kind => kind is not null).Distinct().ToList();
        return kinds.Count == 0 ? null : $"(looked at {string.Join(", ", kinds)})";
    }

    private static string TextOf(AIContent content) => content switch
    {
        TextContent t => t.Text,
        FunctionCallContent call => $"{call.Name} {JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions)}",
        FunctionResultContent result => ToolResult.TextOf(result),
        _ => "",
    };
}
