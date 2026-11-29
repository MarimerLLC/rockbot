using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using RockBot.Messaging;
using RockBot.Tools.Mcp;

namespace RockBot.Tools.Tests;

[TestClass]
public class McpToolExecutorTests
{
    [TestMethod]
    public async Task ExecuteAsync_CallsToolAndReturnsContent()
    {
        CallToolDelegate callTool = (_, _) => new ValueTask<CallToolResult>(new CallToolResult
        {
            Content = [new TextContentBlock { Text = "file contents here" }]
        });

        var executor = new McpToolExecutor(callTool);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call_1",
            ToolName = "read_file",
            Arguments = """{"path": "/tmp/test.txt"}"""
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.AreEqual("call_1", response.ToolCallId);
        Assert.AreEqual("read_file", response.ToolName);
        Assert.AreEqual("file contents here", response.Content);
        Assert.IsFalse(response.IsError);
    }

    [TestMethod]
    public async Task ExecuteAsync_ReturnsIsError_WhenToolReportsError()
    {
        CallToolDelegate callTool = (_, _) => new ValueTask<CallToolResult>(new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock { Text = "something went wrong" }]
        });

        var executor = new McpToolExecutor(callTool);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call_1",
            ToolName = "fail_tool"
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsTrue(response.IsError);
        Assert.AreEqual("something went wrong", response.Content);
    }

    [TestMethod]
    public async Task ExecuteAsync_HandlesEmptyContent()
    {
        CallToolDelegate callTool = (_, _) => new ValueTask<CallToolResult>(new CallToolResult
        {
            Content = []
        });

        var executor = new McpToolExecutor(callTool);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call_1",
            ToolName = "no_output"
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.IsNull(response.Content);
    }

    [TestMethod]
    public async Task ExecuteAsync_HandlesNullArguments()
    {
        Dictionary<string, object?>? capturedArgs = null;
        CallToolDelegate callTool = (args, _) =>
        {
            capturedArgs = args?.ToDictionary(kv => kv.Key, kv => kv.Value);
            return new ValueTask<CallToolResult>(new CallToolResult
            {
                Content = [new TextContentBlock { Text = "pong" }]
            });
        };

        var executor = new McpToolExecutor(callTool);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call_1",
            ToolName = "ping",
            Arguments = null
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.AreEqual("pong", response.Content);
    }

    [TestMethod]
    public async Task ExecuteAsync_ConcatenatesMultipleTextContent()
    {
        CallToolDelegate callTool = (_, _) => new ValueTask<CallToolResult>(new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = "line 1" },
                new TextContentBlock { Text = "line 2" }
            ]
        });

        var executor = new McpToolExecutor(callTool);
        var request = new ToolInvokeRequest
        {
            ToolCallId = "call_1",
            ToolName = "multi_output"
        };

        var response = await executor.ExecuteAsync(request, CancellationToken.None);

        Assert.AreEqual("line 1\nline 2", response.Content);
    }

    [TestMethod]
    public void ParseArguments_HandlesNullInput()
    {
        var result = McpToolExecutor.ParseArguments(null);
        Assert.AreEqual(0, result.Count);
    }

    [TestMethod]
    public void ParseArguments_HandlesEmptyString()
    {
        var result = McpToolExecutor.ParseArguments("");
        Assert.AreEqual(0, result.Count);
    }

    [TestMethod]
    public void ParseArguments_ParsesJsonObject()
    {
        var result = McpToolExecutor.ParseArguments("""{"key": "value", "num": 42}""");
        Assert.AreEqual(2, result.Count);
        Assert.AreEqual("value", result["key"]);
        Assert.AreEqual(42L, result["num"]);
    }

    [TestMethod]
    public void ParseArguments_ConvertsArrayOfObjects()
    {
        var json = """
            {
                "provider": "m365",
                "emails": [
                    {"messageId": "msg-001", "folderId": "inbox"},
                    {"messageId": "msg-002", "folderId": "archive"}
                ]
            }
            """;
        var result = McpToolExecutor.ParseArguments(json);

        Assert.AreEqual("m365", result["provider"]);

        var emails = result["emails"] as List<object?>;
        Assert.IsNotNull(emails);
        Assert.AreEqual(2, emails.Count);

        var first = emails[0] as Dictionary<string, object?>;
        Assert.IsNotNull(first);
        Assert.AreEqual("msg-001", first["messageId"]);
        Assert.AreEqual("inbox", first["folderId"]);
    }

    [TestMethod]
    public void ConvertJsonElement_HandlesAllValueKinds()
    {
        var json = """{"s":"hello","n":42,"d":3.14,"t":true,"f":false,"nil":null}""";
        var result = McpToolExecutor.ParseArguments(json);

        Assert.AreEqual("hello", result["s"]);
        Assert.IsInstanceOfType<long>(result["n"]);
        Assert.AreEqual(42L, result["n"]);
        Assert.IsInstanceOfType<double>(result["d"]);
        Assert.AreEqual(3.14, result["d"]);
        Assert.AreEqual(true, result["t"]);
        Assert.AreEqual(false, result["f"]);
        Assert.IsNull(result["nil"]);
    }

    [TestMethod]
    public void ConvertJsonElement_HandlesNestedStructures()
    {
        var json = """
            {
                "items": [
                    {"id": "1", "tags": ["a", "b"]},
                    {"id": "2", "active": true}
                ],
                "count": 2
            }
            """;
        var result = McpToolExecutor.ParseArguments(json);

        Assert.AreEqual(2L, result["count"]);

        var items = result["items"] as List<object?>;
        Assert.IsNotNull(items);
        Assert.AreEqual(2, items.Count);

        var first = items[0] as Dictionary<string, object?>;
        Assert.IsNotNull(first);
        var tags = first["tags"] as List<object?>;
        Assert.IsNotNull(tags);
        CollectionAssert.AreEqual(new object[] { "a", "b" }, tags);
    }

    [TestMethod]
    public void MapContentBlocks_ReturnsNull_ForEmptyContent()
    {
        var result = new CallToolResult { Content = [] };
        Assert.IsNull(McpToolExecutor.MapContentBlocks(result));
    }

    [TestMethod]
    public void MapContentBlocks_ExtractsTextContent()
    {
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = "hello" }]
        };
        var blocks = McpToolExecutor.MapContentBlocks(result);
        Assert.IsNotNull(blocks);
        Assert.AreEqual(1, blocks.Count);
        Assert.AreEqual("text", blocks[0].Type);
        Assert.AreEqual("hello", blocks[0].Text);
        Assert.AreEqual("hello", McpToolExecutor.TextFromBlocks(blocks));
    }

    [TestMethod]
    public void MapContentBlocks_PreservesImageContent()
    {
        var imageBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var result = new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = "Here is an image:" },
                new ImageContentBlock { Data = imageBytes, MimeType = "image/png" }
            ]
        };
        var blocks = McpToolExecutor.MapContentBlocks(result);
        Assert.IsNotNull(blocks);
        Assert.AreEqual(2, blocks.Count);
        Assert.AreEqual("text", blocks[0].Type);
        Assert.AreEqual("image", blocks[1].Type);
        Assert.AreEqual(Convert.ToBase64String(imageBytes), blocks[1].Data);
        Assert.AreEqual("image/png", blocks[1].MimeType);
        // TextFromBlocks only returns text parts
        Assert.AreEqual("Here is an image:", McpToolExecutor.TextFromBlocks(blocks));
    }

    // ── Resource blocks (#617) ───────────────────────────────────────────────

    [TestMethod]
    public void MapContentBlocks_RendersAnEmbeddedTextResource_AsText()
    {
        var result = new CallToolResult
        {
            Content =
            [
                new EmbeddedResourceBlock
                {
                    Resource = new TextResourceContents { Uri = "docs://readme", MimeType = "text/markdown", Text = "# Hello" }
                }
            ]
        };

        var blocks = McpToolExecutor.MapContentBlocks(result)!;

        Assert.AreEqual("text", blocks[0].Type);
        Assert.AreEqual("docs://readme", blocks[0].Uri);
        Assert.AreEqual("[resource docs://readme (text/markdown)]\n# Hello", blocks[0].Text);
        Assert.AreEqual(blocks[0].Text, McpToolExecutor.TextFromBlocks(blocks));
    }

    [TestMethod]
    public void MapContentBlocks_DescribesAnEmbeddedBlob_WithoutBase64()
    {
        var bytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var result = new CallToolResult
        {
            Content = [new EmbeddedResourceBlock { Resource = BlobResourceContents.FromBytes(bytes, "img://logo.png", "image/png") }]
        };

        var blocks = McpToolExecutor.MapContentBlocks(result)!;

        Assert.AreEqual("text", blocks[0].Type);
        Assert.IsNull(blocks[0].Data);
        Assert.AreEqual("[binary resource img://logo.png (image/png), 8 bytes, not shown]", blocks[0].Text);
        Assert.IsFalse(blocks[0].Text!.Contains(Convert.ToBase64String(bytes)));
    }

    [TestMethod]
    public void MapContentBlocks_RendersAResourceLink_NamingTheServerToReadItFrom()
    {
        var result = new CallToolResult
        {
            Content =
            [
                new ResourceLinkBlock
                {
                    Uri = "docs://files/report.md", Name = "report.md", Title = "Q3 report",
                    MimeType = "text/markdown", Size = 2048
                }
            ]
        };

        var withServer = McpToolExecutor.MapContentBlocks(result, "docs")!;
        var withoutServer = McpToolExecutor.MapContentBlocks(result)!;

        Assert.AreEqual("text", withServer[0].Type);
        Assert.AreEqual("docs://files/report.md", withServer[0].Uri);
        Assert.AreEqual(
            "[resource link] Q3 report: docs://files/report.md (text/markdown, 2,048 bytes). " +
            "Read it with mcp_read_resource(server_name: \"docs\", uri: \"docs://files/report.md\").",
            withServer[0].Text);
        Assert.AreEqual("[resource link] Q3 report: docs://files/report.md (text/markdown, 2,048 bytes).", withoutServer[0].Text);
    }

    [TestMethod]
    public void MapContentBlocks_ResourceLinkWithoutTitleOrDetails_UsesTheName()
    {
        var result = new CallToolResult { Content = [new ResourceLinkBlock { Uri = "docs://a", Name = "a" }] };

        Assert.AreEqual("[resource link] a: docs://a.", McpToolExecutor.MapContentBlocks(result)![0].Text);
    }

    // ── structuredContent (#870) ─────────────────────────────────────────────

    private static readonly JsonElement Structured = JsonSerializer.SerializeToElement(new
    {
        count = 3,
        items = new[] { new { id = 1, title = "alpha" }, new { id = 2, title = "beta" }, new { id = 3, title = "gamma" } }
    });

    private static string StructuredText => $"{McpStructuredContent.Label}\n{JsonSerializer.Serialize(Structured)}";

    [TestMethod]
    public void MapContentBlocks_SummaryTextAndStructuredContent_AppendsTheJson()
    {
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = "3 results." }],
            StructuredContent = Structured
        };

        var blocks = McpToolExecutor.MapContentBlocks(result)!;

        Assert.AreEqual(2, blocks.Count);
        Assert.AreEqual("3 results.", blocks[0].Text);
        Assert.AreEqual("text", blocks[1].Type);
        Assert.AreEqual(StructuredText, blocks[1].Text);
        Assert.AreEqual($"3 results.\n{StructuredText}", McpToolExecutor.TextFromBlocks(blocks));
    }

    [TestMethod]
    public void MapContentBlocks_StructuredContentOnly_IsNotNull()
    {
        var result = new CallToolResult { Content = [], StructuredContent = Structured };

        var blocks = McpToolExecutor.MapContentBlocks(result);

        Assert.IsNotNull(blocks);
        Assert.AreEqual(1, blocks.Count);
        Assert.AreEqual(StructuredText, blocks[0].Text);
    }

    [TestMethod]
    public async Task ExecuteAsync_StructuredContentOnly_ReturnsTheJsonAsContent()
    {
        CallToolDelegate callTool = (_, _) => new ValueTask<CallToolResult>(
            new CallToolResult { Content = [], StructuredContent = Structured });

        var response = await new McpToolExecutor(callTool).ExecuteAsync(
            new ToolInvokeRequest { ToolCallId = "call_1", ToolName = "search" }, CancellationToken.None);

        Assert.AreEqual(StructuredText, response.Content);
    }

    // ── structuredContent on the response (#877) ─────────────────────────────

    private static Task<ToolInvokeResponse> ExecuteAsync(CallToolResult result) =>
        new McpToolExecutor((_, _) => new ValueTask<CallToolResult>(result)).ExecuteAsync(
            new ToolInvokeRequest { ToolCallId = "call_1", ToolName = "search" }, CancellationToken.None);

    [TestMethod]
    public async Task ExecuteAsync_StructuredContent_IsCarriedOnTheResponse()
    {
        var response = await ExecuteAsync(new CallToolResult
        {
            Content = [new TextContentBlock { Text = "3 results." }],
            StructuredContent = Structured
        });

        Assert.IsNotNull(response.StructuredContent);
        Assert.IsTrue(JsonElement.DeepEquals(Structured, response.StructuredContent.Value));
    }

    [TestMethod]
    public async Task ExecuteAsync_ErrorResult_CarriesItsStructuredContentToo()
    {
        var response = await ExecuteAsync(new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock { Text = "Partial failure." }],
            StructuredContent = Structured
        });

        Assert.IsTrue(response.IsError);
        Assert.IsTrue(JsonElement.DeepEquals(Structured, response.StructuredContent!.Value));
    }

    [TestMethod]
    public async Task ExecuteAsync_NoStructuredContent_LeavesItNull()
    {
        var response = await ExecuteAsync(new CallToolResult { Content = [new TextContentBlock { Text = "ok" }] });

        Assert.IsNull(response.StructuredContent);
    }

    [TestMethod]
    public async Task ExecuteAsync_JsonNullStructuredContent_LeavesItNull()
    {
        var response = await ExecuteAsync(new CallToolResult
        {
            Content = [new TextContentBlock { Text = "ok" }],
            StructuredContent = JsonSerializer.SerializeToElement<object?>(null)
        });

        Assert.IsNull(response.StructuredContent);
    }

    [TestMethod]
    public async Task ExecuteAsync_StructuredContentOverTheCap_IsNotCarried_ButStillReachesTheModel()
    {
        var huge = JsonSerializer.SerializeToElement(new
        {
            notes = new string('x', McpStructuredContent.MaxTransportBytes)
        });

        var response = await ExecuteAsync(new CallToolResult
        {
            Content = [new TextContentBlock { Text = "One long note." }],
            StructuredContent = huge
        });

        Assert.IsNull(response.StructuredContent);
        StringAssert.Contains(response.Content, McpStructuredContent.Label);
    }

    [TestMethod]
    public async Task ExecuteAsync_CapIsMeasuredAsTheBusWritesIt_NotAsTheServerSentIt()
    {
        // 200K CJK characters: about 600 KB of raw UTF-8, but 1.2 MB once escaped as \uXXXX.
        var cjk = JsonSerializer.SerializeToElement(new { notes = new string('漢', 200_000) },
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.IsTrue(Encoding.UTF8.GetByteCount(cjk.GetRawText()) < McpStructuredContent.MaxTransportBytes);

        var response = await ExecuteAsync(new CallToolResult
        {
            Content = [new TextContentBlock { Text = "Notes." }],
            StructuredContent = cjk
        });

        Assert.IsNull(response.StructuredContent);
    }

    [TestMethod]
    public void Wire_ResponseWithoutStructuredContent_HasNoStructuredContentProperty()
    {
        var response = new ToolInvokeResponse { ToolCallId = "call_1", ToolName = "search", Content = "ok" };

        var body = Encoding.UTF8.GetString(response.ToEnvelope("agent").Body.Span);

        Assert.IsFalse(body.Contains("structuredContent", StringComparison.OrdinalIgnoreCase), body);
    }

    [TestMethod]
    public async Task Wire_StructuredContent_SurvivesTheEnvelopeRoundTrip()
    {
        var response = await ExecuteAsync(new CallToolResult
        {
            Content = [new TextContentBlock { Text = "3 results." }],
            StructuredContent = Structured
        });

        var envelope = response.ToEnvelope("bridge");
        var body = Encoding.UTF8.GetString(envelope.Body.Span);
        var received = envelope.GetPayload<ToolInvokeResponse>()!;

        StringAssert.Contains(body, "\"structuredContent\":{\"count\":3");
        Assert.IsTrue(JsonElement.DeepEquals(Structured, received.StructuredContent!.Value));
    }

    [TestMethod]
    public void Wire_OlderPayloadWithoutTheProperty_DeserializesWithNull()
    {
        var envelope = new ToolInvokeResponse { ToolCallId = "c", ToolName = "t", Content = "ok" }.ToEnvelope("bridge");

        var received = envelope.GetPayload<ToolInvokeResponse>()!;

        Assert.AreEqual("ok", received.Content);
        Assert.IsNull(received.StructuredContent);
    }

    [TestMethod]
    public void MapContentBlocks_TextThatIsTheStructuredJson_IsNotDuplicated()
    {
        // The SDK default; formatting differs from the structured element but the JSON is the same.
        var indented = JsonSerializer.Serialize(Structured, new JsonSerializerOptions { WriteIndented = true });
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = $"\n{indented}\n" }],
            StructuredContent = Structured
        };

        var blocks = McpToolExecutor.MapContentBlocks(result)!;

        Assert.AreEqual(1, blocks.Count);
    }

    [TestMethod]
    public void MapContentBlocks_SummaryLineThenStructuredJson_IsNotDuplicated()
    {
        // SocialAgent 1.6.0's workaround shape: a summary line, then the JSON.
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = $"3 results.\n{JsonSerializer.Serialize(Structured)}" }],
            StructuredContent = Structured
        };

        var blocks = McpToolExecutor.MapContentBlocks(result)!;

        Assert.AreEqual(1, blocks.Count);
    }

    [TestMethod]
    public void MapContentBlocks_JsonTextThatDiffersFromStructured_AppendsTheJson()
    {
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = """{"count":2}""" }],
            StructuredContent = Structured
        };

        var blocks = McpToolExecutor.MapContentBlocks(result)!;

        Assert.AreEqual(2, blocks.Count);
        Assert.AreEqual(StructuredText, blocks[1].Text);
    }

    [TestMethod]
    public void MapContentBlocks_NullStructuredContent_AddsNothing()
    {
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = "hello" }],
            StructuredContent = JsonSerializer.SerializeToElement<object?>(null)
        };

        var blocks = McpToolExecutor.MapContentBlocks(result)!;

        Assert.AreEqual(1, blocks.Count);
    }

    private static CallToolResult TextAndStructured(string text, object structured) => new()
    {
        Content = [new TextContentBlock { Text = text }],
        StructuredContent = JsonSerializer.SerializeToElement(structured)
    };

    [TestMethod]
    public void MapContentBlocks_TextThatSaysEverythingInTheStructuredContent_AddsNothing()
    {
        // The research server's shape: prose for the model, the same facts as structured content.
        const string answer = "Rust's borrow checker enforces aliasing rules at compile time.";
        var result = new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = $"Researched as: Rust memory safety\n\n{answer}" },
                new TextContentBlock { Text = "Sources consulted:\n- The Book — https://doc.rust-lang.org/book/ch04-00.html" }
            ],
            StructuredContent = JsonSerializer.SerializeToElement(new
            {
                answer,
                interpretation = "Rust memory safety",
                interpretationChosen = true,
                sources = new[] { new { url = "https://doc.rust-lang.org/book/ch04-00.html", title = "The Book" } }
            })
        };

        Assert.AreEqual(2, McpToolExecutor.MapContentBlocks(result)!.Count);
    }

    [TestMethod]
    public void MapContentBlocks_PartlyCoveredStructuredContent_ElidesWhatTheTextAlreadyShows()
    {
        // The advisor council's shape: the synthesis is the text, the personas' views are extra.
        const string synthesis = "Ship the migration behind a flag and measure for two weeks.";
        var result = TextAndStructured(synthesis, new
        {
            synthesis,
            personas = new[] { new { id = "risk", view = "Rollback must be rehearsed before launch." } }
        });

        var structured = McpToolExecutor.MapContentBlocks(result)![1].Text!;

        StringAssert.Contains(structured, "Rollback must be rehearsed before launch.");
        StringAssert.Contains(structured, McpStructuredContent.ShownAboveMarker);
        Assert.IsFalse(structured.Contains(synthesis, StringComparison.Ordinal), structured);
    }

    [TestMethod]
    public void MapContentBlocks_NumberTheTextDoesNotMention_StillAddsTheBlock()
    {
        var result = TextAndStructured("alpha, beta", new { names = new[] { "alpha", "beta" }, total = 1234 });

        var blocks = McpToolExecutor.MapContentBlocks(result)!;

        Assert.AreEqual(2, blocks.Count);
        StringAssert.Contains(blocks[1].Text, "1234");
    }

    [TestMethod]
    public void MapContentBlocks_Base64InStructuredContent_IsNotShown()
    {
        // No capture rule ran (or the result is an error): the bytes still must not flood context.
        var base64 = Convert.ToBase64String(new byte[3000]);
        var result = TextAndStructured("Fetched logo.png", new { name = "logo.png", content = base64 });

        var structured = McpToolExecutor.MapContentBlocks(result)![1].Text!;

        Assert.IsFalse(structured.Contains(base64, StringComparison.Ordinal));
        StringAssert.Contains(structured, "4,000 characters of binary data, not shown");
        StringAssert.Contains(structured, "logo.png");
    }

    [TestMethod]
    public void MapContentBlocks_NonAsciiStructuredContent_IsNotEscaped()
    {
        var result = TextAndStructured("1 result.", new { title = "Café — résumé 東京" });

        StringAssert.Contains(McpToolExecutor.MapContentBlocks(result)![1].Text, "Café — résumé 東京");
    }

    [TestMethod]
    public void MapContentBlocks_JsonAfterAMultiLinePreamble_IsNotDuplicated()
    {
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = $"Results:\n\nPage 1 of 1\n{JsonSerializer.Serialize(Structured)}" }],
            StructuredContent = Structured
        };

        Assert.AreEqual(1, McpToolExecutor.MapContentBlocks(result)!.Count);
    }

    [TestMethod]
    public void MapContentBlocks_JsonInACodeFence_IsNotDuplicated()
    {
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = $"Here you go:\n```json\n{JsonSerializer.Serialize(Structured)}\n```" }],
            StructuredContent = Structured
        };

        Assert.AreEqual(1, McpToolExecutor.MapContentBlocks(result)!.Count);
    }

    [TestMethod]
    [DataRow("ok", "\"ok\"")]
    [DataRow("42", "42")]
    [DataRow("\"ok\"", "\"ok\"")]
    [DataRow("true", "true")]
    public void MapContentBlocks_ScalarTheTextAlreadySays_IsNotDuplicated(string text, string structuredJson)
    {
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = text }],
            StructuredContent = JsonDocument.Parse(structuredJson).RootElement.Clone()
        };

        Assert.AreEqual(1, McpToolExecutor.MapContentBlocks(result)!.Count);
    }

    [TestMethod]
    public void MapContentBlocks_StructuredContentTurnedOff_KeepsTheContentBlocksOnly()
    {
        var result = TextAndStructured("3 results.", new { ids = new[] { "p1", "p2", "p3" } });

        Assert.AreEqual(1, McpToolExecutor.MapContentBlocks(result, includeStructuredContent: false)!.Count);
        Assert.IsNull(McpToolExecutor.MapContentBlocks(
            new CallToolResult { Content = [], StructuredContent = Structured }, includeStructuredContent: false));
    }

    [TestMethod]
    public void MapContentBlocks_DeeplyNestedStructuredContent_DoesNotThrow()
    {
        var json = string.Concat(Enumerable.Repeat("{\"a\":", 100)) + "1" + new string('}', 100);
        var deep = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 200 }).RootElement.Clone();

        var blocks = McpToolExecutor.MapContentBlocks(new CallToolResult { Content = [], StructuredContent = deep });

        Assert.IsNotNull(blocks);
        StringAssert.StartsWith(blocks[0].Text, McpStructuredContent.Label);
    }
}
