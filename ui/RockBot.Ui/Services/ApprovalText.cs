using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RockBot.Ui.Services;

/// <summary>What a card's user asked for: approve (runs once, or with a grant and changed
/// arguments) or reject (with an optional reason). The page sends it to the Host.</summary>
public sealed record ApprovalDecisionRequest(string Id, bool Approve, int? RepeatMinutes, JsonElement? Arguments, string? Reason);

/// <summary>What deciding an approval produced, as the card writes it (app.js's decide()).</summary>
public sealed record ApprovalOutcome(bool IsError, string Headline, string? GrantLine, string ResultText);

/// <summary>
/// One approval card's state across the page's refreshes: a decision being sent, an approved call
/// that ran and failed (the outcome the card shows until it is dismissed), or a decision that did
/// not go through (the error, with the buttons back). A decision that went cleanly has no state:
/// its card goes. The page keeps one per waiting call; refreshes don't replace the cards
/// that hold one (app.js's loadThreadApprovals keeps the busy cards).
/// </summary>
public sealed class ApprovalCardState
{
    public bool Busy { get; set; }
    public bool Deciding { get; set; }
    public bool Decided { get; set; }
    public ApprovalOutcome? Outcome { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// The pure helpers behind the approval cards and the approvals panel: the arguments a user
/// changed, how many waiting calls share one's slot, the rules as words, and the outcome text —
/// all as the plain client (src/RockBot.Host/ui/app.js at 3d02433, since retired) writes them.
/// </summary>
public static class ApprovalText
{
    /// <summary>"Allow for a while": the minutes a grant lets the session repeat the tool
    /// (app.js's REPEAT_MINUTES). The Host takes 1 to 240.</summary>
    public const int RepeatMinutes = 30;

    /// <summary>How long the arguments listing and the result may grow before they are cut
    /// (app.js's short()).</summary>
    public const int MaxArgumentChars = 8000;
    public const int MaxResultChars = 4000;

    /// <summary>The card's line while a decision is being sent (app.js's decide(), with the
    /// task's ellipses).</summary>
    public static string BusyText(bool approving) => approving ? "Approved; running the call…" : "Rejecting…";

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        // Shown in a card as text: keep accents and punctuation readable rather than \u-escaped.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The arguments as pretty JSON, as the card shows them (app.js's pretty()).</summary>
    public static string PrettyArguments(JsonElement arguments)
    {
        try
        {
            return JsonSerializer.Serialize(arguments, Indented);
        }
        catch (JsonException)
        {
            return arguments.GetRawText();
        }
    }

    /// <summary>A rule as pretty JSON, as the proposals list shows it (app.js's pretty()).</summary>
    public static string Pretty(RuleDefinition rule)
    {
        try
        {
            return JsonSerializer.Serialize(rule, Indented);
        }
        catch (JsonException)
        {
            return JsonSerializer.Serialize(rule);
        }
    }

    /// <summary>Cuts what's too long, as app.js's short() does.</summary>
    public static string Short(string text, int max) => text.Length > max ? text[..max] + "…" : text;

    /// <summary>A time as the rest of the UI shows it, in the browser's zone. The sentinel times
    /// (MinValue and MaxValue) can't be shifted into every zone — the shift can leave
    /// DateTimeOffset's range — so those are shown as they come.</summary>
    public static string When(DateTimeOffset at, TimeZoneInfo zone) =>
        (at == DateTimeOffset.MinValue || at == DateTimeOffset.MaxValue
            ? at
            : TimeZoneInfo.ConvertTime(at, zone)).ToString("MMM d, h:mm tt", CultureInfo.InvariantCulture);

    /// <summary>
    /// The top-level arguments the user changed in the editor: new or changed values, null for
    /// removed ones (app.js's changedArguments). Keys left as they were — hidden ones included —
    /// aren't sent, so the bridge keeps their real values. Null changes and no error when nothing
    /// changed; the error is why the text can't be used: invalid JSON, or not an object.
    /// </summary>
    public static (JsonElement? Changes, string? Error) ChangedArguments(JsonElement original, string edited)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(edited);
        }
        catch (JsonException)
        {
            return (null, "The arguments aren't valid JSON.");
        }
        if (parsed is not JsonObject obj)
            return (null, "The arguments must be a JSON object.");

        var changes = new JsonObject();
        foreach (var property in obj)
        {
            var unchanged = original.ValueKind == JsonValueKind.Object
                && original.TryGetProperty(property.Key, out var old)
                && JsonNode.DeepEquals(property.Value, JsonNode.Parse(old.GetRawText()));
            if (!unchanged)
                changes[property.Key] = property.Value?.DeepClone();
        }
        if (original.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in original.EnumerateObject())
            {
                // Missing from the edit: removed, and the bridge drops the key. An explicit null
                // stays a change (app.js's `k in edited`).
                if (!obj.ContainsKey(property.Name))
                    changes[property.Name] = null;
            }
        }
        return changes.Count == 0 ? (null, null) : (JsonSerializer.SerializeToElement(changes), null);
    }

    /// <summary>How many waiting calls share this one's session, server, tool and caller: a run
    /// of related calls is decided once, and approving one with a grant runs them all, oldest
    /// first (app.js's siblingsOf). A call without a session has no siblings.</summary>
    public static int SiblingsOf(PendingApproval approval, IReadOnlyList<PendingApproval> all) =>
        all.Count(other => !string.IsNullOrEmpty(other.Session) && other.Session == approval.Session
            && other.Server == approval.Server && other.Tool == approval.Tool && other.Caller == approval.Caller);

    /// <summary>The header button's accessible count: the waiting calls, and the suggested rules
    /// when there are any.</summary>
    public static string ButtonLabel(int waiting, int proposals) =>
        $"{waiting} waiting for approval" + proposals switch
        {
            0 => "",
            1 => ", 1 suggested rule",
            _ => $", {proposals} suggested rules",
        };

    /// <summary>The notice that a rule was suggested: which calls, and what a rule would do.</summary>
    public static string NewProposalsText(IReadOnlyList<RuleProposal> proposals) => proposals is [var one]
        ? $"You keep approving {one.Server}/{one.Tool}. A suggested rule would let calls like that run without asking."
        : $"{proposals.Count} new suggested rules would let calls you keep approving run without asking.";

    /// <summary>The rule as words (app.js's ruleText): what runs without asking, and when.</summary>
    public static string RuleText(RuleDefinition rule)
    {
        var tool = rule.Tool == "*" ? "Any tool" : rule.Tool;
        return $"{tool} on {rule.Server} runs without asking" +
            (rule.Arguments is { Count: > 0 } arguments
                ? $" when {string.Join(" and ", arguments.Select(pair => $"{pair.Key} is {pair.Value}"))}."
                : ", whatever its arguments.");
    }

    /// <summary>Where a rule in force comes from, as the plain client writes it (app.js's what):
    /// a grant is for one session until a time, the config's rule comes from the bridge's config,
    /// the user's accepted ones carry the time they were accepted. A rule that carries no time
    /// says so without one, rather than showing a sentinel time.</summary>
    public static string RuleSource(RuleInForce rule, Func<DateTimeOffset, string> when) => rule.Source switch
    {
        "grant" => rule.Expires is { } expires
            ? $"for session {rule.Session}, until {when(expires)}"
            : $"for session {rule.Session}",
        "config" => "from the bridge's config",
        _ => rule.Created is { } created
            ? $"accepted {when(created)}"
            : "accepted",
    };

    /// <summary>The outcome of a decision the Host answered, as the card writes it: what ran,
    /// whether the arguments were the user's, the grant it made and the calls it ran along with,
    /// and the result (app.js's decide()).</summary>
    public static ApprovalOutcome OutcomeFrom(ApprovalDecisionResult decision, TimeZoneInfo zone)
    {
        var result = decision.Approval.Result;
        var isError = result?.IsError ?? false;
        var headline = (isError ? $"It ran and failed: {result?.Error ?? ""}" : "Approved: it ran once.")
            + (decision.Approval.OriginalArguments is { ValueKind: JsonValueKind.Object } ? " It ran with your changed arguments." : "")
            + " The agent has been told and goes on.";
        var grantLine = decision.Grant is { } grant
            ? $"This chat may call {decision.Approval.Tool} without asking until {When(grant.Expires, zone)}"
                + (decision.AlsoApproved is { Count: > 0 } also ? $"; {also.Count} more waiting call(s) ran too." : ".")
            : null;
        var text = result is null ? "" : string.Join("\n", (result.Content ?? []).Select(item => item.Text ?? $"[{item.Type}]"));
        return new ApprovalOutcome(isError, headline, grantLine, text);
    }
}
