using System.Text.Json;

namespace RockBot.Tools.Mcp;

/// <summary>
/// <c>mcp_find_tools(query, limit)</c>, lazy mode's way in (#612, porting mcp-aggregator#42's
/// <c>find_tools</c>). Ranks the typed tools with <see cref="McpToolSearch"/>, activates the
/// matches for the calling session, and returns each with its full input schema. Activated
/// tools are callable by typed name from the agent loop's next iteration.
/// <para>
/// Server prompts are searched too (#616): matching ones come back in a separate <c>prompts</c>
/// list as <c>{server}__{prompt}-prompt</c> tools, activated the same way. Calling one returns the
/// prompt's messages, which the model then follows.
/// </para>
/// <para>
/// There is no "return schemas without activating" variant: a schema the model can't call by
/// name is just <c>mcp_invoke_tool</c> with extra steps, which the aggregator found too.
/// </para>
/// </summary>
public sealed class McpFindToolsExecutor(McpTypedToolSurface surface, McpServerIndex index) : IToolExecutor
{
    public const int DefaultLimit = 10;
    public const int MaxLimit = 25;

    public const string Description =
        "Search the connected MCP servers' tools by keyword (e.g. \"send email\", \"list calendar events\"). " +
        "Each match comes back with its typed name ({server}__{tool}) and full parameter schema, and becomes " +
        "callable by that name in this conversation — call it next, as a normal tool. Search again with other " +
        "words if nothing fits. Matching server prompts (workflows such as a daily briefing) come back as " +
        "{server}__{prompt}-prompt tools: calling one returns the prompt's messages, which you then follow. " +
        "Before a server's first use, read its mcp/{server} skill (get_skill) if one exists.";

    public const string ParametersSchema =
        """{"type":"object","properties":{"query":{"type":"string","description":"Keywords for the action, data or workflow you need, e.g. 'send email', 'calendar events' or 'daily briefing'"},"limit":{"type":"integer","description":"Most results to return (default 10, max 25)"}},"required":["query"]}""";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public Task<ToolInvokeResponse> ExecuteAsync(ToolInvokeRequest request, CancellationToken ct)
    {
        Dictionary<string, object?> args;
        try
        {
            args = McpToolExecutor.ParseArguments(request.Arguments);
        }
        catch (JsonException ex)
        {
            return Task.FromResult(Error(request, $"Arguments for {McpTypedToolSurface.FindToolsName} must be a JSON object: {ex.Message}"));
        }

        if (!args.TryGetValue("query", out var queryValue) || ToText(queryValue) is not { Length: > 0 } query)
            return Task.FromResult(Error(request, "Missing required parameter: query"));

        var limit = args.TryGetValue("limit", out var limitValue) && ToInt(limitValue) is int requested
            ? Math.Clamp(requested, 1, MaxLimit)
            : DefaultLimit;

        var matches = surface.Find(query, index.Servers, limit);
        var prompts = surface.FindPrompts(query, index.Servers, limit);
        var active = surface.Activate(request.SessionId, matches.Select(m => m.Tool)).ToHashSet(StringComparer.Ordinal);
        active.UnionWith(surface.Activate(request.SessionId, prompts.Select(m => m.Prompt)));

        var toolViews = matches.Select(m => ToolView(m.Tool, active.Contains(m.Tool.Name)));
        var note = Note(matches.Count + prompts.Count, active.Count);

        // The prompts list is left out when nothing matched, so a tools-only result reads as before.
        object payload = prompts.Count == 0
            ? new { query, tools = toolViews, note }
            : new
            {
                query,
                tools = toolViews,
                prompts = prompts.Select(m => new
                {
                    name = m.Prompt.Name,
                    server = m.Prompt.ServerName,
                    prompt = m.Prompt.PromptName,
                    description = m.Prompt.Description,
                    inputSchema = ParseSchema(m.Prompt.InputSchema),
                    activated = active.Contains(m.Prompt.Name)
                }),
                note
            };

        return Task.FromResult(new ToolInvokeResponse
        {
            ToolCallId = request.ToolCallId,
            ToolName = request.ToolName,
            Content = JsonSerializer.Serialize(payload, JsonOptions)
        });
    }

    /// <summary>
    /// One matched tool. <c>returns</c>, the shape of its result (#876), is there only for a tool
    /// that declares an <c>outputSchema</c>, so every other match reads as before.
    /// </summary>
    private static Dictionary<string, object?> ToolView(McpWrapperTool tool, bool activated)
    {
        var view = new Dictionary<string, object?>
        {
            ["name"] = tool.Name,
            ["server"] = tool.ServerName,
            ["serverId"] = tool.ServerId,
            ["tool"] = tool.ToolName,
            ["description"] = tool.Description,
            ["inputSchema"] = ParseSchema(tool.InputSchema)
        };
        if (McpOutputShape.Describe(tool.OutputSchema) is { } shape)
            view["returns"] = shape[McpOutputShape.Prefix.Length..];
        view["activated"] = activated;
        return view;
    }

    private static string Note(int matches, int activated) => (matches, activated) switch
    {
        (0, _) => "No tools matched. Try different or fewer keywords, or mcp_list_services to see every server.",
        (_, 0) => "These tools could not be activated for this conversation. Call them through " +
                  "mcp_invoke_tool(server_name, tool_name, arguments), and prompts through mcp_get_prompt.",
        _ => "Tools marked activated are now callable by their typed name. Call the one you need directly."
    };

    private static JsonElement? ParseSchema(string? schema)
    {
        if (string.IsNullOrWhiteSpace(schema))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(schema);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ToText(object? value) => value switch
    {
        string s => s.Trim(),
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString()?.Trim(),
        _ => null
    };

    private static int? ToInt(object? value) => value switch
    {
        int i => i,
        long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
        double d => (int)d,
        string s when int.TryParse(s, out var parsed) => parsed,
        JsonElement { ValueKind: JsonValueKind.Number } e when e.TryGetInt32(out var n) => n,
        JsonElement { ValueKind: JsonValueKind.String } e when int.TryParse(e.GetString(), out var parsed) => parsed,
        _ => null
    };

    private static ToolInvokeResponse Error(ToolInvokeRequest request, string message) => new()
    {
        ToolCallId = request.ToolCallId,
        ToolName = request.ToolName,
        Content = message,
        IsError = true
    };
}
