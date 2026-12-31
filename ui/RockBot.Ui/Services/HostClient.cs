using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Net.Http.Json;

namespace RockBot.Ui.Services;

/// <summary>Where the Host is and the token that opens it (<c>Host:Url</c>, <c>Host:AccessToken</c>).</summary>
public sealed class HostConnectionOptions
{
    public string Url { get; set; } = "";
    public string AccessToken { get; set; } = "";
}

/// <summary>A thread as the Host lists it. <see cref="Title"/> is the conversation's name —
/// null while it has none, and then its <see cref="Id"/> names it.</summary>
public sealed record ThreadInfo(
    string Id, string Kind, string Model, DateTimeOffset Created, DateTimeOffset LastActivity, bool Running, string? Title = null);

/// <summary>The Host's thread list, with the model aliases it offers. <see cref="Main"/> is the id of the
/// Main conversation, null when none is chosen.</summary>
public sealed record ThreadList(string DefaultModel, IReadOnlyList<string> Models, IReadOnlyList<ThreadInfo> Threads, string? Main = null);

/// <summary>One message of a thread's history.</summary>
public sealed record HistoryMessage(long Seq, string Role, string Text, DateTimeOffset At);

/// <summary>What removing a thread did: whether the Host took it, and — when it refused —
/// the message to show (the thread is working, or an active schedule owns it).</summary>
public sealed record ThreadRemoval(bool Removed, string? Error);

/// <summary>
/// One feed notification, as the Host stores it: output no client asked for (a schedule's reply,
/// a finished operation, an event run), with the session it belongs to.
/// </summary>
public sealed record Notification(long Id, string SessionId, string RunId, string Kind, string Text, DateTimeOffset At);

/// <summary>What the feed's stream says of a user's conversation: a run took a message
/// (<see cref="Kind"/> "input") or ended ("end").</summary>
public sealed record ThreadNews(string ThreadId, string RunId, string Kind);

/// <summary>A call the bridge's approval gate holds for the user's decision, as the Host lists it
/// (<c>GET /approvals?state=pending</c>). <see cref="Arguments"/> are the call's arguments with
/// secret-looking values hidden.</summary>
public sealed record PendingApproval(
    string Id, string Server, string Tool, string Effect, DateTimeOffset Created, string Caller, string? Session, JsonElement Arguments);

/// <summary>One autonomy rule, as the bridge sends it: calls to <see cref="Tool"/> on
/// <see cref="Server"/> run without asking when every argument named in <see cref="Arguments"/>
/// matches its pattern. The bridge's rule objects keep their PascalCase names, as app.js reads
/// them; everything around them is camelCase.</summary>
public sealed record RuleDefinition(string? Name = null, string? Server = null, string? Tool = null, Dictionary<string, string>? Arguments = null);

/// <summary>One piece of an approved call's result: text, or a binary piece the bridge saved.</summary>
public sealed record ApprovalContentItem(string Type, string? Text = null);

/// <summary>What an approved call did, as the Host's decision answer carries it.</summary>
public sealed record ApprovalCallResult(bool IsError, string? Error = null, IReadOnlyList<ApprovalContentItem>? Content = null);

/// <summary>The grant an approval with repeatMinutes made: the session may call the tool without
/// asking until <see cref="Expires"/>.</summary>
public sealed record ApprovalGrant(DateTimeOffset Expires);

/// <summary>The decided call, as the decision answer carries it: the outcome the card shows.
/// <see cref="OriginalArguments"/> are set when the user changed the arguments before approving,
/// so the call ran with theirs.</summary>
public sealed record DecidedApproval(string Tool, ApprovalCallResult? Result = null, JsonElement? OriginalArguments = null);

/// <summary>A rule proposal: the user kept approving this server/tool's calls, so the bridge
/// proposes a rule that would have let them through.</summary>
public sealed record RuleProposal(string Key, string Server, string Tool, RuleDefinition Rule, int Approvals);

/// <summary>A rule the gate uses: from the bridge's config (<see cref="Id"/> null; changed only
/// there), one the user accepted, or a grant for one session until <see cref="Expires"/>.</summary>
public sealed record RuleInForce(string? Id, string Source, RuleDefinition Rule, DateTimeOffset? Created = null, string? Session = null, DateTimeOffset? Expires = null);

/// <summary>What deciding an approval did: the outcome, the grant it made (if any), the ids
/// approved along with it under that grant, and the rule proposal it triggered (if any).</summary>
public sealed record ApprovalDecisionResult(DecidedApproval Approval, ApprovalGrant? Grant = null, IReadOnlyList<string>? AlsoApproved = null, RuleProposal? Proposal = null);

/// <summary>
/// One operation as the bridge lists it (<c>GET /operations</c>): a background MCP task, an A2A
/// message, a watch, or a question for the user. For a question, <see cref="Arguments"/> is the
/// elicitation (<c>{ message, mode?, url?, requestedSchema? }</c>); an empty <see cref="Server"/>
/// means the agent's own <c>ask_user</c> question.
/// </summary>
public sealed record Operation(
    string Id, string Kind, string Status, string Server, string Tool, JsonElement Arguments,
    string? Session, string Caller, DateTimeOffset Created, DateTimeOffset? Deadline, DateTimeOffset? Ended, string? Reason);

