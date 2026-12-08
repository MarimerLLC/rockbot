using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace RockBot.Host;

/// <summary>
/// Hidden aliases for the plan tools' names before #921: <c>task_create</c> is now
/// <c>plan_set</c> and <c>task_update</c> is <c>plan_update</c>. The old names are never offered
/// to the model, but a skill, a memory or a habit may still name them, so for one release a call
/// to an old name runs the new tool (same call id and arguments) and logs a warning. A follow-up
/// issue removes them.
/// </summary>
internal static class PlanToolAliases
{
    private static readonly Dictionary<string, string> ByOldName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["task_create"] = AgentPlanTools.PlanSetName,
        ["task_update"] = AgentPlanTools.PlanUpdateName,
    };

    /// <summary>The plan tool an old name stands for, or null when it is not an old name.</summary>
    public static string? NewName(string? name) =>
        name is not null && ByOldName.TryGetValue(name, out var newName) ? newName : null;

    /// <summary>
    /// The name a call to <paramref name="name"/> should dispatch to: the plan tool it stands for
    /// when it is an old name, the run has no tool of the old name itself (an MCP server's own
    /// <c>task_create</c>, listed or still to be activated as a typed or deferred tool, keeps its
    /// call), and the request's tools hold the plan tool. Otherwise <paramref name="name"/> unchanged.
    /// </summary>
    public static string Resolve(string name, ChatOptions? options, ILogger? logger)
    {
        if (NewName(name) is not { } newName || options?.Tools is not { Count: > 0 } tools)
            return name;

        if (!tools.Any(t => t.Name.Equals(newName, StringComparison.Ordinal))
            || tools.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return name;

        // A typed or deferred tool of the old name the run hasn't activated yet: activating it is
        // what the dispatch would do for the call anyway, and then the call is that tool's.
        if ((TypedToolSurfaceContext.TryActivate(options, name) ?? DeferredToolContext.TryActivate(options, name)) is not null)
            return name;

        logger?.LogWarning(
            "Tool call uses the old name {OldName}; running {NewName} instead (#921 alias, removed in a later release)",
            name, newName);
        return newName;
    }

    /// <summary>
    /// Renames each call to an old plan tool name in <paramref name="messages"/> to the plan tool
    /// (<see cref="Resolve"/>), keeping its call id and arguments, so the function-invoking loop
    /// dispatches it and its result answers the same call id. A message with such a call is
    /// replaced in the list by a copy; the inner client's message instance is never changed.
    /// </summary>
    public static void RewriteCalls(IList<ChatMessage> messages, ChatOptions? options, ILogger? logger)
    {
        if (options?.Tools is not { Count: > 0 })
            return;

        for (var m = 0; m < messages.Count; m++)
        {
            if (RewriteContents(messages[m].Contents, options, logger) is { } contents)
            {
                var copy = messages[m].Clone();
                copy.Contents = contents;
                messages[m] = copy;
            }
        }
    }

    /// <summary>
    /// <see cref="RewriteCalls(IList{ChatMessage}, ChatOptions?, ILogger?)"/> for a streamed update:
    /// the update itself, or a copy with the call renamed.
    /// </summary>
    public static ChatResponseUpdate RewriteCalls(ChatResponseUpdate update, ChatOptions? options, ILogger? logger)
    {
        if (options?.Tools is not { Count: > 0 } || RewriteContents(update.Contents, options, logger) is not { } contents)
            return update;

        var copy = update.Clone();
        copy.Contents = contents;
        return copy;
    }

    /// <summary>A new contents list with old-name calls renamed, or null when nothing needs renaming.</summary>
    private static List<AIContent>? RewriteContents(IList<AIContent> contents, ChatOptions options, ILogger? logger)
    {
        List<AIContent>? rewritten = null;
        for (var i = 0; i < contents.Count; i++)
        {
            if (contents[i] is not FunctionCallContent call || NewName(call.Name) is null)
                continue;

            var resolved = Resolve(call.Name, options, logger);
            if (string.Equals(resolved, call.Name, StringComparison.Ordinal))
                continue;

            rewritten ??= [.. contents];
            rewritten[i] = new FunctionCallContent(call.CallId, resolved, call.Arguments)
            {
                Exception = call.Exception,
                RawRepresentation = call.RawRepresentation,
                AdditionalProperties = call.AdditionalProperties,
            };
        }
        return rewritten;
    }
}
