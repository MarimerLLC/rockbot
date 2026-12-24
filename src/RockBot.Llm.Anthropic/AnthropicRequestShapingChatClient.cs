// Ported from MarimerLLC/rockbot src/RockBot.Llm.Anthropic/AnthropicRequestShapingChatClient.cs at ff6c5cc.
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic.Core;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using Microsoft.Extensions.AI;

namespace RockBot.Llm.Anthropic;

/// <summary>
/// Sits on top of the Anthropic SDK's <see cref="IChatClient"/> and shapes each request the way
/// RockBot needs: a top-level <c>cache_control</c> marker so the stable prompt prefix is cached,
/// the tier's reasoning effort, a real output cap, and no sampling parameters. SDK errors are
/// rethrown as <see cref="ClientResultException"/> so fallback classification and
/// context-overflow recovery, written against the OpenAI SDK, handle them unchanged.
/// </summary>
internal sealed partial class AnthropicRequestShapingChatClient : DelegatingChatClient
{
    private readonly string _modelId;
    private readonly int _defaultMaxOutputTokens;
    private readonly CacheControlEphemeral? _cacheControl;
    private readonly ApiEnum<string, Effort>? _effort;

    public AnthropicRequestShapingChatClient(
        IChatClient inner,
        string modelId,
        int defaultMaxOutputTokens,
        CacheControlEphemeral? cacheControl,
        ApiEnum<string, Effort>? effort)
        : base(inner)
    {
        _modelId = modelId;
        _defaultMaxOutputTokens = defaultMaxOutputTokens;
        _cacheControl = cacheControl;
        _effort = effort;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await base.GetResponseAsync(Prepare(messages), Shape(options), cancellationToken);
            AddCacheWriteBreakdown(response);
            return response;
        }
        catch (AnthropicException ex) when (Translate(ex) is { } translated)
        {
            throw translated;
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // A yield cannot sit inside a try with a catch, so the enumerator is driven by hand.
        await using var updates = base.GetStreamingResponseAsync(Prepare(messages), Shape(options), cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            try
            {
                if (!await updates.MoveNextAsync()) yield break;
            }
            catch (AnthropicException ex) when (Translate(ex) is { } translated)
            {
                throw translated;
            }
            yield return updates.Current;
        }
    }

    /// <summary>
    /// The SDK adapter reports cache writes as one total, but 1-hour writes cost 2x input and
    /// 5-minute writes 1.25x. Adds the 1-hour share from the raw response so cost estimates
    /// can price it. The key matches <c>UsageReader.GetCacheWrite1hTokens</c> in RockBot.Host.
    /// </summary>
    internal static void AddCacheWriteBreakdown(ChatResponse response)
    {
        if (response.RawRepresentation is Message { Usage.CacheCreation: { } creation }
            && creation.Ephemeral1hInputTokens is > 0
            && response.Usage is { } usage)
        {
            (usage.AdditionalCounts ??= [])["CacheCreation1hInputTokens"] = creation.Ephemeral1hInputTokens;
        }
    }

    internal IEnumerable<ChatMessage> Prepare(IEnumerable<ChatMessage> messages)
    {
        var placed = PlaceSystemMessages(messages);
        if (IsGatewayModel(_modelId))
            placed = WithoutReasoning(placed);
        return _cacheControl is null ? placed : MarkSystemPrompt(placed, _cacheControl);
    }

    /// <summary>
    /// Puts a cache breakpoint on the last block of the leading system prompt. The automatic
    /// breakpoint follows the conversation tail, so anything that rewrites earlier history
    /// (a watermark trim of tool results, rare since #710) leaves it nothing to hit; this one keeps the tools and system
    /// prompt cached across those rewrites. The marked content is a copy, so the caller's
    /// history is untouched.
    /// </summary>
    internal static IEnumerable<ChatMessage> MarkSystemPrompt(
        IEnumerable<ChatMessage> messages, CacheControlEphemeral cacheControl)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();

        var last = -1;
        while (last + 1 < list.Count && list[last + 1].Role == ChatRole.System)
            last++;
        if (last < 0)
            return list;

        var system = list[last];
        var textIndex = -1;
        for (var i = system.Contents.Count - 1; i >= 0 && textIndex < 0; i--)
            if (system.Contents[i] is TextContent { Text.Length: > 0 })
                textIndex = i;
        if (textIndex < 0)
            return list;

        var original = (TextContent)system.Contents[textIndex];
        var marked = new TextContent(original.Text)
        {
            AdditionalProperties = original.AdditionalProperties?.Clone(),
        }.WithCacheControl(cacheControl);

        var contents = system.Contents.ToList();
        contents[textIndex] = marked;

