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

    /// <summary>Compose files added to compose.yaml, such as <c>compose.testmcp.yaml</c> or <c>compose.ntfy.yaml</c>.</summary>
    public List<string> Compose { get; set; } = [];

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
/// One step: exactly one of <see cref="Say"/>, <see cref="Restart"/>, <see cref="WaitNotifications"/>,
/// <see cref="Call"/>, <see cref="Approve"/> (it waits for a match), <see cref="Pushed"/>, <see cref="Get"/>,
/// <see cref="Fixture"/> or <see cref="Answer"/>. For <see cref="WaitNotifications"/>, <see cref="Expect"/>
/// also waits: until one of the notifications matches.
/// </summary>
public sealed class Step
{
    /// <summary>
    /// A read-only MCP call, <c>server tool</c>, made with <c>rb</c> in the sandbox as a check:
    /// <see cref="Expect"/> and <see cref="Reject"/> apply to its output.
    /// </summary>
    public string? Call { get; set; }

    /// <summary>
    /// Approve, as the user would, every waiting call whose <c>server/tool arguments</c> matches this
    /// regular expression. Fails when none does.
    /// </summary>
    public string? Approve { get; set; }

    /// <summary>Wait until the scenario's ntfy server has received a push whose <c>title\nmessage</c> matches.</summary>
    public string? Pushed { get; set; }

    /// <summary>A GET on the Host, such as <c>/approvals/proposals</c>; <see cref="Expect"/> and <see cref="Reject"/> apply to the body.</summary>
    public string? Get { get; set; }

    /// <summary>
    /// A POST of <see cref="Text"/> to the test MCP server's <c>/fixture/</c> path, such as
    /// <c>watch/release</c> or <c>poll/1/vote</c>: someone else changing what it serves.
    /// </summary>
    public string? Fixture { get; set; }

    public string? Text { get; set; }

    /// <summary>
    /// Answer, as the user would, the first question waiting (waiting for one to appear):
    /// <c>field=value</c> pairs separated by <c>;</c> for a server's form, or <c>text:…</c> for the agent's own question.
    /// </summary>
    public string? Answer { get; set; }

    /// <summary>
    /// A message to mini-rockbot from another agent (inbound A2A, as caller <c>peer</c>; needs
    /// <c>compose.inbound.yaml</c> and <c>compose.testcaller.yaml</c>). When the last one's task asked
    /// for input, this answers it. The step waits until the task ends or asks; <see cref="Expect"/> and
    /// <see cref="Reject"/> apply to <c>state: text</c>.
    /// </summary>
    public string? A2A { get; set; }

    /// <summary>Wait this many seconds, for something that should not happen to have its chance.</summary>
    public int? Pause { get; set; }

    /// <summary>
    /// A user message, sent to <see cref="Thread"/>; the step waits for the run to finish.
    /// <c>{local:ZONE:+N}</c> becomes the wall-clock time (<c>HH:mm</c>) in time zone ZONE, N minutes
    /// after the scenario started, rounded down to the minute.
    /// </summary>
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

    /// <summary>
    /// <c>ZONE:+N</c>, as in <c>{local:…}</c>: the notifications must not arrive before that minute
    /// (a schedule set in the wrong time zone fires at the wrong time). <see cref="Expect"/> applies
    /// to their text.
    /// </summary>
    public string? NotBefore { get; set; }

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

    /// <summary>
    /// The Host's <c>GET /usage</c>, read before the stack stops, agrees with the kernel's usage
    /// table: the same calls, cost and runs (item 20).
    /// </summary>
    public bool UsageReport { get; set; }
}
