using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace RockBot.Bridge.Mcp;

/// <summary>
/// Moves files between the workspace and a server that stages them (<see cref="McpFileSettings"/>),
/// as RockBot's attachment gateway does with its shared volume: the model names a workspace path or
/// gets one back, and the bytes go between the sandbox's file API and the server's staging endpoint
/// without passing through the model or the Host. Large files are streamed, never held whole.
/// </summary>
internal sealed class McpFiles(IHttpClientFactory httpFactory, IOptionsMonitor<BridgeOptions> options, ILogger<McpFiles> logger)
{
    public const string HttpClientName = "mcp-files";

    /// <summary>What the bridge does with the tool's files, added to its description in search results.</summary>
    public string Note(McpFileSettings files, string tool) =>
        Workspace() is null ? ""
        : files.Uploads.TryGetValue(tool, out var param)
            ? $" [rockbot: an item in '{param}' may be {{\"path\": \"<workspace path>\"}} instead, with an optional name; " +
              "the bridge sends that workspace file when the call runs.]"
        : files.Downloads.ContainsKey(tool)
            ? " [rockbot: the bridge saves the file in the workspace under inbox/ and returns its path as savedTo, " +
              "whatever its size, up to the server's limit; it sets the download mode itself.]"
        : "";

    /// <summary>
    /// Before the call runs (after any approval): sets a download tool's arguments, and turns each
    /// workspace <c>path</c> in an upload tool's items into the file's content or a staged attachment.
    /// Returns a failure to give the caller, or null.
    /// </summary>
    public async Task<McpCallResponse?> PrepareAsync(
        string server, McpServerSettings settings, string tool, Dictionary<string, object?> arguments, CancellationToken ct)
    {
        try
        {
            return await SendFilesAsync(server, settings, tool, arguments, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Sending files for {Server}/{Tool} failed: {Error}", server, tool, ex.Message);
            return McpCallResponse.Fail("failed", $"The files for {server}/{tool} could not be sent, so it was not called: {ex.Message}");
        }
    }

    /// <summary>
    /// After a download tool answers: a result naming an <c>attachmentId</c> is fetched from the
    /// server, saved under <c>inbox/</c> and dropped from the server, and the result says where it is.
    /// </summary>
    public async Task<McpCallResponse> CompleteAsync(string server, McpServerSettings settings, string tool, McpCallResponse response, CancellationToken ct)
    {
        try
        {
            return await SaveFilesAsync(server, settings, tool, response, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Saving the file from {Server}/{Tool} failed: {Error}", server, tool, ex.Message);
            return McpCallResponse.Fail("failed",
                $"{server}/{tool} answered, but the file could not be saved to the workspace: {ex.Message}. Calling it again fetches it again.");
        }
    }

    private async Task<McpCallResponse?> SendFilesAsync(
        string server, McpServerSettings settings, string tool, Dictionary<string, object?> arguments, CancellationToken ct)
    {
        var files = settings.Files;
        if (files.Downloads.TryGetValue(tool, out var set))
            foreach (var (key, value) in set)
                arguments[key] = value;
        if (!files.Uploads.TryGetValue(tool, out var param) || !arguments.TryGetValue(param, out var given)
            || JsonSerializer.SerializeToNode(given) is not JsonArray items)
            return null; // nothing to send, or not a list: the server says what is wrong

        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not JsonObject item || item["path"] is not JsonValue pathValue || !pathValue.TryGetValue<string>(out var path))
                continue;
            if (Workspace() is null)
                return McpCallResponse.Fail("unavailable", $"The bridge has no workspace connection (Bridge:Workspace), so it can't send files to '{server}'.");
            var name = item["name"] is JsonValue n && n.TryGetValue<string>(out var named) && named.Trim().Length > 0
                ? named.Trim() : Path.GetFileName(path.Replace('\\', '/').TrimEnd('/'));
            using var file = await SendWorkspaceAsync(HttpMethod.Get, "files/raw?path=" + Uri.EscapeDataString(path), null, ct);
            if (!file.IsSuccessStatusCode)
                return McpCallResponse.Fail("invalid-arguments",
                    $"{param}[{i}].path '{path}' can't be sent: {await MessageAsync(file, ct)}");

            item.Remove("path");
            item["name"] = name;
            if (file.Content.Headers.ContentLength is { } length && length <= files.InlineMaxBytes)
            {
                item["base64Content"] = Convert.ToBase64String(await file.Content.ReadAsByteArrayAsync(ct));
                continue;
            }

            // Larger: streamed from the sandbox straight into the server's staging area.
            using var form = new MultipartFormDataContent();
            var body = new StreamContent(await file.Content.ReadAsStreamAsync(ct));
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(body, "file", name);
            using var staged = await SendServerAsync(HttpMethod.Post, settings, "", form, ct);
            if (!staged.IsSuccessStatusCode)
                return McpCallResponse.Fail("failed", $"MCP server '{server}' would not take {path}: {await MessageAsync(staged, ct)}");
            var id = (await staged.Content.ReadFromJsonAsync<JsonObject>(ct))?["attachmentId"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id))
                return McpCallResponse.Fail("failed", $"MCP server '{server}' staged {path} but returned no attachmentId.");
            item["attachmentId"] = id;
            logger.LogInformation("Staged {Path} ({Bytes} bytes) on {Server} as {Id}", path, file.Content.Headers.ContentLength, server, id);
        }

