using System.Text.Json;
using System.Text.Json.Nodes;
using RockBot.Host;
using RockBot.Tools;

namespace RockBot.Wisp;

/// <summary>
/// Running a saved wisp by reference (#899): a <c>spawn_wisps</c> definition of
/// <c>{ "wisp": "&lt;skill&gt;/&lt;resource&gt;", "inputs": { ... } }</c> instead of steps. The saved
/// definition is loaded from the skill store and run as saved, with the given inputs laid over
/// the ones it was saved with, so the caller sends a few values rather than the whole definition.
/// <para>
/// The saved wisp's own <c>inputs</c> are what it accepts: an input it doesn't declare is refused,
/// since a misspelled name would otherwise leave the saved default in place unnoticed.
/// </para>
/// </summary>
internal static class SavedWispReferences
{
    /// <summary>The property that names a saved wisp.</summary>
    internal const string Property = "wisp";

    // Carries the resolved <skill>/<file> from Merge back to ResolveAsync; removed before parsing.
    private const string SavedFromMarker = "$savedFrom";

    private static readonly HashSet<string> AllowedWithReference =
        new(StringComparer.Ordinal) { Property, "inputs", "description" };

    /// <summary>
    /// Replaces every reference in a <c>definitions</c> argument with the saved definition it
    /// names. Returns <paramref name="definitions"/> itself when it holds no reference.
    /// </summary>
    /// <returns>The definitions to parse, or the error that stops the call before anything runs.</returns>
    /// <param name="usedSkills">Receives the name of each skill a saved wisp was loaded from.</param>
    /// <param name="savedFrom">Receives one entry per definition, in order: the
    /// <c>&lt;skill&gt;/&lt;file&gt;</c> it was loaded from, or null for a definition sent in full.</param>
    public static async Task<(JsonElement Definitions, string? Error)> ResolveAsync(
        JsonElement definitions, ISkillStore? skills, ICollection<string>? usedSkills = null,
        IList<string?>? savedFrom = null)
    {
        definitions = ToolArgumentJson.UnwrapStringified(definitions);
        if (definitions.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
            return (definitions, null);

        var items = definitions.ValueKind == JsonValueKind.Array
            ? definitions.EnumerateArray().ToList()
            : [definitions];

        // One read of each skill and resource per call, however many entries name it.
        var store = skills is null ? null : new CachedStore(skills);

        JsonArray? resolved = null;
        for (var i = 0; i < items.Count; i++)
        {
            if (AsReference(items[i]) is not { } reference)
            {
                resolved?.Add(JsonNode.Parse(items[i].GetRawText()));
                savedFrom?.Add(null);
                continue;
            }

            JsonObject? definition;
            string? error;
            try
            {
                (definition, error) = await LoadAsync(reference, store, usedSkills);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A store read that failed, or JSON the node model refuses (a duplicate property
                // name): reported like any other bad reference, not thrown out of the tool call.
                (definition, error) = (null, $"Saved wisp {Describe(items[i])} could not be loaded: {ex.Message}");
            }
            if (definition is null)
                return (definitions, error);

            if (resolved is null)
            {
                resolved = [];
                for (var earlier = 0; earlier < i; earlier++)
                    resolved.Add(JsonNode.Parse(items[earlier].GetRawText()));
            }
            resolved.Add(definition);
            savedFrom?.Add(definition[SavedFromMarker]?.GetValue<string>());
            definition.Remove(SavedFromMarker);
        }

        return resolved is null
            ? (definitions, null)
            : (JsonSerializer.SerializeToElement(resolved), null);
    }

    // A definition that names a saved wisp: an object (or a JSON string holding one) with a "wisp" property.
    private static JsonObject? AsReference(JsonElement item)
    {
        item = ToolArgumentJson.UnwrapStringified(item);
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(Property, out _))
            return null;

        try
        {
            return JsonNode.Parse(item.GetRawText()) as JsonObject;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null; // left for the definition parser to report
        }
    }

    private static string Describe(JsonElement item)
    {
        item = ToolArgumentJson.UnwrapStringified(item);
        return item.ValueKind == JsonValueKind.Object && item.TryGetProperty(Property, out var name)
               && name.ValueKind == JsonValueKind.String
            ? $"'{name.GetString()}'"
            : "(unnamed)";
    }

    /// <summary>Remembers what one <see cref="ResolveAsync"/> call has read from the skill store.</summary>
    private sealed class CachedStore(ISkillStore skills)
    {
        private readonly Dictionary<string, Skill?> _skills = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string?> _bodies = new(StringComparer.OrdinalIgnoreCase);

        public async Task<Skill?> GetAsync(string name)
        {
            if (!_skills.TryGetValue(name, out var skill))
                _skills[name] = skill = await skills.GetAsync(name);
            return skill;
        }

        public async Task<string?> GetResourceAsync(string skillName, string filename)
        {
            var key = $"{skillName}\n{filename}";
            if (!_bodies.TryGetValue(key, out var body))
                _bodies[key] = body = await skills.GetResourceAsync(skillName, filename);
            return body;
        }
    }

    // "calendar/scan" may be a skill itself, with the resource file left off.
    private static async Task<string?> SkillOnlyHintAsync(CachedStore skills, string target)
    {
        var whole = await skills.GetAsync(target.Trim());
        if (whole is null)
            return null;

        var itsWisps = (whole.Manifest ?? []).Where(r => r.Type == SkillResourceType.Wisp).Select(r => r.Filename).ToList();
        return $"'{whole.Name}' is a skill, not a saved wisp. Add the resource file: " +
               (itsWisps.Count > 0 ? $"its saved wisps are {Quote(itsWisps)}." : "it has no saved wisps.");
    }

    private static async Task<(JsonObject? Definition, string? Error)> LoadAsync(
        JsonObject reference, CachedStore? skills, ICollection<string>? usedSkills)
    {
        if (reference[Property] is not JsonValue nameValue || !nameValue.TryGetValue<string>(out var target)
            || !TrySplit(target, out var skillName, out var filename))
            return (null, "'wisp' must name a saved wisp as \"<skill>/<resource file>\", e.g. \"mail/unread.json\".");

        var extra = reference.Select(p => p.Key).Where(k => !AllowedWithReference.Contains(k)).ToList();
        if (extra.Count > 0)
            return (null, $"A saved wisp runs as saved: with 'wisp' only 'inputs' and 'description' can be given, not {Quote(extra)}. " +
                          "To change its steps, fetch it with get_skill_resource and send the full definition.");

        if (skills is null)
            return (null, "Saved wisps are not available on this agent: send the full definition instead.");

        var skill = await skills.GetAsync(skillName);
        if (skill is null)
            return (null, $"Saved wisp '{target}': " +
                          (await SkillOnlyHintAsync(skills, target!) ?? $"skill '{skillName}' was not found."));

        var saved = (skill.Manifest ?? []).Where(r => r.Type == SkillResourceType.Wisp).ToList();
        var entry = saved.FirstOrDefault(r => string.Equals(r.Filename, filename, StringComparison.OrdinalIgnoreCase))
            ?? saved.FirstOrDefault(r => string.Equals(
                Path.GetFileNameWithoutExtension(r.Filename), filename, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
            return (null, $"Saved wisp '{target}': " + (await SkillOnlyHintAsync(skills, target!) is { } hint ? hint + " " : "") +
                          $"Skill '{skillName}' has no Wisp resource '{filename}'. " +
                          (saved.Count > 0 ? $"Its saved wisps are: {Quote(saved.Select(r => r.Filename))}." : "It has no saved wisps."));

        var body = await skills.GetResourceAsync(skillName, entry.Filename);
        if (string.IsNullOrWhiteSpace(body))
            return (null, $"Saved wisp '{skillName}/{entry.Filename}' has no content.");

        var merged = Merge(reference, body, $"{skill.Name}/{entry.Filename}");
        if (merged.Definition is not null)
        {
            usedSkills?.Add(skill.Name);
            merged.Definition[SavedFromMarker] = $"{skill.Name}/{entry.Filename}";
        }
        return merged;
    }

    /// <summary>
    /// The saved definition in <paramref name="savedBody"/> with the reference's inputs and
    /// description laid over it.
    /// </summary>
    internal static (JsonObject? Definition, string? Error) Merge(JsonObject reference, string savedBody, string target)
    {
        JsonObject? definition;
        try
        {
            var node = JsonNode.Parse(savedBody);
            definition = node switch
            {
                JsonObject obj => obj,
                JsonArray { Count: 1 } array => array[0]?.DeepClone() as JsonObject,
                _ => null
            };
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return (null, $"Saved wisp '{target}' is not valid JSON: {ex.Message}");
        }

        if (definition is null || definition["steps"] is not JsonArray)
            return (null, $"Saved wisp '{target}' is not a wisp definition (it has no steps).");

        if (definition["inputs"] is { } savedInputs and not JsonObject)
            return (null, $"Saved wisp '{target}' has 'inputs' that is not a JSON object, so it can't be run by reference. " +
                          "Fix the saved file with get_skill_resource and save_skill.");

        var declared = definition["inputs"] as JsonObject;
        switch (reference["inputs"])
        {
            case null:
                break;

            case JsonObject given:
                var unknown = given.Select(p => p.Key).Where(k => declared is null || !declared.ContainsKey(k)).ToList();
                if (unknown.Count > 0)
                    return (null, $"Saved wisp '{target}' has no input {Quote(unknown)}. " +
                                  (declared is { Count: > 0 }
                                      ? $"Its inputs are: {Quote(declared.Select(p => p.Key))}."
                                      : "It takes no inputs."));

                foreach (var (name, value) in given)
                    declared![name] = value?.DeepClone();
                break;

            default:
                return (null, $"'inputs' for saved wisp '{target}' must be a JSON object of name → value.");
        }

        if (reference["description"] is JsonValue description && description.TryGetValue<string>(out var text)
            && !string.IsNullOrWhiteSpace(text))
            definition["description"] = text;
        else if (definition["description"] is not JsonValue saved || !saved.TryGetValue<string>(out var own)
                 || string.IsNullOrWhiteSpace(own))
            definition["description"] = target; // a definition needs one; the saved file has none

        return (definition, null);
    }

    // "<skill>/<file>": a skill name may itself contain '/', a resource filename may not.
    private static bool TrySplit(string? target, out string skill, out string filename)
    {
        skill = filename = "";
        var slash = target?.Trim().LastIndexOf('/') ?? -1;
        if (slash <= 0)
            return false;

        var trimmed = target!.Trim();
        skill = trimmed[..slash].Trim();
        filename = trimmed[(slash + 1)..].Trim();
        return skill.Length > 0 && filename.Length > 0;
    }

    private static string Quote(IEnumerable<string> names) => string.Join(", ", names.Select(n => $"'{n}'"));
}
