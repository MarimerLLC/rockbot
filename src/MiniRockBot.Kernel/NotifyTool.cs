using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace MiniRockBot.Kernel;

/// <summary>A push channel to the user's phone; the bridge holds its credentials.</summary>
public interface IPushChannel
{
    /// <summary>Sends a notification; returns what happened, in words for the model.</summary>
    Task<string> NotifyAsync(string message, string? title, string? priority, string session, CancellationToken ct);
}

/// <summary>The <c>notify_user</c> tool.</summary>
public static class NotifyTool
{
    public static AIFunction Create(IPushChannel push) => AIFunctionFactory.Create(
        async (
            AIFunctionArguments context,
            [Description("What to tell the user, short enough to read on a lock screen.")] string message,
            [Description("A few words of title.")] string? title = null,
            [Description("low, default, high or urgent.")] string? priority = null,
            CancellationToken ct = default) =>
            await push.NotifyAsync(message, title, priority, ToolSet.SessionOf(context).Id, ct),
        "notify_user",
        "Send the user a push notification on their phone, now. For what they should know without asking, " +
        "such as a finished long job or something urgent; not for replies in this conversation, which they already see.");
}
