using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace RockBot.Host;

/// <summary>
/// How much autonomy the agent has for a consequential call (#871), in the style of OpenAI dots'
/// per-action rules. Ordered from loosest to strictest.
/// </summary>
[JsonConverter(typeof(ActionAutonomyLevelConverter))]
public enum ActionAutonomyLevel
{
    /// <summary>Run without asking.</summary>
    Auto = 0,
    /// <summary>Run when the originating user message asked for it; otherwise ask for approval.</summary>
    IfAsked = 1,
    /// <summary>Always ask for approval, even when the user asked and even from scheduled, patrol or A2A runs.</summary>
    Ask = 2,
    /// <summary>Refuse outright.</summary>
    Never = 3,
}

/// <summary>Names and parsing for <see cref="ActionAutonomyLevel"/>.</summary>
public static class ActionAutonomyLevels
{
    /// <summary>The name written to rules files and shown to the user: auto, if-asked, ask, never.</summary>
    public static string Name(ActionAutonomyLevel level) => level switch
    {
        ActionAutonomyLevel.Auto => "auto",
        ActionAutonomyLevel.IfAsked => "if-asked",
        ActionAutonomyLevel.Ask => "ask",
        ActionAutonomyLevel.Never => "never",
        _ => "if-asked",
    };

    /// <summary>Parses a level name (case-insensitive; <c>if_asked</c> and <c>ifasked</c> are accepted). Null when unknown.</summary>
    public static ActionAutonomyLevel? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "auto" => ActionAutonomyLevel.Auto,
        "if-asked" or "if_asked" or "ifasked" => ActionAutonomyLevel.IfAsked,
        "ask" => ActionAutonomyLevel.Ask,
        "never" => ActionAutonomyLevel.Never,
        _ => null,
    };

    /// <summary>The level a run uses when no rule matches: today's (#685) behaviour.</summary>
    public static ActionAutonomyLevel DefaultFor(RunOrigin origin) =>
        origin is RunOrigin.UserTurn or RunOrigin.SubagentOfUserTurn ? ActionAutonomyLevel.IfAsked : ActionAutonomyLevel.Auto;
}

internal sealed class ActionAutonomyLevelConverter : JsonConverter<ActionAutonomyLevel>
{
    public override ActionAutonomyLevel Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        ActionAutonomyLevels.Parse(reader.GetString())
        ?? throw new JsonException($"Unknown action autonomy level '{reader.GetString()}'");

    public override void Write(Utf8JsonWriter writer, ActionAutonomyLevel value, JsonSerializerOptions options) =>
        writer.WriteStringValue(ActionAutonomyLevels.Name(value));
}

/// <summary>
/// One autonomy rule (#871). A rule matches a consequential call when every criterion it sets
/// matches; an unset criterion matches anything. Only the user sets rules.
/// </summary>
public sealed record ActionRule
{
    /// <summary>Stable id, used to replace or remove the rule.</summary>
    public required string Id { get; init; }

    /// <summary>MCP server name glob (<c>*</c> and <c>?</c>), matched against <see cref="ConsequentialActions.DescribeTarget"/>. Null matches any.</summary>
    public string? Server { get; init; }

    /// <summary>Tool name glob, matched against the effective tool name (the generic proxy's target). Null matches any.</summary>
    public string? Tool { get; init; }

    /// <summary>Run origins (<see cref="ActionGateScope.LogName"/> values, e.g. <c>scheduled</c>, <c>a2a</c>). Null or empty matches any.</summary>
    public IReadOnlyList<string>? Origins { get; init; }

    /// <summary>What the gate does with a matching call.</summary>
    public required ActionAutonomyLevel Level { get; init; }

    /// <summary>The user's note on why the rule exists.</summary>
    public string? Note { get; init; }

    /// <summary>When the rule was set.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>How specific the rule is: more criteria set wins.</summary>
    internal int Specificity =>
        (Tool is null ? 0 : 4) + (Server is null ? 0 : 2) + (Origins is { Count: > 0 } ? 1 : 0);

    /// <summary>
    /// True when the rule applies to a call. A rule written for a renamed tool's old name
    /// (<c>schedule_task</c>, #922) still matches the tool under its new name while the old name is an
    /// alias (<see cref="ToolNameAliases"/>).
    /// </summary>
    public bool Matches(string effectiveToolName, string target, RunOrigin origin)
    {
        if (Tool is not null
            && !ActionRuleGlob.IsMatch(Tool, effectiveToolName)
            && !ToolNameAliases.OldNames(effectiveToolName).Any(old => ActionRuleGlob.IsMatch(Tool, old)))
            return false;
        if (Server is not null && !ActionRuleGlob.IsMatch(Server, target)) return false;
        if (Origins is { Count: > 0 }
            && !Origins.Any(o => ActionGateScope.ParseOrigin(o) == origin))
            return false;
        return true;
    }
}

/// <summary>Glob matching for rule criteria: <c>*</c>, <c>?</c>, case-insensitive, whole string.</summary>
public static class ActionRuleGlob
{
    /// <summary>True when <paramref name="value"/> matches <paramref name="pattern"/>.</summary>
    public static bool IsMatch(string pattern, string? value)
    {
        if (value is null) return false;
        var regex = "^" + Regex.Escape(pattern.Trim()).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return Regex.IsMatch(value, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }
}

/// <summary>The rules in force and how a call is judged against them (#871).</summary>
public sealed class ActionRuleSet(IReadOnlyList<ActionRule> rules)
{
    /// <summary>No rules: every call gets its origin's default.</summary>
    public static ActionRuleSet Empty { get; } = new([]);