/// <summary>What answering a question returned: the reason the question ended with ("answered",
/// "the user declined", …), or null when the Host gave none.</summary>
public sealed record OperationAnswer(string? Reason);

/// <summary>One MCP server that uses OAuth sign-in, as the bridge lists it
/// (<c>GET /mcp/signin</c>): <see cref="State"/> is "pending", "signed-in" or "sign-in-required".</summary>
public sealed record McpSignInServer(string Name, string State, bool Connected, string? Message);

/// <summary>What starting a sign-in returned: the link for the user to open, or why there is none
/// (the server let the bridge in without one, or the start was refused).</summary>
public sealed record McpSignInStart(string? AuthorizationUrl, string? Error);

/// <summary>One MCP server or A2A agent the bridge lists (<c>GET /servers</c>): <see cref="Source"/>
/// is "config" (defined in the bridge's configuration, read-only here) or "user" (added here),
/// <see cref="Settings"/> the settings with every secret shown as the bridge's mask — property
/// names as bridge.json writes them — and <see cref="Status"/> why it is not connected or usable,
/// or null when it is fine.</summary>
public sealed record ServerEntry(string Name, string Source, JsonElement Settings, string? Status);

/// <summary>The bridge's servers as it lists them (<c>GET /servers</c>): its MCP servers and its
/// A2A agents.</summary>
public sealed record ServersView(IReadOnlyList<ServerEntry> Mcp, IReadOnlyList<ServerEntry> A2a);

/// <summary>One entry of a workspace directory, as the Host lists it
/// (<c>GET /workspace/files</c>): a file's <see cref="Size"/> and <see cref="Modified"/>, or a
/// directory's name.</summary>
public sealed record WorkspaceFile(string Name, bool Directory, long? Size = null, DateTimeOffset? Modified = null);

/// <summary>A workspace directory's listing (<c>GET /workspace/files?path=</c>).</summary>
public sealed record WorkspaceListing(string Path, IReadOnlyList<WorkspaceFile> Entries);

/// <summary>One file to upload to the Host's workspace (<c>POST /workspace/uploads</c>): its name
/// as the picker gave it, and its bytes.</summary>
public sealed record UploadFile(string Name, Stream Content);

/// <summary>One file an upload stored, as the Host answers it (<c>POST /workspace/uploads</c>):
/// where it landed, what it is called, and how many bytes it has.</summary>
public sealed record UploadedFile(string Path, string Name, long Size);

/// <summary>Model calls added up over a period or for one model, as the Host's usage report
/// carries it. <see cref="FallbackCalls"/> and <see cref="FallbackCost"/> are the calls that
/// answered as a fallback standing in for another model, and what they cost.</summary>
public sealed record UsageTotals(
    string Model, long Calls, long InputTokens, long CachedInputTokens, long OutputTokens, double Cost,
    long FallbackCalls = 0, double FallbackCost = 0);

/// <summary>One usage period (24h, 7d, 30d): what it added up, and the fires a gate skipped, so
/// no model call was made (#971).</summary>
public sealed record UsagePeriod(string Name, UsageTotals Total, long SkippedFires);

/// <summary>One run's model calls added up, as the usage report's recent runs carry it.</summary>
public sealed record UsageRun(
    string RunId, string SessionId, string Model, DateTimeOffset Started, DateTimeOffset Ended,
    long Calls, long InputTokens, long CachedInputTokens, long OutputTokens, double Cost);

/// <summary>The usage report (<c>GET /usage</c>): the period totals, the calls per model since
/// <see cref="Since"/>, and the recent runs.</summary>
public sealed record UsageReport(
    DateTimeOffset Since, IReadOnlyList<UsagePeriod> Periods, IReadOnlyList<UsageTotals> Models, IReadOnlyList<UsageRun> Runs);

/// <summary>One schedule, as the Host lists it (<c>GET /schedules</c>): when it fires, in which
/// zone, what it does, and its state. <see cref="Model"/> is the model of the schedule's
/// session.</summary>
public sealed record Schedule(
    string Id, string SessionId, string? Cron, DateTimeOffset? NextFire, string TimeZone, string Prompt, string? Model,
    bool Enabled, bool Paused, string? Gate, int MaxSkips, int Skips);

/// <summary>The fields a schedule PATCH may carry; the ones it omits stay as they are. app.js's
/// saveSchedule sends only the fields that changed and are not empty.</summary>
public sealed record ScheduleUpdate(string? Prompt = null, string? Cron = null, string? At = null, string? TimeZone = null, string? Model = null);

/// <summary>One background run, as the Host lists it (<c>GET /runs</c>): what it is, who started it
/// (<see cref="ParentId"/>, with its title when it has one), what it did (<see cref="Task"/>,
/// <see cref="Steps"/>, <see cref="Latest"/>) and what state it is in (<see cref="Status"/>:
/// running, queued or finished).</summary>
public sealed record BackgroundRun(
    string Id, string? ParentId, string? ParentTitle, string Model, string Status, DateTimeOffset Created,
    DateTimeOffset LastActivity, long Steps, string Task, string? Latest);

