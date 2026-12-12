using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace MiniRockBot.Kernel;

/// <summary>Where the agent's own questions for the user go. The bridge keeps them; only the user answers.</summary>
public interface IUserQuestions
{
    /// <summary>Asks; returns what happened, in words for the model.</summary>
    Task<string> AskAsync(string question, string session, string? run, CancellationToken ct);
}

/// <summary>The <c>ask_user</c> tool: a question from a run nobody is watching.</summary>
public static class AskUserTool
{
    public static AIFunction Create(IUserQuestions questions) => AIFunctionFactory.Create(
        async (
            AIFunctionArguments context,
            [Description("The question, complete enough to answer on a phone without seeing this conversation.")] string question,
            CancellationToken ct = default) =>
            ToolSet.InputsOf(context).Contains(InputKinds.User)
                ? "Not asked: the user is in this conversation, so ask in your reply instead."
                : await questions.AskAsync(question, ToolSet.SessionOf(context).Id, ToolSet.RunOf(context), ct),
        "ask_user",
        "Ask the user a question from a run nobody is watching (a schedule, a background run, an event). It goes to their phone; " +
        "their answer comes back to this session later as an event, so end this run after asking. " +
        "In a conversation with the user, ask in your reply instead.");
}