    /// <summary>The rules, in file order.</summary>
    public IReadOnlyList<ActionRule> Rules { get; } = rules;

    /// <summary>
    /// The level for a call and the rule that set it (null when the origin's default applies).
    /// The most specific matching rule wins; between equally specific rules, the stricter level.
    /// </summary>
    public (ActionAutonomyLevel Level, ActionRule? Rule) Resolve(string effectiveToolName, string target, RunOrigin origin)
    {
        var match = Rules
            .Where(r => r.Matches(effectiveToolName, target, origin))
            .OrderByDescending(r => r.Specificity)
            .ThenByDescending(r => r.Level)
            .FirstOrDefault();
        return match is null ? (ActionAutonomyLevels.DefaultFor(origin), null) : (match.Level, match);
    }
}

/// <summary>Where the gate reads autonomy rules from.</summary>
public interface IActionRuleSource
{
    /// <summary>The rules in force now.</summary>
    ValueTask<ActionRuleSet> GetCurrentAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// The user's autonomy rules (#871): agent state, not configuration, kept like the watch rules in
/// <c>{BasePath}/action-gate/rules.json</c> and written by <c>set_action_rule</c> /
/// <c>remove_action_rule</c>. The file is re-read (asynchronously) whenever its timestamp or size
/// changes, checked when the gate needs the rules (only for consequential calls), so the gate never
/// acts on a stale copy. A file that fails to parse keeps the previous rules in force and blocks
/// changes until it is fixed, so a change never overwrites it. A missing file means no rules.
/// </summary>
public sealed class ActionRuleStore : IActionRuleSource
{
    /// <summary>Schema version written at the top of the file.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Where the rules live, under the agent profile's base path.</summary>
    public const string RelativePath = "action-gate/rules.json";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private ActionRuleSet _current = ActionRuleSet.Empty;
    private (DateTime Stamp, long Length)? _loadedFrom;
    private string? _loadError;

    /// <summary>Creates a store over <paramref name="path"/>.</summary>
    public ActionRuleStore(string path, ILogger<ActionRuleStore>? logger = null, TimeProvider? time = null)
    {
        _path = path;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The rules file.</summary>
    public string FilePath => _path;

    /// <inheritdoc />
    public async ValueTask<ActionRuleSet> GetCurrentAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ReloadIfChangedAsync(cancellationToken).ConfigureAwait(false);
            return _current;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Adds a rule, or replaces the one with the same id. Returns the rule as stored.</summary>
    public async Task<ActionRule> SetAsync(ActionRule rule, CancellationToken ct = default)
    {
        var stored = rule.CreatedAt == default ? rule with { CreatedAt = _time.GetUtcNow() } : rule;
        await MutateAsync(rules =>
        {
            var index = rules.FindIndex(r => string.Equals(r.Id, stored.Id, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) rules[index] = stored; else rules.Add(stored);
        }, ct).ConfigureAwait(false);
        return stored;
    }

    /// <summary>Removes the rule with <paramref name="id"/>. False when there was none.</summary>
    public async Task<bool> RemoveAsync(string id, CancellationToken ct = default)
    {
        var removed = false;
        await MutateAsync(rules =>
            removed = rules.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) > 0, ct)
            .ConfigureAwait(false);
        return removed;
    }

    private async Task MutateAsync(Action<List<ActionRule>> change, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ReloadIfChangedAsync(ct).ConfigureAwait(false);
            // The rules in force came from an earlier file; writing them back would lose whatever
            // the unreadable file holds.
            if (_loadError is not null)
                throw new InvalidOperationException(
                    $"The rules file {_path} can't be read ({_loadError}); fix or remove it before changing rules.");
            var rules = _current.Rules.ToList();
            change(rules);
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = _path + ".tmp";
            await File.WriteAllTextAsync(temp,
                JsonSerializer.Serialize(new RulesFile { Version = CurrentVersion, Rules = rules }, JsonOpts), ct)
                .ConfigureAwait(false);
            File.Move(temp, _path, overwrite: true);
            _current = new ActionRuleSet(rules);
            _loadedFrom = Stamp();
            _loadError = null;
        }
        finally
        {
            _lock.Release();
        }
    }

    private (DateTime, long)? Stamp()
    {
        var info = new FileInfo(_path);
        return info.Exists ? (info.LastWriteTimeUtc, info.Length) : null;
    }

    private async Task ReloadIfChangedAsync(CancellationToken ct)
    {
        (DateTime, long)? stamp;
        try { stamp = Stamp(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Cannot read action rules file {Path}", _path); return; }

        if (stamp == _loadedFrom) return;
        if (stamp is null)
        {
            _current = ActionRuleSet.Empty;
            _loadedFrom = null;
            _loadError = null;
            return;
        }

        try
        {
            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096, useAsync: true);
            var file = await JsonSerializer.DeserializeAsync<RulesFile>(stream, JsonOpts, ct).ConfigureAwait(false);
            var rules = (file?.Rules ?? [])
                .Where(r => !string.IsNullOrWhiteSpace(r.Id))
                .ToList();
            _current = new ActionRuleSet(rules);
            _loadError = null;
            _logger.LogInformation("Loaded {Count} action rule(s) from {Path}", rules.Count, _path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _loadError = ex.Message;
            _logger.LogError(ex, "Failed to load action rules from {Path}; keeping the previous rules", _path);
        }
        _loadedFrom = stamp;
    }

    private sealed class RulesFile
    {
        public int Version { get; set; } = CurrentVersion;
        public List<ActionRule> Rules { get; set; } = [];
    }
}