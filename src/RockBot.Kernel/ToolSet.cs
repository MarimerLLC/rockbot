using Microsoft.Extensions.AI;
using RockBot.Kernel.Store;

namespace RockBot.Kernel;

/// <summary>The tools the model sees. Each is an <see cref="AIFunction"/> the loop invokes itself.</summary>
public sealed class ToolSet(IEnumerable<AIFunction> functions)
{
    /// <summary>Key under which a tool finds the calling session in <see cref="AIFunctionArguments.Context"/>.</summary>
    public const string SessionKey = "session";

    /// <summary>Key under which a tool finds the calling run's id.</summary>
    public const string RunKey = "run";

    /// <summary>Key under which a tool finds the kinds of input the run has taken so far.</summary>
    public const string InputsKey = "inputs";

    /// <summary>
    /// Key under which the loop leaves a list for a tool to hand on the files it returned, for it to
    /// store and show the model. What a tool returns goes to the model as JSON, so a file travels
    /// beside its result rather than in it.
    /// </summary>
    public const string AttachmentsKey = "attachments";

    /// <summary>
    /// Key under which the calls of one step share a count of the PDF pages they show. They run in
    /// parallel and their results are one message, which a compaction can't split.
    /// </summary>
    public const string StepPagesKey = "step-pages";

    /// <summary>Takes <paramref name="pages"/> from the step's allowance; false, taking none, when that is over <paramref name="most"/>.</summary>
    public static bool TakePages(AIFunctionArguments arguments, int pages, int most)
    {
        if (arguments.Context?.TryGetValue(StepPagesKey, out var value) != true || value is not System.Runtime.CompilerServices.StrongBox<int> taken)
            return true;
        lock (taken)
        {
            if (taken.Value + pages > most)
                return false;
            taken.Value += pages;
            return true;
        }
    }

    private readonly Dictionary<string, AIFunction> _byName = functions.ToDictionary(f => f.Name, StringComparer.Ordinal);

    public IReadOnlyCollection<AIFunction> Functions => _byName.Values;

    public AIFunction? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>The calling session, for a tool that needs it.</summary>
    public static SessionInfo SessionOf(AIFunctionArguments arguments) =>
        arguments.Context?.TryGetValue(SessionKey, out var value) == true && value is SessionInfo session
            ? session
            : throw new InvalidOperationException("The tool was called without a session.");

    /// <summary>The calling session, or null when the tool was called outside a run.</summary>
    public static SessionInfo? TrySessionOf(AIFunctionArguments arguments) =>
        arguments.Context?.TryGetValue(SessionKey, out var value) == true && value is SessionInfo session ? session : null;

    /// <summary>The calling run's id, when the tool runs in one.</summary>
    public static string? RunOf(AIFunctionArguments arguments) =>
        arguments.Context?.TryGetValue(RunKey, out var value) == true ? value as string : null;

    /// <summary>
    /// Hands files the tool returned to the loop, which stores them and puts them in the prompt while
    /// the session's model can look at them. Nothing happens when the tool was called outside a run.
    /// </summary>
    public static void Attach(AIFunctionArguments arguments, IReadOnlyList<ToolAttachment> attachments)
    {
        if (arguments.Context?.TryGetValue(AttachmentsKey, out var value) == true && value is List<ToolAttachment> handed)
            handed.AddRange(attachments);
    }

    /// <summary>The kinds of input the calling run has taken (<see cref="InputKinds"/>).</summary>
    public static IReadOnlyList<string> InputsOf(AIFunctionArguments arguments) =>
        arguments.Context?.TryGetValue(InputsKey, out var value) == true && value is IReadOnlyList<string> kinds ? kinds : [];
}
