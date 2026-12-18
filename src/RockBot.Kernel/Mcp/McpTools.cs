using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using RockBot.Kernel.Workspace;

namespace RockBot.Kernel.Mcp;

/// <summary>
/// The <c>mcp_search</c> and <c>mcp_call</c> tools: thin clients of the bridge, which holds the
/// servers' credentials. Large results and binary content go to files in the workspace.
/// </summary>
public static class McpTools
{
    /// <summary>Longest result returned whole; a longer one is saved under <c>.out/</c>.</summary>
    public const int MaxInlineChars = 20_000;

    /// <summary>How much of a saved result is returned.</summary>
    public const int HeadChars = 4_000;

    /// <summary>Longest server instructions returned whole; longer ones are saved under <c>.out/</c>.</summary>
    public const int MaxInlineInstructions = 2_000;

    public static IEnumerable<AIFunction> Create(IMcpBridge bridge, ISandbox sandbox) =>
    [
        AIFunctionFactory.Create(
            async (
                [Description("Words describing what you want to do, e.g. \"send email\" or \"calendar events\".")] string query,
                [Description("Only this server's tools. With an empty query, lists all of them.")] string? server = null,
                CancellationToken ct = default) =>
                await SearchAsync(bridge, sandbox, query, server, ct),
            "mcp_search",
            "Find tools on the user's MCP servers: email, calendar and other services the user has connected. " +
            "Returns the servers, and for each matching tool its server, name, effect, description and input schema."),

        AIFunctionFactory.Create(
            async (
                AIFunctionArguments context,
                [Description("The server's name, from mcp_search.")] string server,
                [Description("The tool's name, from mcp_search.")] string tool,
                [Description("The tool's arguments: a JSON object matching its input schema.")] JsonElement? arguments = null,
                CancellationToken ct = default) =>
                await CallAsync(bridge, sandbox, ToolSet.SessionOf(context).Id, ToolSet.RunOf(context), server, tool, arguments, ct),
            "mcp_call",
            "Call a tool on one of the user's MCP servers. Find it with mcp_search first. " +
            "A tool that changes something may need the user's approval first; then its outcome comes later as an event. " +
            "A slow tool may run in the background as an operation: the call returns its id at once, and the result comes later as an event. " +
            // Item 10 (local): told the tool asks the user for a region, qwen4 asked first and didn't call it.
            "A tool that asks the user something during the call asks them itself: call it without asking first, since an answer given to you can't reach it. " +
            "A long result is cut and saved whole under .out/; images and other files are saved under inbox/."),

        AIFunctionFactory.Create(
            async (
                [Description("The server's name, from mcp_search.")] string server,
                [Description("The resource's URI. Leave it out to list the server's resources.")] string? uri = null,
                CancellationToken ct = default) =>
                await ReadAsync(bridge, sandbox, server, uri, ct),
            "mcp_read",
            "Read data an MCP server publishes as a resource (mcp_search marks those servers), such as a list of " +
            "stored credentials or a document. Without a uri, lists the server's resources. Reading changes nothing. " +
            "A long result is cut and saved whole under .out/; files are saved under inbox/."),

        AIFunctionFactory.Create(
            async (
                [Description("The server's name, from mcp_search.")] string server,
                [Description("The prompt's name. Leave it out to list the server's prompts and their arguments.")] string? name = null,
                [Description("The prompt's arguments: a JSON object of strings.")] JsonElement? arguments = null,
                CancellationToken ct = default) =>
                await PromptAsync(bridge, sandbox, server, name, arguments, ct),
            "mcp_prompt",
            "Get a prompt an MCP server offers (mcp_search marks those servers): ready-made instructions or messages " +
            "for a task, filled in with its arguments. Without a name, lists the server's prompts. Changes nothing."),
    ];

    internal static async Task<string> SearchAsync(IMcpBridge bridge, ISandbox sandbox, string query, string? server, CancellationToken ct)
    {
        var result = await bridge.SearchAsync(query, server, ct);
        var text = new StringBuilder();

        if (result.Servers.Count == 0)
            return "The user has no MCP servers configured.";

        text.AppendLine("Servers:");
        foreach (var s in result.Servers)
        {
            var about = string.Join(' ', new[] { s.Title, s.Version }.Where(v => !string.IsNullOrWhiteSpace(v)));
            text.AppendLine(s.Connected
                ? $"- {s.Name}: connected, {s.ToolCount} tools{(s.Resources ? ", resources (mcp_read)" : "")}{(s.Prompts ? ", prompts (mcp_prompt)" : "")}{(about.Length > 0 ? $" ({about})" : "")}"
                : $"- {s.Name}: not connected ({s.Error})");
        }

        text.AppendLine();
        if (result.Tools.Count == 0)
        {
            text.AppendLine(string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(server)
                ? "Give a query, or a server to list its tools."
                : $"No tools matched{(string.IsNullOrWhiteSpace(query) ? "" : $" '{query}'")}{(server is null ? "" : $" on {server}")}.");
        }
        else
        {
            text.AppendLine("Tools:");
            foreach (var t in result.Tools)
            {
                text.AppendLine($"- {t.Server}/{t.Name} [{t.Effect}]{(t.Title is null ? "" : $" {t.Title}:")} {t.Description}".TrimEnd());
                text.AppendLine($"  input: {t.InputSchema.GetRawText()}");
            }
        }

        foreach (var s in result.Servers.Where(s => !string.IsNullOrWhiteSpace(s.Instructions)))
        {
            text.AppendLine();
            if (s.Instructions!.Length <= MaxInlineInstructions)
            {
                text.AppendLine($"Instructions from {s.Name}:").AppendLine(s.Instructions.Trim());
            }
            else
            {
                var path = $".out/mcp-{Slug(s.Name)}-instructions.md";
                await sandbox.WriteFileAsync(path, s.Instructions, ct);
                text.AppendLine(
                    $"Instructions from {s.Name}: {s.Instructions.Length.ToString("N0", CultureInfo.InvariantCulture)} characters, in {path}. Read them before using its tools.");
            }
        }

        return text.ToString().TrimEnd();
    }

