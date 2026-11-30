using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace RockBot.Host;

/// <summary>Where a rule suggestion stands (#880).</summary>
public static class ActionRuleSuggestionStatus
{
    /// <summary>Offered and not yet adopted or declined. Listed by <c>list_action_rules</c>.</summary>
    public const string Open = "open";

    /// <summary>The user said no. Quiet for the suggestion window, then only on new evidence.</summary>
    public const string Declined = "declined";

    /// <summary>The rules now cover it (the user set it, or something stricter or looser as asked).</summary>
    public const string Adopted = "adopted";

    /// <summary>Offered, but the pattern behind it is gone (it aged out or turned mixed). Not listed.</summary>
    public const string Lapsed = "lapsed";
}

/// <summary>One rule the dream suggested (#880), and what happened to it.</summary>
public sealed record ActionRuleSuggestion
{
    public required string Id { get; init; }
    public required string Tool { get; init; }

    /// <summary>The target the evidence came from, as the audit names it; used to check whether the rules now cover it.</summary>
    public required string Target { get; init; }

    public string? Server { get; init; }
    public IReadOnlyList<string> Origins { get; init; } = [];
    public required ActionAutonomyLevel Level { get; init; }
    public required ActionRuleSuggestionKind Kind { get; init; }

    /// <summary>The evidence and the offer, in one line, as last sent.</summary>
    public string Summary { get; init; } = "";

    /// <summary>Decisions behind it when last offered.</summary>
    public int EvidenceCount { get; init; }

    public DateTimeOffset OfferedAt { get; init; }
    public int OfferedCount { get; init; }
    public DateTimeOffset? DeclinedAt { get; init; }
    public string? DeclineReason { get; init; }
    public DateTimeOffset? AdoptedAt { get; init; }

    /// <summary>One of <see cref="ActionRuleSuggestionStatus"/>.</summary>
    public string Status { get; init; } = ActionRuleSuggestionStatus.Open;

    /// <summary>The origin the rule would match (suggestions have exactly one).</summary>
    [JsonIgnore]
    public string Origin => Origins.Count > 0 ? Origins[0] : "unknown";

    /// <summary>The exact <c>set_action_rule</c> arguments that adopt it.</summary>
    [JsonIgnore]
    public string SetActionRuleArguments => ActionRuleSuggestionAnalyzer.SetActionRuleArguments(Tool, Server, Origin, Level);

    /// <summary>True when <paramref name="rules"/> already give the suggested level, or go further in the same direction.</summary>
    public bool IsCoveredBy(ActionRuleSet rules)
    {
        if (ActionGateScope.ParseOrigin(Origin) is not { } origin) return false;
        var (current, _) = rules.Resolve(Tool, Target, origin);
        return Kind == ActionRuleSuggestionKind.Loosen ? current <= Level : current >= Level;
    }
}

