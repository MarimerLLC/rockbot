using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace RockBot.Ui.Services;

/// <summary>Where the Host is and the token that opens it (<c>Host:Url</c>, <c>Host:AccessToken</c>).</summary>
public sealed class HostConnectionOptions
{
    public string Url { get; set; } = "";
    public string AccessToken { get; set; } = "";
}

/// <summary>A thread as the Host lists it.</summary>
public sealed record ThreadInfo(string Id, string Kind, string Model, DateTimeOffset Created, DateTimeOffset LastActivity, bool Running);

/// <summary>The Host's thread list, with the model aliases it offers.</summary>
public sealed record ThreadList(string DefaultModel, IReadOnlyList<string> Models, IReadOnlyList<ThreadInfo> Threads);

/// <summary>One message of a thread's history.</summary>
public sealed record HistoryMessage(long Seq, string Role, string Text, DateTimeOffset At);

/// <summary>
/// The UI's way to the Host. Every request carries the Host access token, which stays on this
/// server: the browser talks only to the UI.
/// </summary>
public sealed class HostClient(HttpClient http)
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

    /// <summary>A thread's history, or an empty list for a thread the Host doesn't know yet.</summary>
    public async Task<IReadOnlyList<HistoryMessage>> GetHistoryAsync(string threadId, CancellationToken ct = default)
    {
        using var response = await http.GetAsync($"agui/threads/{Uri.EscapeDataString(threadId)}/messages", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return [];
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<HistoryMessage>>(ct) ?? [];
    }
}
