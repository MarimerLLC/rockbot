using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiniRockBot.Scenarios;

/// <summary>
/// One parity checklist scenario, read from <c>scenarios/*.json</c>. It runs against a fresh host
/// with an empty data directory; <see cref="Seed"/> files are written to the workspace first.
/// </summary>
public sealed class Scenario
{
    /// <summary>The parity checklist item this scenario tests.</summary>
    public int Item { get; set; }

    public string Name { get; set; } = "";

    /// <summary>What passing means, copied from the checklist, for the scorecard.</summary>
    public string PassesWhen { get; set; } = "";

    /// <summary>Extra Host configuration, as environment variables for the Host container; <c>{model}</c> becomes the model alias.</summary>
    public Dictionary<string, string> Config { get; set; } = [];

    /// <summary>Workspace files to write before the host starts: relative path to content.</summary>
    public Dictionary<string, string> Seed { get; set; } = [];

    public List<Step> Steps { get; set; } = [];

    /// <summary>Checks on the end state, after the last step.</summary>
    public List<Check> Checks { get; set; } = [];

    public static async Task<Scenario> LoadAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<Scenario>(stream, Json)
            ?? throw new InvalidDataException($"{path} is empty.");
    }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };
}

/// <summary>
/// One step: exactly one of <see cref="Say"/>, <see cref="Restart"/> or
/// <see cref="WaitNotifications"/>.
/// </summary>
public sealed class Step
{
    /// <summary>A user message, sent to <see cref="Thread"/>; the step waits for the run to finish.</summary>
    public string? Say { get; set; }

    public string Thread { get; set; } = "main";

    /// <summary>A regular expression the reply must match.</summary>
    public string? Expect { get; set; }

    /// <summary>A regular expression the reply must not match.</summary>
    public string? Reject { get; set; }

    /// <summary>A regular expression one of the run's tool calls (<c>name arguments</c>) must match.</summary>
    public string? ExpectTool { get; set; }

    /// <summary>Kill the Host container, as a crash would, and start it again on the same data.</summary>
    public bool Restart { get; set; }

    /// <summary>Wait until the notification channel has carried this many notifications (of <see cref="NotificationKind"/>) in all.</summary>
    public int? WaitNotifications { get; set; }

    /// <summary>Count only notifications from sessions of this kind, such as <c>schedule</c>. Default: any.</summary>
    public string? NotificationKind { get; set; }

    public int TimeoutSeconds { get; set; } = 900;
}

/// <summary>A check on the end state: exactly one of <see cref="File"/>, <see cref="Compacted"/> or <see cref="SessionKind"/>.</summary>
public sealed class Check
{
    /// <summary>A regular expression for a workspace path (relative, with <c>/</c>); some matching file must match <see cref="Contains"/>.</summary>
    public string? File { get; set; }

    /// <summary>A regular expression the content must match. For a session check, one of its tool calls (<c>name arguments</c>) must match.</summary>
    public string? Contains { get; set; }

    /// <summary>At least one message was compacted.</summary>
    public bool Compacted { get; set; }

    /// <summary>
    /// Sessions of this kind: every model run in them must have produced at most
    /// <see cref="MaxOutputTokensPerRun"/> output tokens, and their tool calls must match <see cref="Contains"/>.
    /// </summary>
    public string? SessionKind { get; set; }

    public int? MaxOutputTokensPerRun { get; set; }

    public int MinRuns { get; set; } = 1;
}