        List<ChatMessage> rewritten = [.. list];
        rewritten[last] = new ChatMessage(system.Role, contents)
        {
            AuthorName = system.AuthorName,
            AdditionalProperties = system.AdditionalProperties,
        };
        return rewritten;
    }

    /// <summary>
    /// Leading system messages become the top-level <c>system</c> prompt; the SDK sends any later
    /// one as a mid-conversation <c>{"role":"system"}</c> message, which the API accepts only
    /// between a user turn (tool results count) and an assistant turn or the end of the array.
    /// RockBot's loop injects system nudges in other places too (straight after an assistant
    /// reply, or ahead of further user content), so every non-leading system message is sent as a
    /// user message. Converting all of them, rather than only the misplaced ones, means a message
    /// is sent the same way on every later call, so the prefix stays byte-stable and the prompt
    /// cache keeps hitting; hoisting into the system prompt would invalidate it.
    /// </summary>
    internal static IEnumerable<ChatMessage> PlaceSystemMessages(IEnumerable<ChatMessage> messages)
    {
        var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        List<ChatMessage>? rewritten = null;
        var leading = true;

        for (var i = 0; i < list.Count; i++)
        {
            var message = list[i];
            if (message.Role != ChatRole.System)
                leading = false;
            else if (!leading)
            {
                rewritten ??= [.. list];
                rewritten[i] = new ChatMessage(ChatRole.User, message.Contents)
                {
                    AuthorName = message.AuthorName,
                    AdditionalProperties = message.AdditionalProperties,
                };
            }
        }

        return rewritten ?? list;
    }

    /// <summary>
    /// Claude 5 models tie each thinking block to everything sent before it, and Claude Sonnet 5.6
    /// answers a changed prefix with a 400. RockBot's system prompt changes with the date, the
    /// user's memory and their location, and compaction rewrites history, so the API is asked to
    /// drop the blocks that no longer match instead.
    /// </summary>
    private const string BlockBindingBeta = "thinking-binding-controls-2026-08-01";

    private static readonly ThinkingConfigAdaptive DropChangedThinking = ThinkingConfigAdaptive.FromRawUnchecked(
        new Dictionary<string, JsonElement>
        {
            ["type"] = JsonSerializer.SerializeToElement("adaptive"),
            ["block_binding"] = JsonSerializer.SerializeToElement(new { prefix_mismatch_behavior = "drop_block" }),
        });

    [GeneratedRegex(@"^claude-[a-z]+-[5-9](-|$)")]
    private static partial Regex ChecksThinking();

    /// <summary>
    /// A gateway's id for a model (<c>anthropic/claude-sonnet-5.6</c>). A gateway may not pass the
    /// beta header on, so its requests carry no earlier thinking at all, which is always accepted.
    /// </summary>
    private static bool IsGatewayModel(string modelId) => modelId.Contains('/');

    internal static IEnumerable<ChatMessage> WithoutReasoning(IEnumerable<ChatMessage> messages) =>
        messages.Select(m =>
        {
            if (!m.Contents.Any(c => c is TextReasoningContent))
                return m;
            var kept = m.Contents.Where(c => c is not TextReasoningContent).ToList();
            return new ChatMessage(m.Role, kept.Count > 0 ? kept : [new TextContent("…")])
            {
                AuthorName = m.AuthorName,
                MessageId = m.MessageId,
                AdditionalProperties = m.AdditionalProperties,
            };
        }).ToList();

    internal ChatOptions Shape(ChatOptions? options)
    {
        var shaped = options?.Clone() ?? new ChatOptions();

        // Current Claude models reject any non-default temperature/top_p/top_k with a 400, and
        // RockBot's defaults were tuned for other providers. Dropped rather than forwarded.
        shaped.Temperature = null;
        shaped.TopP = null;
        shaped.TopK = null;

        // The SDK only fills model and max_tokens itself when no factory is supplied, so the
        // factory has to carry both. Captured now: the factory runs after the options are read.
        var callerFactory = shaped.RawRepresentationFactory;
        var modelId = shaped.ModelId ?? _modelId;
        var maxTokens = shaped.MaxOutputTokens ?? _defaultMaxOutputTokens;

        shaped.RawRepresentationFactory = client =>
        {
            var p = callerFactory?.Invoke(client) as MessageCreateParams
                ?? new MessageCreateParams { Model = modelId, MaxTokens = maxTokens, Messages = [] };

            if (p.Thinking is null && ChecksThinking().IsMatch(modelId))
            {
                p = MessageCreateParams.FromRawUnchecked(
                    new Dictionary<string, JsonElement>(p.RawHeaderData) { ["anthropic-beta"] = JsonSerializer.SerializeToElement(BlockBindingBeta) },
                    p.RawQueryData, p.RawBodyData) with { Thinking = DropChangedThinking };
            }

            // Automatic caching: the breakpoint sits on the last cacheable block and moves
            // forward as the conversation grows, so each tool-loop iteration reads everything
            // the previous one wrote.
            if (_cacheControl is not null && p.CacheControl is null)
                p = p with { CacheControl = _cacheControl };

            if (_effort is { } effort && p.OutputConfig?.Effort is null)
                p = p with { OutputConfig = (p.OutputConfig ?? new OutputConfig()) with { Effort = effort } };

            return p;
        };

        return shaped;
    }

    /// <summary>
    /// Maps SDK failures onto <see cref="ClientResultException"/>: an HTTP error keeps its status
    /// and response body (which carries Anthropic's error text, e.g. "credit balance is too low"
    /// or "prompt is too long"); a transport failure gets status 0, which callers already read
    /// as "no response received". Anything else is left alone.
    /// </summary>
    internal static ClientResultException? Translate(AnthropicException ex) => ex switch
    {
        AnthropicApiException api => new ClientResultException(
            api.Message, new TranslatedPipelineResponse((int)api.StatusCode, api.ResponseBody), api),
        AnthropicIOException io => new ClientResultException(io.Message, response: null, io),
        _ => null,
    };

    private sealed class TranslatedPipelineResponse(int status, string body) : PipelineResponse
    {
        private readonly BinaryData _content = BinaryData.FromString(body);

        public override int Status => status;
        public override string ReasonPhrase => string.Empty;
        public override Stream? ContentStream { get; set; }
        public override BinaryData Content => _content;
        protected override PipelineResponseHeaders HeadersCore { get; } = new NoHeaders();
        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => _content;
        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_content);
        public override void Dispose() { }

        private sealed class NoHeaders : PipelineResponseHeaders
        {
            public override bool TryGetValue(string name, out string? value) { value = null; return false; }
            public override bool TryGetValues(string name, out IEnumerable<string>? values) { values = null; return false; }
            public override IEnumerator<KeyValuePair<string, string>> GetEnumerator() =>
                Enumerable.Empty<KeyValuePair<string, string>>().GetEnumerator();
        }
    }
}
