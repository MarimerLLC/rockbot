using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;

namespace MiniRockBot.Bridge.Approvals;

/// <summary>
/// What a call does, and whether it may run without asking: read-only calls run; others run only
/// when an autonomy rule matches them, and otherwise wait for the user's approval.
/// </summary>
internal static partial class ApprovalGate
{
    public const string ReadOnly = "read-only";
    public const string Writes = "writes";
    public const string Destructive = "destructive";

    /// <summary>
    /// The tool's effect under the server's settings: an override, else its hints (when trusted)
    /// with the spec's defaults (not read-only, and destructive unless it says otherwise), else destructive.
    /// </summary>
    public static string Effect(Tool tool, McpServerSettings settings)
    {
        if (settings.ToolEffects.TryGetValue(tool.Name, out var given))
        {
            // A value the bridge doesn't know is taken as the safest one.
            return given.Trim().ToLowerInvariant() switch
            {
                "read-only" or "readonly" => ReadOnly,
                "writes" => Writes,
                _ => Destructive,
            };
        }
        if (!settings.TrustAnnotations)
            return Destructive;
        return tool.Annotations switch
        {
            { ReadOnlyHint: true } => ReadOnly,
            { DestructiveHint: false } => Writes,
            _ => Destructive,
        };
    }

    /// <summary>The first rule that lets the call run without approval, or null.</summary>
    public static AutonomyRule? Match(
        IEnumerable<AutonomyRule> rules, string server, string tool, IReadOnlyDictionary<string, object?> arguments) =>
        rules.FirstOrDefault(rule =>
            string.Equals(rule.Server?.Trim(), server, StringComparison.OrdinalIgnoreCase)
            && (rule.Tool?.Trim() == "*" || string.Equals(rule.Tool?.Trim(), tool, StringComparison.Ordinal))
            && rule.Arguments.All(pattern =>
                arguments.TryGetValue(pattern.Key, out var value) && Matches(pattern.Value, value)));

    /// <summary>
    /// A pattern describes one value: a list or an object (several recipients, say) matches only
    /// <c>*</c>, so a pattern meant for one address can't let a list that contains it through.
    /// </summary>
    private static bool Matches(string pattern, object? value) =>
        value is JsonElement { ValueKind: JsonValueKind.Array or JsonValueKind.Object }
            ? pattern.Trim() == "*"
            : Glob(pattern, ArgumentText(value));

    /// <summary>How a rule sees an argument: a string as it is, anything else as its JSON.</summary>
    public static string ArgumentText(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.String } s => s.GetString() ?? "",
        JsonElement e => e.GetRawText(),
        null => "null",
        _ => JsonSerializer.Serialize(value),
    };

    /// <summary><c>*</c> is any run of characters and <c>?</c> one; the rest is literal, ignoring case.</summary>
    public static bool Glob(string pattern, string text)
    {
        var regex = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        try
        {
            return Regex.IsMatch(text, regex, RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(200));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// The rule for the pattern the user keeps approving: the arguments of <paramref name="latest"/>
    /// that at least <paramref name="threshold"/> approved calls (it included) shared, so a rule
    /// covers what was approved and no more. Null when there is no such pattern: a rule for any
    /// arguments at all is proposed only for a tool that was always called without any.
    /// </summary>
    public static (AutonomyRule Rule, int Count)? ProposeRule(
        string server, string tool, IReadOnlyDictionary<string, object?> latest,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> approved, int threshold)
    {
        static bool Same(IReadOnlyDictionary<string, object?> a, string key, string text) =>
            a.TryGetValue(key, out var v) && ArgumentText(v) == text;

        var rule = new AutonomyRule { Name = $"{server}-{tool}", Server = server, Tool = tool };
        if (latest.Count == 0)
        {
            var bare = approved.Count(a => a.Count == 0);
            return bare >= threshold ? (rule, bare) : null;
        }

        // Most shared first; a key joins while enough calls still share everything chosen.
        var candidates = latest
            .Select(p => (p.Key, Text: ArgumentText(p.Value)))
            .Where(p => !p.Text.Contains('*') && !p.Text.Contains('?') && p.Text.Length <= 200)
            .Select(p => (p.Key, p.Text, Shared: approved.Count(a => Same(a, p.Key, p.Text))))
            .Where(p => p.Shared >= threshold)
            .OrderByDescending(p => p.Shared).ThenBy(p => p.Key, StringComparer.Ordinal);
        var matching = approved.ToList();
        foreach (var (key, text, _) in candidates)
        {
            var narrowed = matching.Where(a => Same(a, key, text)).ToList();
            if (narrowed.Count < threshold)
                continue;
            rule.Arguments[key] = text;
            matching = narrowed;
        }
        return rule.Arguments.Count == 0 ? null : (rule, matching.Count);
    }

    /// <summary>Arguments as the user sees them: values of keys that look like secrets are hidden.</summary>
    public static Dictionary<string, object?> Redact(IReadOnlyDictionary<string, object?> arguments) =>
        arguments.ToDictionary(
            a => a.Key,
            a => SecretKey().IsMatch(a.Key) ? "[hidden]" : a.Value,
            StringComparer.Ordinal);

    // At the end of the key (api_key, accessToken, client-secret), so max_tokens or passenger stay visible.
    [GeneratedRegex("(password|passphrase|secrets?|token|api[-_]?key|authorization|credentials?|cookies?)$", RegexOptions.IgnoreCase)]
    private static partial Regex SecretKey();
}