    internal static async Task<string> CallAsync(
        IMcpBridge bridge, ISandbox sandbox, string session, string? run, string server, string tool, JsonElement? args, CancellationToken ct)
    {
        var result = await bridge.CallAsync(server, tool, args, session, run, ct);
        if (result.Error == "waiting-for-approval")
            return string.Join("\n", result.Content.Select(c => c.Text)).Trim();
        return await RenderAsync(sandbox, server, tool, result, ct);
    }

    internal static async Task<string> ReadAsync(IMcpBridge bridge, ISandbox sandbox, string server, string? uri, CancellationToken ct) =>
        await RenderAsync(sandbox, server, string.IsNullOrWhiteSpace(uri) ? "resources" : "read", await bridge.ReadAsync(server, uri, ct), ct);

    internal static async Task<string> PromptAsync(
        IMcpBridge bridge, ISandbox sandbox, string server, string? name, JsonElement? arguments, CancellationToken ct) =>
        await RenderAsync(sandbox, server, string.IsNullOrWhiteSpace(name) ? "prompts" : name, await bridge.PromptAsync(server, name, arguments, ct), ct);

    /// <summary>A result as the model sees it: text inline, binaries and long text in workspace files.</summary>
    private static async Task<string> RenderAsync(ISandbox sandbox, string server, string tool, McpCallResult result, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var text = new StringBuilder();
        if (result.IsError)
            text.AppendLine($"The call failed ({result.Error}).");

        var files = 0;
        foreach (var item in result.Content)
        {
            if (item.Data is null)
            {
                text.AppendLine(item.Text);
                continue;
            }

            var bytes = Convert.FromBase64String(item.Data);
            var path = $"inbox/{Slug(server)}-{Slug(tool)}-{id}{(++files > 1 ? $"-{files}" : "")}{Extension(item)}";
            await sandbox.WriteBytesAsync(path, bytes, ct);
            // An image or a PDF is worth more read than described, when the model can see it.
            text.AppendLine(
                $"[{item.Type}{(item.MimeType is null ? "" : $" {item.MimeType}")}{(item.Uri is null ? "" : $" {item.Uri}")}, " +
                $"{bytes.Length.ToString("N0", CultureInfo.InvariantCulture)} bytes, saved to {path}" +
                $"{(FileMedia.IsImageOrPdf(path) ? "; read it to look at it" : "")}]");
        }

        var whole = text.ToString().TrimEnd();
        if (whole.Length == 0)
            return "The call succeeded and returned nothing.";
        if (whole.Length <= MaxInlineChars)
            return whole;

        var saved = $".out/mcp-{Slug(server)}-{Slug(tool)}-{id}.txt";
        await sandbox.WriteFileAsync(saved, whole, ct);
        return $"{whole[..HeadChars]}\n[cut: {whole.Length.ToString("N0", CultureInfo.InvariantCulture)} characters in all; the whole result is in {saved}]";
    }

    private static string Extension(McpContent item)
    {
        var fromMime = item.MimeType?.Split(';')[0].Trim().ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/svg+xml" => ".svg",
            "application/pdf" => ".pdf",
            "audio/wav" or "audio/x-wav" => ".wav",
            "audio/mpeg" => ".mp3",
            "application/json" => ".json",
            "text/plain" => ".txt",
            "text/csv" => ".csv",
            _ => null,
        };
        if (fromMime is not null)
            return fromMime;
        var fromUri = Uri.TryCreate(item.Uri, UriKind.Absolute, out var uri) ? Path.GetExtension(uri.AbsolutePath) : "";
        return fromUri.Length is > 1 and <= 6 && fromUri[1..].All(char.IsAsciiLetterOrDigit) ? fromUri.ToLowerInvariant() : ".bin";
    }

    /// <summary>A name safe in a file name: lowercase letters, digits and dashes.</summary>
    internal static string Slug(string name)
    {
        var slug = new string(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        return slug.Length == 0 ? "x" : slug[..Math.Min(slug.Length, 40)];
    }
}
