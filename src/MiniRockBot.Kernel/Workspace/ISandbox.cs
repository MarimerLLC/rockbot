using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;

namespace MiniRockBot.Kernel.Workspace;

/// <summary>Result of a sandbox command; see the sandbox's <c>ExecResponse</c>.</summary>
public sealed record ExecResult(
    int? ExitCode, bool TimedOut, string Stdout, string Stderr, string? StdoutPath, string? StderrPath);

/// <summary>One directory entry in the workspace; <paramref name="Size"/> is null for a directory.</summary>
public sealed record WorkspaceEntry(string Name, bool Directory, long? Size = null, DateTimeOffset? Modified = null);

/// <summary>An operation the sandbox refused or could not do; the message is meant for the model.</summary>
public sealed class SandboxException(string message) : Exception(message);

/// <summary>
/// The workspace and its shell. The kernel reaches the workspace only through this, so it works
/// the same whether the sandbox is a local container or another pod.
/// </summary>
public interface ISandbox
{
    Task<ExecResult> ExecAsync(string command, string? cwd, int timeoutSeconds, CancellationToken ct) =>
        ExecAsync(command, cwd, timeoutSeconds, null, ct);

    /// <summary>
    /// Runs a command. <paramref name="environment"/> may set only who is calling
    /// (<c>MINIROCKBOT_SESSION</c>, <c>MINIROCKBOT_RUN</c>), which <c>rb</c> passes to the bridge.
    /// </summary>
    Task<ExecResult> ExecAsync(string command, string? cwd, int timeoutSeconds, IReadOnlyDictionary<string, string>? environment, CancellationToken ct);

    /// <summary>The file's text, or null when it does not exist.</summary>
    Task<string?> ReadFileAsync(string path, CancellationToken ct);

    /// <summary>The file's bytes as stored, for a download, or null when it does not exist. The caller disposes it.</summary>
    Task<Stream?> OpenReadAsync(string path, CancellationToken ct);

    /// <summary>Writes the file, creating its directories.</summary>
    Task WriteFileAsync(string path, string content, CancellationToken ct);

    /// <summary>Writes binary content, creating the file's directories.</summary>
    Task WriteBytesAsync(string path, byte[] content, CancellationToken ct);

    /// <summary>Appends to the file, creating it and its directories.</summary>
    Task AppendFileAsync(string path, string content, CancellationToken ct);

    /// <summary>The directory's entries, or empty when it does not exist.</summary>
    Task<IReadOnlyList<WorkspaceEntry>> ListAsync(string path, CancellationToken ct);
}

/// <summary>Where the sandbox listens and its token; set once the sandbox is running.</summary>
public sealed class SandboxConnection
{
    public Uri? BaseAddress { get; set; }

    public string? Token { get; set; }
}

/// <summary><see cref="ISandbox"/> over the sandbox's HTTP API.</summary>
public sealed class SandboxClient(HttpClient http, SandboxConnection connection) : ISandbox
{
    public Task<ExecResult> ExecAsync(string command, string? cwd, int timeoutSeconds, CancellationToken ct) =>
        ExecAsync(command, cwd, timeoutSeconds, null, ct);

    public async Task<ExecResult> ExecAsync(string command, string? cwd, int timeoutSeconds, IReadOnlyDictionary<string, string>? environment, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, "exec");
        request.Content = JsonContent.Create(new { command, cwd, timeoutSeconds, environment });
        using var response = await SendAsync(request, ct);
        return (await response.Content.ReadFromJsonAsync<ExecResult>(ct))!;
    }

    public async Task<string?> ReadFileAsync(string path, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, "files?path=" + Uri.EscapeDataString(path));
        using var response = await SendAsync(request, ct, allowNotFound: true);
        return response.StatusCode == HttpStatusCode.NotFound ? null : await response.Content.ReadAsStringAsync(ct);
    }

    public async Task<Stream?> OpenReadAsync(string path, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, "files/raw?path=" + Uri.EscapeDataString(path));
        var response = await SendAsync(request, ct, allowNotFound: true, HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }
        // Disposing the content stream releases the connection; the response holds nothing else.
        return await response.Content.ReadAsStreamAsync(ct);
    }

    public async Task WriteFileAsync(string path, string content, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Put, "files?path=" + Uri.EscapeDataString(path));
        request.Content = new StringContent(content, new UTF8Encoding(false), "text/plain");
        using var response = await SendAsync(request, ct);
    }

    public async Task WriteBytesAsync(string path, byte[] content, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Put, "files?path=" + Uri.EscapeDataString(path));
        request.Content = new ByteArrayContent(content);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await SendAsync(request, ct);
    }

    public async Task AppendFileAsync(string path, string content, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, "files/append?path=" + Uri.EscapeDataString(path));
        request.Content = new StringContent(content, new UTF8Encoding(false), "text/plain");
        using var response = await SendAsync(request, ct);
    }

    public async Task<IReadOnlyList<WorkspaceEntry>> ListAsync(string path, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, "files/list?path=" + Uri.EscapeDataString(path));
        using var response = await SendAsync(request, ct, allowNotFound: true);
        return response.StatusCode == HttpStatusCode.NotFound
            ? []
            : (await response.Content.ReadFromJsonAsync<List<WorkspaceEntry>>(ct))!;
    }

    private HttpRequestMessage Request(HttpMethod method, string relative)
    {
        var baseAddress = connection.BaseAddress ?? throw new SandboxException("The sandbox is not running.");
        var request = new HttpRequestMessage(method, new Uri(baseAddress, relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken ct, bool allowNotFound = false,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, completion, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new SandboxException($"The sandbox could not be reached: {ex.Message}");
        }

        if (response.IsSuccessStatusCode || (allowNotFound && response.StatusCode == HttpStatusCode.NotFound))
            return response;

        var message = await response.Content.ReadAsStringAsync(ct);
        response.Dispose();
        throw new SandboxException(string.IsNullOrWhiteSpace(message) ? $"The sandbox answered {(int)response.StatusCode}." : message);
    }
}