        arguments[param] = JsonSerializer.SerializeToElement(items);
        return null;
    }

    private async Task<McpCallResponse> SaveFilesAsync(string server, McpServerSettings settings, string tool, McpCallResponse response, CancellationToken ct)
    {
        if (response.IsError || !settings.Files.Downloads.ContainsKey(tool))
            return response;
        var content = response.Content.ToList();
        for (var i = 0; i < content.Count; i++)
        {
            if (content[i].Type != "text" || Staged(content[i].Text) is not { } result)
                continue;
            if (Workspace() is null)
                return McpCallResponse.Fail("unavailable", $"The bridge has no workspace connection (Bridge:Workspace), so it can't save files from '{server}'.");
            var id = result["attachmentId"]!.GetValue<string>();
            var name = SafeName(result["name"] is JsonValue n && n.TryGetValue<string>(out var given) ? given : id);
            var target = $"inbox/{Guid.NewGuid():N}"[..14] + "/" + name;

            using (var fetched = await SendServerAsync(HttpMethod.Get, settings, "/" + Uri.EscapeDataString(id), null, ct))
            {
                if (!fetched.IsSuccessStatusCode)
                    return McpCallResponse.Fail("failed", $"MCP server '{server}' staged the file, but fetching it failed: {await MessageAsync(fetched, ct)}");
                var body = new StreamContent(await fetched.Content.ReadAsStreamAsync(ct));
                using var saved = await SendWorkspaceAsync(HttpMethod.Put, "files?path=" + Uri.EscapeDataString(target), body, ct);
                if (!saved.IsSuccessStatusCode)
                    return McpCallResponse.Fail("failed", $"The file from '{server}' could not be saved to {target}: {await MessageAsync(saved, ct)}");
            }

            try
            {
                using var _ = await SendServerAsync(HttpMethod.Delete, settings, "/" + Uri.EscapeDataString(id), null, ct);
            }
            catch (HttpRequestException ex)
            {
                // It expires on the server anyway.
                logger.LogWarning("Could not drop attachment {Id} on {Server}: {Error}", id, server, ex.Message);
            }

            logger.LogInformation("Saved {Server}/{Tool} attachment {Id} to {Target}", server, tool, id, target);
            foreach (var spent in new[] { "attachmentId", "expiresAt", "note" })
                result.Remove(spent);
            result["savedTo"] = target;
            content[i] = content[i] with { Text = result.ToJsonString() };
        }

        return response with { Content = content };
    }

    /// <summary>A result object naming a staged file, or null.</summary>
    private static JsonObject? Staged(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.TrimStart()[0] != '{')
            return null;
        try
        {
            return JsonNode.Parse(text) is JsonObject result && result["attachmentId"] is JsonValue id
                && id.TryGetValue<string>(out var value) && value.Length > 0 ? result : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The name a server gave, as one safe path segment.</summary>
    internal static string SafeName(string name)
    {
        var last = Path.GetFileName(name.Replace('\\', '/').TrimEnd('/'));
        var clean = new string(last.Where(c => !char.IsControl(c)).ToArray()).Trim();
        clean = clean.Length > 150 ? clean[..100] + clean[^50..] : clean;
        return clean is "" or "." or ".." ? "file" : clean;
    }

    private WorkspaceSettings? Workspace() =>
        options.CurrentValue.Workspace is { Url.Length: > 0, Token.Length: > 0 } workspace ? workspace : null;

    private Task<HttpResponseMessage> SendWorkspaceAsync(HttpMethod method, string relative, HttpContent? content, CancellationToken ct)
    {
        var workspace = Workspace()!;
        var request = new HttpRequestMessage(method, new Uri(new Uri(workspace.Url!.TrimEnd('/') + "/"), relative)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", workspace.Token);
        return SendAsync(request, ct);
    }

    /// <summary>A request to the server's staging endpoint, with the server's own headers (its key).
    /// The target must stay on the server's own origin: a path that resolved to another host would
    /// carry the key there, so such a request is refused before any header is attached.
    /// <see cref="McpFileSettings.Problem"/> refuses such a path when it is saved; this is the
    /// second gate, for settings that got here another way.</summary>
    private Task<HttpResponseMessage> SendServerAsync(HttpMethod method, McpServerSettings settings, string suffix, HttpContent? content, CancellationToken ct)
    {
        var server = new Uri(settings.Url!);
        var target = new Uri(server, settings.Files.EndpointPath.TrimEnd('/') + suffix);
        if (!string.Equals(target.Scheme, server.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(target.Host, server.Host, StringComparison.OrdinalIgnoreCase)
            || target.Port != server.Port)
            throw new HttpRequestException($"the Files EndpointPath '{settings.Files.EndpointPath}' leads to '{target.GetLeftPart(UriPartial.Authority)}', " +
                $"another origin than the server's URL '{server.GetLeftPart(UriPartial.Authority)}', so the request was refused before any key was sent");
        var request = new HttpRequestMessage(method, target) { Content = content };
        foreach (var (header, value) in settings.Headers)
            request.Headers.TryAddWithoutValidation(header, value);
        return SendAsync(request, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using (request)
            return await httpFactory.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    /// <summary>What a refusal said: a problem's detail, or the text, or the status.</summary>
    private static async Task<string> MessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = (await response.Content.ReadAsStringAsync(ct)).Trim();
        try
        {
            if (JsonNode.Parse(text) is JsonObject problem && (problem["detail"] ?? problem["title"]) is JsonValue detail)
                text = detail.ToString();
        }
        catch (JsonException)
        {
        }
        var status = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
        return text.Length == 0 ? $"HTTP {status}" : $"{(text.Length > 300 ? text[..300] : text)} (HTTP {status})";
    }
}
