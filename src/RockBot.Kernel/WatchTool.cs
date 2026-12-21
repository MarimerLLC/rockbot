using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace RockBot.Kernel;

/// <summary>The bridge's resource watches for a session. The bridge holds the streams; a change comes back as an event.</summary>
public interface IWatches
{
    /// <summary>Sets, lists or stops a watch; returns what happened, in words for the model.</summary>
    Task<string> WatchAsync(
        string action, string? server, string? uri, string? purpose, string? instructions, string? id, bool byUser, string session, string? run,
        string? condition, double? minConfidence, int? maxSkips, CancellationToken ct);
}

/// <summary>The <c>watch</c> tool: be told when an MCP resource changes.</summary>
public static class WatchTool
{
    public static AIFunction Create(IWatches watches) => AIFunctionFactory.Create(
        async (
            AIFunctionArguments context,
            [Description("set (start watching, or change an existing watch's instructions), list, or stop.")] string action,
            [Description("set: the MCP server that serves the resource.")] string? server = null,
            [Description("set: the resource's URI, as the server lists it.")] string? uri = null,
            [Description("set: why it is watched, in a few words.")] string? purpose = null,
            [Description("set: what to do when it changes. Use the user's own words when they said what they want.")] string? instructions = null,
            [Description("stop: the watch's id, from set or list.")] string? id = null,
            [Description("set, optional: a yes/no question about the new content, e.g. \"Has everyone required responded?\". A cheap model answers it at each change; a confident no skips the change, so this session is woken only when it matters.")] string? condition = null,
            [Description("set, with condition: how sure a no must be to skip a change, 0.5 to 1. Default 0.9.")] double? min_confidence = null,
            [Description("set, with condition: changes in a row it may skip before one wakes this session anyway (0: no limit). Default 6.")] int? max_skips = null,
            CancellationToken ct = default) =>
            await watches.WatchAsync(action, server, uri, purpose, instructions, id,
                // Whose words the instructions are is the run's input, not the model's say.
                ToolSet.InputsOf(context) is var inputs && (inputs.Contains(InputKinds.User) || inputs.Contains(InputKinds.UserTask)),
                ToolSet.SessionOf(context).Id, ToolSet.RunOf(context), condition, min_confidence, max_skips, ct),
        "watch",
        "Watch an MCP resource for changes (a server that offers subscriptions). When it changes, this session gets an event " +
        "with the new content and the instructions you set, possibly days later. A watch ends after a while unless set again.");
}