/// <summary>
/// The UI's way to the Host. Every request carries the Host access token, which stays on this
/// server: the browser talks only to the UI.
/// </summary>
public sealed class HostClient(HttpClient http, IHttpClientFactory streamFactory)
{
    public static void Validate(HostConnectionOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Url) || !Uri.TryCreate(options.Url, UriKind.Absolute, out _))
            throw new InvalidOperationException("Host:Url is not set to an absolute URL: the address of RockBot's Host, such as http://host:8080.");
        if (string.IsNullOrWhiteSpace(options.AccessToken))
            throw new InvalidOperationException("Host:AccessToken is not set. Set it with dotnet user-secrets or an environment variable.");
    }

    public static void Configure(HttpClient http, HostConnectionOptions options)
    {
        http.BaseAddress = new Uri(options.Url.TrimEnd('/') + "/");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.AccessToken);
        // Plain calls (lists, history) only; the run and feed streams get a client of their own.
        http.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task<ThreadList> GetThreadsAsync(CancellationToken ct = default) =>
        await http.GetFromJsonAsync<ThreadList>("agui/threads", ct)
        ?? throw new InvalidOperationException("The Host returned no thread list.");

    /// <summary>The newest <paramref name="limit"/> messages of a thread, or those before the message
    /// <paramref name="before"/>, oldest first; an empty list for a thread the Host doesn't know yet.</summary>
    public async Task<IReadOnlyList<HistoryMessage>> GetHistoryAsync(
        string threadId, long? before, int limit, CancellationToken ct = default)
    {
        using var response = await http.GetAsync(
            $"agui/threads/{Uri.EscapeDataString(threadId)}/messages?limit={limit}{(before is { } seq ? $"&before={seq}" : "")}", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return [];
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<HistoryMessage>>(ct) ?? [];
    }

    /// <summary>The newest <paramref name="limit"/> feed items from <paramref name="from"/> until
    /// <paramref name="to"/> (or now), oldest first (<c>GET /agui/notifications</c>).</summary>
    public async Task<IReadOnlyList<Notification>> GetNotificationsAsync(
        DateTimeOffset from, DateTimeOffset? to, int limit, CancellationToken ct = default) =>
        await http.GetFromJsonAsync<List<Notification>>(
            $"agui/notifications?limit={limit}&from={Uri.EscapeDataString(from.ToString("O"))}"
            + (to is { } end ? $"&to={Uri.EscapeDataString(end.ToString("O"))}" : ""), ct) ?? [];

    /// <summary>Makes a thread the Main conversation, for every device, or stops it being that
    /// (<c>PUT</c> or <c>DELETE /agui/threads/{id}/main</c>).</summary>
    public Task SetMainAsync(string threadId, bool main, CancellationToken ct = default) =>
        SendAsync(new HttpRequestMessage(
            main ? HttpMethod.Put : HttpMethod.Delete, $"agui/threads/{Uri.EscapeDataString(threadId)}/main"), ct);

    /// <summary>Names a thread (<c>PATCH /agui/threads/{id}</c>): the title it carries from then
    /// on, or null (or an empty one) to clear it back to its id. Throws
    /// <see cref="HostRefusedException"/> when the Host refuses (no such thread, or a title over
    /// its cap); the message is the Host's reason.</summary>
    public Task RenameThreadAsync(string threadId, string? title, CancellationToken ct = default) =>
        SendAsync(new HttpRequestMessage(new HttpMethod("PATCH"), $"agui/threads/{Uri.EscapeDataString(threadId)}")
        {
            // The title goes even when it is null: that is how a title is cleared.
            Content = JsonContent.Create(new { title }),
        }, ct);

    /// <summary>Removes a thread from the picker (<c>DELETE /agui/threads/{id}</c>): the Host
    /// archives it — it leaves the thread list, and nothing is deleted. A refusal the page can
    /// show (409: the thread is working, or belongs to an active schedule) comes back as the
    /// result's <see cref="ThreadRemoval.Error"/>; any other failure throws
    /// <see cref="HostRefusedException"/>.</summary>
    public async Task<ThreadRemoval> RemoveThreadAsync(string threadId, CancellationToken ct = default)
    {
        using var response = await http.SendAsync(
            new HttpRequestMessage(HttpMethod.Delete, $"agui/threads/{Uri.EscapeDataString(threadId)}"), ct);
        if (response.IsSuccessStatusCode)
            return new ThreadRemoval(true, null);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            return new ThreadRemoval(false, await ErrorOfAsync(response, ct));
        throw new HostRefusedException(await ErrorOfAsync(response, ct), response.StatusCode);
    }

    /// <summary>The approvals waiting for the user's decision, as the Host lists them
    /// (<c>GET /approvals?state=pending</c>).</summary>
    public async Task<IReadOnlyList<PendingApproval>> ListPendingApprovalsAsync(CancellationToken ct = default) =>
        await ReadListAsync<PendingApproval>(new HttpRequestMessage(HttpMethod.Get, "approvals?state=pending"), ct);

    /// <summary>
    /// Approves a waiting call: it runs once, now. <paramref name="repeatMinutes"/> (1 to 240)
    /// also lets the session repeat the tool that long — the grant — and runs the session's other
    /// waiting calls of the tool; <paramref name="arguments"/> changes the call's arguments first:
    /// the top-level keys to set, null removes one, keys left out keep their values. Throws
    /// <see cref="HostRefusedException"/> when the Host refuses (the call was decided already, or
    /// the edit doesn't fit the tool); the message is its reason.
    /// </summary>
    public async Task<ApprovalDecisionResult> ApproveAsync(string id, int? repeatMinutes, JsonElement? arguments, CancellationToken ct = default)
    {
        // Only what was asked for goes: the bridge keeps a key's real value when it isn't sent
        // (hidden arguments included), as app.js sends the decision.
        var body = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (repeatMinutes is { } minutes)
            body["repeatMinutes"] = minutes;
        if (arguments is { } given)
            body["arguments"] = given;
        // The call runs — and the siblings a grant runs — before this answers: no client timeout.
        return await ReadStreamAsync<ApprovalDecisionResult>(PostRequest($"approvals/{Uri.EscapeDataString(id)}/approve", body), ct);
    }

    /// <summary>Rejects a waiting call, with an optional reason for the agent.</summary>
    public async Task<ApprovalDecisionResult> RejectAsync(string id, string? reason, CancellationToken ct = default) =>
        await ReadStreamAsync<ApprovalDecisionResult>(
            PostRequest($"approvals/{Uri.EscapeDataString(id)}/reject", new Dictionary<string, object?>(StringComparer.Ordinal) { ["reason"] = reason }), ct);

    /// <summary>The rule proposals the bridge makes after the user keeps approving the same call.</summary>
    public async Task<IReadOnlyList<RuleProposal>> ListProposalsAsync(CancellationToken ct = default) =>
        await ReadListAsync<RuleProposal>(new HttpRequestMessage(HttpMethod.Get, "approvals/proposals"), ct);

    /// <summary>Accepts a proposed rule: calls like it run without asking from now on.</summary>
    public Task AcceptProposalAsync(string key, CancellationToken ct = default) =>
        SendAsync(PostRequest($"approvals/proposals/{Uri.EscapeDataString(key)}/accept", new { }), ct);

    /// <summary>Dismisses a proposed rule.</summary>
    public Task DismissProposalAsync(string key, CancellationToken ct = default) =>
        SendAsync(PostRequest($"approvals/proposals/{Uri.EscapeDataString(key)}/dismiss", new { }), ct);

    /// <summary>Every rule the gate uses: the bridge config's, the ones the user accepted, and
    /// the session grants.</summary>
    public async Task<IReadOnlyList<RuleInForce>> ListRulesAsync(CancellationToken ct = default) =>
        await ReadListAsync<RuleInForce>(new HttpRequestMessage(HttpMethod.Get, "approvals/rules"), ct);

    /// <summary>Removes an accepted rule or a grant (the config's rules are changed in the config).</summary>
    public Task RemoveRuleAsync(string id, CancellationToken ct = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"approvals/rules/{Uri.EscapeDataString(id)}"), ct);

    /// <summary>The operations as the bridge lists them (<c>GET /operations</c>): what runs in the
    /// background, newest first. <paramref name="all"/> also takes the ended ones
    /// (<c>?all=true&amp;limit=50</c>, as app.js's loadOperations does with "Show finished").</summary>
    public async Task<IReadOnlyList<Operation>> ListOperationsAsync(bool all = false, CancellationToken ct = default) =>
        await ReadListAsync<Operation>(new HttpRequestMessage(HttpMethod.Get, all ? "operations?all=true&limit=50" : "operations"), ct);

    /// <summary>
    /// Stops a running operation (<c>POST /operations/{id}/cancel</c>): the bridge asks its server
    /// to stop and tells the operation's session. A question is not cancelled this way — only the
    /// user answers or declines it — so the cards only offer this for the operations that run.
    /// Throws <see cref="HostRefusedException"/> when the operation has ended already or isn't
    /// the caller's; the message is the Host's reason.
    /// </summary>
    public Task CancelOperationAsync(string id, CancellationToken ct = default) =>
        SendAsync(PostRequest($"operations/{Uri.EscapeDataString(id)}/cancel", new { }), ct);

    /// <summary>
    /// Answers a waiting question (<c>POST /operations/{id}/answer</c>): "accept" with the form's
    /// content, or "decline". Throws <see cref="HostRefusedException"/> when the question has ended
    /// already or the answer doesn't fit what was asked; the message is the Host's reason. Goes
    /// through the stream client: answering a task's question updates the server's task, which can
    /// take as long as a call does.
    /// </summary>
    public Task<OperationAnswer> AnswerOperationAsync(
        string id, string action, IReadOnlyDictionary<string, JsonElement>? content, CancellationToken ct = default) =>
        ReadStreamAsync<OperationAnswer>(PostRequest($"operations/{Uri.EscapeDataString(id)}/answer",
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["action"] = action, ["content"] = content }), ct);

    /// <summary>The MCP servers that use OAuth sign-in, as the bridge lists them
    /// (<c>GET /mcp/signin</c>).</summary>
    public async Task<IReadOnlyList<McpSignInServer>> ListSignInServersAsync(CancellationToken ct = default) =>
        await ReadListAsync<McpSignInServer>(new HttpRequestMessage(HttpMethod.Get, "mcp/signin"), ct);

    /// <summary>
    /// Starts the sign-in to an MCP server (<c>POST /mcp/signin/{server}</c>): the link for the
    /// user to open, or <see cref="McpSignInStart.Error"/> when the start was refused. Goes through
    /// the stream client: the bridge waits up to a minute for the server's authorization step.
    /// </summary>
    public Task<McpSignInStart> StartSignInAsync(string server, CancellationToken ct = default) =>
        ReadStreamAsync<McpSignInStart>(new HttpRequestMessage(HttpMethod.Post, $"mcp/signin/{Uri.EscapeDataString(server)}"), ct);

    /// <summary>Sends the user out of an MCP server (<c>POST /mcp/signout/{server}</c>): the
    /// bridge deletes its tokens for the server, which has to be signed in to again. Throws
    /// <see cref="HostRefusedException"/> when there is no such server; the message is the
    /// bridge's reason.</summary>
    public Task SignOutAsync(string server, CancellationToken ct = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, $"mcp/signout/{Uri.EscapeDataString(server)}"), ct);

    /// <summary>The MCP servers and A2A agents the bridge knows (<c>GET /servers</c>), as the
    /// agent info dialog's Servers tab lists them.</summary>
    public async Task<ServersView> ListServersAsync(CancellationToken ct = default) =>
        await ReadAsync<ServersView>(new HttpRequestMessage(HttpMethod.Get, "servers"), ct);

    /// <summary>Adds or replaces an MCP server (<c>PUT /servers/mcp/{name}</c>):
    /// <paramref name="settings"/> goes as it is — the bridge keeps a stored secret whose value
    /// comes back as its mask. Throws <see cref="HostRefusedException"/> carrying the bridge's
    /// reason: a bad name, a name the configuration defines, a clash with an A2A agent's, or
    /// settings it cannot use.</summary>
    public Task SaveMcpServerAsync(string name, JsonObject settings, CancellationToken ct = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Put, $"servers/mcp/{Uri.EscapeDataString(name)}")
        {
            Content = JsonContent.Create(settings),
        }, ct);

    /// <summary>Removes an MCP server (<c>DELETE /servers/mcp/{name}</c>); one the bridge's
    /// configuration defines is refused.</summary>
    public Task DeleteMcpServerAsync(string name, CancellationToken ct = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"servers/mcp/{Uri.EscapeDataString(name)}"), ct);

    /// <summary>Adds or replaces an A2A agent (<c>PUT /servers/a2a/{name}</c>), as
    /// <see cref="SaveMcpServerAsync"/> does for MCP servers.</summary>
    public Task SaveA2AAgentAsync(string name, JsonObject settings, CancellationToken ct = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Put, $"servers/a2a/{Uri.EscapeDataString(name)}")
        {
            Content = JsonContent.Create(settings),
        }, ct);

    /// <summary>Removes an A2A agent (<c>DELETE /servers/a2a/{name}</c>).</summary>
    public Task DeleteA2AAgentAsync(string name, CancellationToken ct = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"servers/a2a/{Uri.EscapeDataString(name)}"), ct);

    /// <summary>A workspace directory's listing (<c>GET /workspace/files?path=</c>), as the
    /// Files panel reads it.</summary>
    public async Task<WorkspaceListing> ListWorkspaceFilesAsync(string path, CancellationToken ct = default) =>
        await ReadAsync<WorkspaceListing>(
            new HttpRequestMessage(HttpMethod.Get, $"workspace/files?path={Uri.EscapeDataString(path)}"), ct);

    /// <summary>
    /// Uploads files to the Host's workspace (<c>POST /workspace/uploads</c>, multipart with one
    /// <c>file</c> part per file keeping each file's name, as app.js's submit appends them) and
    /// returns where each landed. The run then sends the paths as <c>forwardedProps.attachments</c>.
    /// Goes through the stream client: a big file has no client timeout, only the caller's token.
    /// Throws <see cref="HostRefusedException"/> when the Host refuses (a file over its cap, a name
    /// it can't store); the message is its reason — the upload endpoint answers refusals in plain
    /// text, and app.js shows those words, so they come through as they are.
    /// </summary>
    public async Task<IReadOnlyList<UploadedFile>> UploadAsync(IReadOnlyList<UploadFile> files, CancellationToken ct = default)
    {
        if (files.Count == 0)
            return [];
        using var form = new MultipartFormDataContent();
        foreach (var file in files)
        {
            // One part per file, named "file" as app.js appends them, with the file's own name.
            form.Add(new StreamContent(file.Content), "file", file.Name);
        }
        var streams = streamFactory.CreateClient(StreamClientName);
        using var response = await streams.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, "workspace/uploads") { Content = form }, ct);
        if (!response.IsSuccessStatusCode)
            throw new HostRefusedException(await UploadErrorOfAsync(response, ct), response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<UploadResult>(ct)
            ?? throw new InvalidOperationException("The Host returned no answer.");
        return result.Files;
    }

    private sealed record UploadResult(IReadOnlyList<UploadedFile> Files);

    /// <summary>The upload endpoint's refusal: the Host answers it in plain text (its
    /// <c>Results.Text</c> words, which app.js shows), so the body comes through as it is; a JSON
    /// problem's reason still comes first, as everywhere.</summary>
    private static async Task<string> UploadErrorOfAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        return JsonReasonOf(body)
            ?? (body.Trim() is { Length: > 0 } text ? text : $"The Host answered {(int)response.StatusCode}.");
    }

    /// <summary>The usage report (<c>GET /usage</c>), as the plain client's Usage tab reads it:
    /// <paramref name="runs"/> recent runs (the Host clamps it to 1 to 500).</summary>
    public async Task<UsageReport> GetUsageAsync(int runs = 30, CancellationToken ct = default) =>
        await ReadAsync<UsageReport>(new HttpRequestMessage(HttpMethod.Get, $"usage?runs={runs}"), ct);

    /// <summary>The schedules (<c>GET /schedules</c>). <paramref name="all"/> also takes the ended
    /// and cancelled ones (<c>?all=true</c>), as app.js's "Show ended" does.</summary>
    public async Task<IReadOnlyList<Schedule>> ListSchedulesAsync(bool all = false, CancellationToken ct = default) =>
        await ReadListAsync<Schedule>(new HttpRequestMessage(HttpMethod.Get, all ? "schedules?all=true" : "schedules"), ct);

    /// <summary>Changes a schedule (<c>PATCH /schedules/{id}</c>): only the fields the body carries
    /// change, the rest stay as they are (app.js's saveSchedule). Throws
    /// <see cref="HostRefusedException"/> carrying the message to show on bad input, or an id that
    /// is not an active schedule.</summary>
    public Task PatchScheduleAsync(string id, ScheduleUpdate update, CancellationToken ct = default) =>
        SendAsync(new HttpRequestMessage(new HttpMethod("PATCH"), $"schedules/{Uri.EscapeDataString(id)}")
        {
            // The web defaults: camelCase, and the nulls left out, so only the changed fields go.
            Content = JsonContent.Create(update, options: WebJson),
        }, ct);

    /// <summary>Pauses a schedule: it stops firing until resumed.</summary>
    public Task PauseScheduleAsync(string id, CancellationToken ct = default) =>
        SendAsync(PostRequest($"schedules/{Uri.EscapeDataString(id)}/pause", new { }), ct);

    /// <summary>Resumes a paused schedule: its skips reset, and its next fire is recomputed from
    /// now. A one-shot whose time has passed needs a new <c>at</c> first.</summary>
    public Task ResumeScheduleAsync(string id, CancellationToken ct = default) =>
        SendAsync(PostRequest($"schedules/{Uri.EscapeDataString(id)}/resume", new { }), ct);

    /// <summary>Cancels a schedule: it never fires again. Its session and its history stay.</summary>
    public Task CancelScheduleAsync(string id, CancellationToken ct = default) =>
        SendAsync(PostRequest($"schedules/{Uri.EscapeDataString(id)}/cancel", new { }), ct);

    /// <summary>The background runs (<c>GET /runs</c>), newest first, whoever started them.
    /// <paramref name="all"/> also takes the finished ones, as the panel's "Show finished" does.</summary>
    public Task<IReadOnlyList<BackgroundRun>> ListRunsAsync(bool all = false, CancellationToken ct = default) =>
        ReadListAsync<BackgroundRun>(new HttpRequestMessage(HttpMethod.Get, all ? "runs?all=true" : "runs"), ct);

    /// <summary>Stops a background run (<c>POST /runs/{id}/stop</c>): the run's parent hears of it
    /// as an event, as it does when the user stops from the chat. Throws
    /// <see cref="HostRefusedException"/> for an id that is not a run's, or when the run has already
    /// finished and nothing was stopped; the message is the one to show.</summary>
    public async Task StopBackgroundRunAsync(string id, CancellationToken ct = default)
    {
        var result = await ReadAsync<StopBackgroundRunResult>(PostRequest($"runs/{Uri.EscapeDataString(id)}/stop", new { }), ct);
        if (!result.Stopped)
            throw new HostRefusedException("This run is not running.");
    }

    private sealed record StopBackgroundRunResult(bool Stopped);

    /// <summary>Sends a background run a message (<c>POST /runs/{id}/messages</c>): more
    /// instructions, or a follow-up question after it finished. Answers what the run does with it —
    /// "working" (it joins the turn under way), "queued" (it takes it when it starts) or "restarted"
    /// (it runs again on its history) — and its outcome still reaches the session that started the
    /// run. Throws <see cref="HostRefusedException"/> for an id that is not a run's, for a blank
    /// message, or when the run is stopping or too many would wait; the message is the one to show.</summary>
    public async Task<string> MessageBackgroundRunAsync(string id, string message, CancellationToken ct = default)
    {
        var result = await ReadAsync<MessageBackgroundRunResult>(
            PostRequest($"runs/{Uri.EscapeDataString(id)}/messages", new { message }), ct);
        return result.State;
    }

    private sealed record MessageBackgroundRunResult(string State);

    /// <summary>The saved responses (<c>GET /saved</c>), newest first: one list for every browser.</summary>
    public Task<IReadOnlyList<SavedResponse>> ListSavedResponsesAsync(CancellationToken ct = default) =>
        ReadListAsync<SavedResponse>(new HttpRequestMessage(HttpMethod.Get, "saved"), ct);

    /// <summary>Saves a response (<c>PUT /saved/{id}</c>); sending one the Host already has changes
    /// nothing. Throws <see cref="HostRefusedException"/> when the Host refuses it.</summary>
    public Task SaveResponseAsync(SavedResponse saved, CancellationToken ct = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Put, $"saved/{Uri.EscapeDataString(saved.Id)}")
        {
            Content = JsonContent.Create(new { saved.Label, saved.Text, saved.ThreadId, saved.SavedAt }),
        }, ct);

    /// <summary>Deletes a saved response (<c>DELETE /saved/{id}</c>), for every browser.</summary>
    public Task DeleteSavedResponseAsync(string id, CancellationToken ct = default) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"saved/{Uri.EscapeDataString(id)}"), ct);

    /// <summary>The JSON options a schedule PATCH is written with: camelCase property names, and
    /// the null fields left out, so the body carries only what changed (app.js's saveSchedule).</summary>
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static HttpRequestMessage PostRequest(string uri, object body) =>
        new(HttpMethod.Post, uri) { Content = JsonContent.Create(body) };

    private async Task<T> ReadAsync<T>(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HostRefusedException(await ErrorOfAsync(response, ct), response.StatusCode);
        return await response.Content.ReadFromJsonAsync<T>(ct)
            ?? throw new InvalidOperationException("The Host returned no answer.");
    }

    /// <summary>Like <see cref="ReadAsync"/>, but through the stream client: no client timeout,
    /// only the caller's token, as <see cref="RunAsync"/>'s. A decision goes through it: approving
    /// runs the call — and the siblings a grant runs — before it answers, so it can take as long
    /// as a run does.</summary>
    private async Task<T> ReadStreamAsync<T>(HttpRequestMessage request, CancellationToken ct)
    {
        var streams = streamFactory.CreateClient(StreamClientName);
        using var response = await streams.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HostRefusedException(await ErrorOfAsync(response, ct), response.StatusCode);
        return await response.Content.ReadFromJsonAsync<T>(ct)
            ?? throw new InvalidOperationException("The Host returned no answer.");
    }

    private async Task<IReadOnlyList<T>> ReadListAsync<T>(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HostRefusedException(await ErrorOfAsync(response, ct), response.StatusCode);
        return await response.Content.ReadFromJsonAsync<List<T>>(ct) ?? [];
    }

    private async Task SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HostRefusedException(await ErrorOfAsync(response, ct), response.StatusCode);
    }

    /// <summary>
    /// Stops the run a thread is working on (<c>POST /agui/threads/{id}/cancel</c>, #988): the
    /// kernel cancels the turn, closes the run and notes the stop, so the thread's stream ends with
    /// <c>rockbot.stopped</c>. Returns whether a run was actually running.
    /// </summary>
    public async Task<bool> StopRunAsync(string threadId, CancellationToken ct = default)
    {
        var result = await ReadAsync<StopRunResult>(PostRequest($"agui/threads/{Uri.EscapeDataString(threadId)}/cancel", new { }), ct);
        return result.Stopped;
    }

    private sealed record StopRunResult(bool Stopped);

    /// <summary>
    /// Sends a message to a thread and yields the AG-UI events of the run that takes it, as JSON
    /// objects (the <c>type</c> property names the event). <paramref name="model"/> is the alias
    /// the thread uses from this message on; <paramref name="attachments"/> are the workspace
    /// paths of files the message carries (as app.js sends them), left out when there are none.
    /// Throws <see cref="HostRefusedException"/> when the Host refuses the message.
    /// </summary>
    public async IAsyncEnumerable<JsonElement> RunAsync(
        string threadId, string text, string? model, IReadOnlyList<string>? attachments = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // Only what was asked for goes: the model and the attachments, as app.js builds them.
        var forwardedProps = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (model is not null)
            forwardedProps["model"] = model;
        if (attachments is { Count: > 0 })
            forwardedProps["attachments"] = attachments;
        var input = new
        {
            threadId,
            runId = Guid.NewGuid().ToString("N"),
            state = new { },
            tools = Array.Empty<object>(),
            context = Array.Empty<object>(),
            messages = new[] { new { id = Guid.NewGuid().ToString("N"), role = "user", content = text } },
            forwardedProps,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "agui") { Content = JsonContent.Create(input) };
        request.Headers.Accept.ParseAdd("text/event-stream");
        // A run can wait in the thread's inbox behind another one, and then takes as long as it
        // takes: no client timeout, only the caller's token.
        var streams = streamFactory.CreateClient(StreamClientName);
        using var response = await streams.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new HostRefusedException(await ErrorOfAsync(response, ct));

        await using var body = await response.Content.ReadAsStreamAsync(ct);
        await foreach (var data in ServerSentEvents.ReadDataAsync(body, ct))
        {
            JsonElement e;
            try
            {
                using var document = JsonDocument.Parse(data);
                e = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }
            yield return e;
        }
    }

    /// <summary>
    /// Follows the Host's notification feed (<c>GET /agui/notify</c>): it replays what came after
    /// <paramref name="after"/> (as the plain client's <c>?after=</c> does), then follows live.
    /// Events that aren't a <c>rockbot.notification</c> custom event are skipped;
    /// <paramref name="onThread"/>, when given, also asks for the news of the user's threads. When the stream
    /// opens, <paramref name="onStreamOpen"/> runs once, before the first notification is yielded.
    /// Throws <see cref="HostRefusedException"/> (with the Host's status) when the Host refuses
    /// the request; the feed's loop stops retrying on 401/403 and reconnects after 5 s otherwise.
    /// </summary>
    public async IAsyncEnumerable<Notification> FollowNotificationsAsync(
        long after, [EnumeratorCancellation] CancellationToken ct = default, Action? onStreamOpen = null,
        Action<ThreadNews>? onThread = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"agui/notify?after={after}{(onThread is null ? "" : "&threads=true")}");
        request.Headers.Accept.ParseAdd("text/event-stream");
        // The feed runs as long as the page does: no client timeout, only the caller's token.
        var streams = streamFactory.CreateClient(StreamClientName);
        using var response = await streams.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new HostRefusedException(await ErrorOfAsync(response, ct), response.StatusCode);
        onStreamOpen?.Invoke();

        await using var body = await response.Content.ReadAsStreamAsync(ct);
        await foreach (var data in ServerSentEvents.ReadDataAsync(body, ct))
        {
            JsonElement e;
            try
            {
                using var document = JsonDocument.Parse(data);
                e = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }
            if (Str(e, "type") != "CUSTOM" || !e.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Object)
                continue;
            if (Str(e, "name") == "rockbot.thread")
                onThread?.Invoke(new ThreadNews(Str(value, "threadId"), Str(value, "runId"), Str(value, "kind")));
            if (Str(e, "name") != "rockbot.notification")
                continue;
            if (!value.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number
                || !id.TryGetInt64(out var notificationId))
                continue;
            yield return new Notification(
                notificationId,
                Str(value, "sessionId"),
                Str(value, "runId"),
                Str(value, "kind"),
                Str(value, "text"),
                value.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(at.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)
                        ? when : DateTimeOffset.UtcNow);
        }
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "" : v.GetRawText()
            : "";

    /// <summary>
    /// Opens a workspace file's bytes, or returns null when it doesn't exist, the path is refused,
    /// or the Host can't be reached.
    /// </summary>
    public async Task<Stream?> OpenWorkspaceFileAsync(string path, CancellationToken ct = default)
    {
        var streams = streamFactory.CreateClient(StreamClientName);
        HttpResponseMessage? response = null;
        try
        {
            response = await streams.GetAsync($"workspace/download?path={Uri.EscapeDataString(path)}",
                HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                return null;
            }
            return new ResponseStream(await response.Content.ReadAsStreamAsync(ct), response);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            response?.Dispose();
            return null;
        }
    }

    /// <summary>The name of the client for streams and downloads: the same address and token, no timeout.</summary>
    public const string StreamClientName = "host-streams";

    private readonly IHttpClientFactory streamFactory = streamFactory;

    private static async Task<string> ErrorOfAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        return JsonReasonOf(body) ?? $"The Host answered {(int)response.StatusCode}.";
    }

    /// <summary>The reason out of an answer body, as app.js reads them: the Host's own refusals
    /// say why in "error"; the ones it passes on from the bridge are problems carrying the reason
    /// in "detail". Detail first, error. Null when the body carries neither.</summary>
    private static string? JsonReasonOf(string body)
    {
        try
        {
            var root = JsonDocument.Parse(body).RootElement;
            foreach (var name in new[] { "detail", "error" })
            {
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString();
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }

    /// <summary>A response body that disposes its response with it.</summary>
    private sealed class ResponseStream(Stream inner, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.ReadAsync(buffer, offset, count, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// The Host refused a request; the message is its reason and <see cref="StatusCode"/> its answer.
/// </summary>
public sealed class HostRefusedException(string message, HttpStatusCode statusCode = default) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}

/// <summary>Reads the <c>data:</c> payloads of a server-sent event stream.</summary>
public static class ServerSentEvents
{
    public static async IAsyncEnumerable<string> ReadDataAsync(Stream body, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var reader = new StreamReader(body);
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    yield return data.ToString();
                    data.Clear();
                }
                continue;
            }
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                    data.Append('\n');
                data.Append(line.AsSpan(line.StartsWith("data: ", StringComparison.Ordinal) ? 6 : 5));
            }
        }
        if (data.Length > 0)
            yield return data.ToString();
    }
}
