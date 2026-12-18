using System.Reflection;
using Microsoft.Extensions.AI;
using RockBot.Kernel.Store;
using RockBot.Kernel.Workspace;

namespace RockBot.Kernel;

/// <summary>
/// Builds the messages for one model call. The order is stable so the prefix caches: the base
/// prompt, then the day's context, then the history. Per-message times are stamped from storage,
/// so a message's text never changes between calls.
/// </summary>
public sealed class PromptBuilder
{
    private static readonly string BasePrompt = ReadResource("base.md");

    private readonly UserLocation _location;

    public PromptBuilder(KernelOptions options, UserLocation? location = null)
    {
        _location = location ?? new UserLocation(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<UserLocation>.Instance);
    }

    public List<ChatMessage> Build(
        SessionInfo session, IReadOnlyList<StoredMessage> history, WorkspaceContext workspace, DateTimeOffset now)
    {
        var zone = _location.Zone;
        var today = TimeZoneInfo.ConvertTime(now, zone);
        var system = $"""
            {BasePrompt.TrimEnd()}

            {Workspace(workspace)}

            {Where(today, zone, _location.Home, _location.Fix)}
            This is a {session.Kind} session.
            """;
        var messages = new List<ChatMessage> { new(ChatRole.System, system) };
        // The summary leads the messages, not the system prompt: the kept messages may start with
        // the assistant's, which must follow a user message, and the system prompt stays cached.
        if (session.Summary is not null)
        {
            messages.Add(new ChatMessage(ChatRole.User, $"""
                [Summary of the earlier part of this session, written when its messages were compacted.
                The full history is in {HistoryMirror.PathFor(session.Id)} in the workspace, one JSON
                message per line; search it when you need an exact detail.]

                {session.Summary.Trim()}
                """));
        }
        foreach (var stored in history)
            messages.Add(stored.Message.Role == ChatRole.User ? Stamp(stored, zone) : WithoutUnsignedReasoning(stored.Message));

        CloseInterruptedToolCalls(messages);
        return messages;
    }

    /// <summary>
    /// The date where the user is. Only the city and zone, never when the fix came, so the line
    /// (and the cached prompt) changes only when the user moves.
    /// </summary>
    private static string Where(DateTimeOffset today, TimeZoneInfo zone, TimeZoneInfo home, LocationFix? fix)
    {
        if (fix is null)
            return $"Today is {today:dddd, d MMMM yyyy} in the user's home time zone ({home.Id}).";
        var place = string.Join(", ", new[] { fix.City, fix.Country }.Where(p => p is not null));
        return $"Today is {today:dddd, d MMMM yyyy} where the user is{(place.Length > 0 ? $", {place}" : "")} ({zone.Id}), " +
            $"going by their phone's location. Their home time zone is {home.Id}. Message times are in {zone.Id}.";
    }

    private static string Workspace(WorkspaceContext workspace)
    {
        if (workspace.Error is not null)
            return $"# Workspace\n\nThe workspace could not be read for this prompt: {workspace.Error}";

        var skills = workspace.Skills.Count == 0
            ? "(none yet)"
            : string.Join("\n", workspace.Skills.Select(s => $"- {s.Name}: {s.Description} ({s.Path})"));
        return $"""
            # AGENTS.md

            {workspace.Agents?.Trim() ?? "(The file does not exist yet.)"}

            # memory/MEMORY.md

            {workspace.Memory?.Trim() ?? "(The file does not exist yet.)"}

            # Skills

            {skills}
            """;
    }

    /// <summary>
    /// Reasoning a local model returned carries no signature. Anthropic refuses an unsigned thinking
    /// block ("Invalid `signature`"), so a chat that switched models would fail on every turn. No
    /// model needs its earlier reasoning back, so it is left out; signed reasoning stays. (Empty text is refused too.)
    /// </summary>
    private static ChatMessage WithoutUnsignedReasoning(ChatMessage message)
    {
        if (!message.Contents.Any(c => c is TextReasoningContent { ProtectedData: null }))
            return message;
        var kept = message.Contents.Where(c => c is not TextReasoningContent { ProtectedData: null }).ToList();
        return new ChatMessage(message.Role, kept.Count > 0 ? kept : [new TextContent("…")])
        {
            AuthorName = message.AuthorName,
            MessageId = message.MessageId,
        };
    }

    private static ChatMessage Stamp(StoredMessage stored, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(stored.CreatedAt, zone);
        var contents = new List<AIContent> { new TextContent($"[{local:yyyy-MM-dd HH:mm}] ") };
        contents.AddRange(stored.Message.Contents);
        return new ChatMessage(ChatRole.User, contents);
    }

    /// <summary>
    /// A run interrupted between a tool call and its result (a restart, a crash) leaves a call
    /// with no result, which model APIs refuse. Give each such call a result that says so.
    /// </summary>
    internal static void CloseInterruptedToolCalls(List<ChatMessage> messages)
    {
        for (var i = 0; i < messages.Count; i++)
        {
            var calls = messages[i].Contents.OfType<FunctionCallContent>().ToList();
            if (calls.Count == 0)
                continue;

            var answered = i + 1 < messages.Count
                ? messages[i + 1].Contents.OfType<FunctionResultContent>().Select(r => r.CallId).ToHashSet()
                : [];
            var missing = calls.Where(c => !answered.Contains(c.CallId)).ToList();
            if (missing.Count == 0)
                continue;

            var results = missing
                .Select(c => (AIContent)new FunctionResultContent(c.CallId, "No result: the run was interrupted before this call finished."))
                .ToList();
            if (i + 1 < messages.Count && messages[i + 1].Role == ChatRole.Tool)
                messages[i + 1].Contents = [.. messages[i + 1].Contents, .. results];
            else
                messages.Insert(i + 1, new ChatMessage(ChatRole.Tool, results));
        }
    }

    private static string ReadResource(string name)
    {
        var assembly = typeof(PromptBuilder).Assembly;
        var resource = assembly.GetManifestResourceNames().Single(n => n.EndsWith("Prompts." + name, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