/// <summary>
/// What the dream has suggested (#880), kept in <c>{BasePath}/action-gate/rule-suggestions.json</c>
/// so a suggestion isn't repeated every cycle and a declined one stays quiet. This file never holds
/// rules: adopting a suggestion is <c>set_action_rule</c> in a turn the user asked for it.
/// </summary>
public sealed class ActionRuleSuggestionStore
{
    /// <summary>Schema version written at the top of the file.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Where the suggestions live, under the agent profile's base path.</summary>
    public const string RelativePath = "action-gate/rule-suggestions.json";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter<ActionRuleSuggestionKind>(JsonNamingPolicy.KebabCaseLower) },
    };

    private readonly string _path;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Creates a store over <paramref name="path"/>.</summary>
    public ActionRuleSuggestionStore(string path, ILogger<ActionRuleSuggestionStore>? logger = null, TimeProvider? time = null)
    {
        _path = path;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The suggestions file.</summary>
    public string FilePath => _path;

    /// <summary>Every suggestion that could be read from the file.</summary>
    public async Task<IReadOnlyList<ActionRuleSuggestion>> ListAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return (await LoadAsync(ct).ConfigureAwait(false)).Entries;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Open suggestions the rules don't already cover: the ones <c>list_action_rules</c> shows.</summary>
    public async Task<IReadOnlyList<ActionRuleSuggestion>> ListOpenAsync(ActionRuleSet rules, CancellationToken ct = default) =>
        (await ListAsync(ct).ConfigureAwait(false))
            .Where(s => s.Status == ActionRuleSuggestionStatus.Open && !s.IsCoveredBy(rules))
            .ToList();

    /// <summary>
    /// Marks a suggestion declined. Never touches the rules. Null when there is no such suggestion.
    /// </summary>
    public async Task<ActionRuleSuggestion?> DeclineAsync(string id, string? reason, CancellationToken ct = default)
    {
        ActionRuleSuggestion? declined = null;
        await MutateAsync(list =>
        {
            var index = list.FindIndex(s => string.Equals(s.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            if (index < 0) return false;
            declined = list[index] with
            {
                Status = ActionRuleSuggestionStatus.Declined,
                DeclinedAt = _time.GetUtcNow(),
                DeclineReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            };
            list[index] = declined;
            return true;
        }, ct).ConfigureAwait(false);
        return declined;
    }

    /// <summary>
    /// The dream's bookkeeping before it offers anything: suggestions the rules now cover become
    /// <see cref="ActionRuleSuggestionStatus.Adopted"/>, open ones whose pattern is gone become
    /// <see cref="ActionRuleSuggestionStatus.Lapsed"/>. Returns the candidates due to be offered
    /// (see <see cref="IsDue"/>); nothing is recorded as offered until <see cref="MarkOfferedAsync"/>.
    /// </summary>
    internal async Task<IReadOnlyList<ActionRuleSuggestionAnalyzer.Candidate>> PrepareAsync(
        IReadOnlyList<ActionRuleSuggestionAnalyzer.Candidate> candidates, ActionRuleSet rules,
        ActionRuleSuggestionAnalyzer.Thresholds thresholds, TimeSpan repeatAfter, TimeSpan quietAfterDecline,
        DateTimeOffset now, CancellationToken ct = default)
    {
        var due = new List<ActionRuleSuggestionAnalyzer.Candidate>();
        var current = candidates.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await MutateAsync(list =>
        {
            var changed = false;
            for (var i = 0; i < list.Count; i++)
            {
                var s = list[i];
                if (s.Status is ActionRuleSuggestionStatus.Open or ActionRuleSuggestionStatus.Declined
                        or ActionRuleSuggestionStatus.Lapsed
                    && s.IsCoveredBy(rules))
                {
                    list[i] = s with { Status = ActionRuleSuggestionStatus.Adopted, AdoptedAt = now };
                    changed = true;
                }
                else if (s.Status == ActionRuleSuggestionStatus.Open && !current.Contains(s.Id))
                {
                    list[i] = s with { Status = ActionRuleSuggestionStatus.Lapsed };
                    changed = true;
                }
            }

            var byId = list.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var candidate in candidates)
            {
                byId.TryGetValue(candidate.Id, out var existing);
                if (IsDue(candidate, existing, thresholds, repeatAfter, quietAfterDecline, now))
                    due.Add(candidate);
            }
            return changed;
        }, ct).ConfigureAwait(false);
        return due;
    }

    /// <summary>Records that <paramref name="offered"/> were sent at <paramref name="now"/>.</summary>
    internal Task MarkOfferedAsync(IReadOnlyList<ActionRuleSuggestionAnalyzer.Candidate> offered, DateTimeOffset now,
        CancellationToken ct = default) =>
        MutateAsync(list =>
        {
            foreach (var c in offered)
            {
                var index = list.FindIndex(s => string.Equals(s.Id, c.Id, StringComparison.OrdinalIgnoreCase));
                var previous = index >= 0 ? list[index] : null;
                var entry = new ActionRuleSuggestion
                {
                    Id = c.Id,
                    Tool = c.Tool,
                    Target = c.Target,
                    Server = c.Server,
                    Origins = [c.Origin],
                    Level = c.Level,
                    Kind = c.Kind,
                    Summary = c.Summary,
                    EvidenceCount = c.EvidenceCount,
                    OfferedAt = now,
                    OfferedCount = (previous?.OfferedCount ?? 0) + 1,
                    DeclinedAt = previous?.DeclinedAt,
                    DeclineReason = previous?.DeclineReason,
                    Status = ActionRuleSuggestionStatus.Open,
                };
                if (index >= 0) list[index] = entry; else list.Add(entry);
            }
            return offered.Count > 0;
        }, ct);

    /// <summary>
    /// Whether a candidate should be offered now, given what happened to it before:
    /// <list type="bullet">
    ///   <item>never offered: yes;</item>
    ///   <item>open or lapsed: only once <paramref name="repeatAfter"/> has passed since it was
    ///   offered <em>and</em> at least the kind's threshold of new decisions came after that;</item>
    ///   <item>declined: not within <paramref name="quietAfterDecline"/> of the decline; after
    ///   that, only on the kind's threshold of new decisions dated after the decline;</item>
    ///   <item>adopted (the user later removed the rule): only on the threshold of new decisions
    ///   since it was adopted.</item>
    /// </list>
    /// </summary>
    internal static bool IsDue(ActionRuleSuggestionAnalyzer.Candidate candidate, ActionRuleSuggestion? existing,
        ActionRuleSuggestionAnalyzer.Thresholds thresholds, TimeSpan repeatAfter, TimeSpan quietAfterDecline,
        DateTimeOffset now)
    {
        if (existing is null) return true;
        var needed = thresholds.For(candidate.Kind);
        return existing.Status switch
        {
            ActionRuleSuggestionStatus.Declined when existing.DeclinedAt is { } declinedAt =>
                now >= declinedAt + quietAfterDecline && candidate.CountSince(declinedAt) >= needed,
            ActionRuleSuggestionStatus.Adopted =>
                candidate.CountSince(existing.AdoptedAt ?? existing.OfferedAt) >= needed,
            _ => now >= existing.OfferedAt + repeatAfter && candidate.CountSince(existing.OfferedAt) >= needed,
        };
    }

    /// <summary>
    /// Applies <paramref name="change"/> and writes the file when it reports a change. Refuses
    /// (<see cref="InvalidOperationException"/>) when the file exists but couldn't be read in full:
    /// writing back what could be read would erase the user's recorded "no"s.
    /// </summary>
    private async Task MutateAsync(Func<List<ActionRuleSuggestion>, bool> change, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (entries, error) = await LoadAsync(ct).ConfigureAwait(false);
            if (error is not null)
                throw new InvalidOperationException(
                    $"The rule suggestions file {_path} can't be read ({error}); fix or remove it before suggestions can change.");
            var list = entries.ToList();
            if (!change(list)) return;
            await AtomicFile.WriteAllTextAsync(_path,
                JsonSerializer.Serialize(new SuggestionsFile { Version = CurrentVersion, Suggestions = list }, JsonOpts), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// The entries that could be read, and why the file couldn't be read in full (null when it
    /// could). Entries are read one at a time, so one bad entry still leaves the rest listable; but
    /// any failure, including a transient I/O error, blocks writes (<see cref="MutateAsync"/>).
    /// </summary>
    private async Task<(IReadOnlyList<ActionRuleSuggestion> Entries, string? Error)> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(_path)) return ([], null);

        JsonDocument document;
        try
        {
            await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096, useAsync: true);
            document = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Could not read action-rule suggestions from {Path}; suggestions won't change until it is fixed", _path);
            return ([], ex.Message);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !TryGetProperty(document.RootElement, "suggestions", out var array)
                || array.ValueKind != JsonValueKind.Array)
            {
                _logger.LogError("Action-rule suggestions file {Path} has no suggestions array; suggestions won't change until it is fixed", _path);
                return ([], "no suggestions array");
            }

            var entries = new List<ActionRuleSuggestion>();
            string? error = null;
            var index = 0;
            foreach (var element in array.EnumerateArray())
            {
                try
                {
                    if (element.Deserialize<ActionRuleSuggestion>(JsonOpts) is { } entry && !string.IsNullOrWhiteSpace(entry.Id))
                        entries.Add(entry);
                    else
                        error ??= $"entry {index} has no id";
                }
                catch (JsonException ex)
                {
                    error ??= $"entry {index}: {ex.Message}";
                }
                index++;
            }

            if (error is not null)
                _logger.LogError("Action-rule suggestions file {Path} has an unreadable entry ({Error}); suggestions won't change until it is fixed",
                    _path, error);
            return (entries, error);
        }
    }

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private sealed class SuggestionsFile
    {
        public int Version { get; set; } = CurrentVersion;
        public List<ActionRuleSuggestion> Suggestions { get; set; } = [];
    }
}
