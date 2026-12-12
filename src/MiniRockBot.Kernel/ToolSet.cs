using Microsoft.Extensions.AI;
using MiniRockBot.Kernel.Store;

namespace MiniRockBot.Kernel;

/// <summary>The tools the model sees. Each is an <see cref="AIFunction"/> the loop invokes itself.</summary>
public sealed class ToolSet(IEnumerable<AIFunction> functions)
{
    /// <summary>Key under which a tool finds the calling session in <see cref="AIFunctionArguments.Context"/>.</summary>
    public const string SessionKey = "session";

    /// <summary>Key under which a tool finds the calling run's id.</summary>
    public const string RunKey = "run";

    /// <summary>Key under which a tool finds the kinds of input the run has taken so far.</summary>
    public const string InputsKey = "inputs";

    private readonly Dictionary<string, AIFunction> _byName = functions.ToDictionary(f => f.Name, StringComparer.Ordinal);

    public IReadOnlyCollection<AIFunction> Functions => _byName.Values;

    public AIFunction? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>The calling session, for a tool that needs it.</summary>
    public static SessionInfo SessionOf(AIFunctionArguments arguments) =>
        arguments.Context?.TryGetValue(SessionKey, out var value) == true && value is SessionInfo session
            ? session
            : throw new InvalidOperationException("The tool was called without a session.");

    /// <summary>The calling run's id, when the tool runs in one.</summary>
    public static string? RunOf(AIFunctionArguments arguments) =>
        arguments.Context?.TryGetValue(RunKey, out var value) == true ? value as string : null;

    /// <summary>The kinds of input the calling run has taken (<see cref="InputKinds"/>).</summary>
    public static IReadOnlyList<string> InputsOf(AIFunctionArguments arguments) =>
        arguments.Context?.TryGetValue(InputsKey, out var value) == true && value is IReadOnlyList<string> kinds ? kinds : [];
}
