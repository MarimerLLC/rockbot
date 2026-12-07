using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.Tools;
using RockBot.Wisp;

// Tests that exercise shared volume file I/O use a real temp directory,
// matching the framework pattern of direct File.* access everywhere.

namespace RockBot.Wisp.Tests;

[TestClass]
public class WispExecutorTests
{
    // ── Direct mode execution ────────────────────────────────────────────────

    [TestMethod]
    public async Task ExecuteAsync_SingleDirectStep_Success()
    {
        var (executor, registry) = CreateExecutor();

        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor("search results"));

        var definition = new WispDefinition
        {
            Description = "Simple search",
            Steps =
            [
                new WispStep
                {
                    Id = "search",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query": "test"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-test-1", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(1, result.StepResults.Count);
        Assert.AreEqual("search results", result.StepResults[0].Content);
        Assert.AreEqual("search", result.StepResults[0].StepId);
    }

    [TestMethod]
    public async Task ExecuteAsync_MultipleDirectSteps_ExecutesInOrder()
    {
        var (executor, registry) = CreateExecutor();

        var callOrder = new List<string>();

        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new TrackingToolExecutor("result-1", callOrder, "web_search"));

        registry.Register(
            new ToolRegistration { Name = "execute_python_script", Description = "Script", Source = "script" },
            new TrackingToolExecutor("result-2", callOrder, "execute_python_script"));

        var definition = new WispDefinition
        {
            Description = "Two-step pipeline",
            Steps =
            [
                new WispStep
                {
                    Id = "search",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query": "test"}""").RootElement
                },
                new WispStep
                {
                    Id = "process",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Script,
                    Params = JsonDocument.Parse("""{"script": "print('hello')"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-test-2", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(2, result.StepResults.Count);
        Assert.AreEqual(2, callOrder.Count);
        Assert.AreEqual("web_search", callOrder[0]);
        Assert.AreEqual("execute_python_script", callOrder[1]);
    }

    [TestMethod]
    public async Task ExecuteAsync_ToolNotRegistered_ReturnsStructuralError()
    {
        var (executor, _) = CreateExecutor();

        var definition = new WispDefinition
        {
            Description = "Missing tool",
            Steps =
            [
                new WispStep
                {
                    Id = "search",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query": "test"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-test-3", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(1, result.StepResults.Count);
        Assert.IsFalse(result.StepResults[0].IsSuccess);
        Assert.AreEqual(FailureCategory.Structural, result.StepResults[0].Error!.Category);
        StringAssert.Contains(result.StepResults[0].Error!.Message, "not registered");
    }

    [TestMethod]
    public async Task ExecuteAsync_McpManagementToolUnregistered_ClassifiesExternalNotStructural()
    {
        // mcp_invoke_tool is registered lazily on the first McpServersIndexed message.
        // A Direct MCP step firing before that should be treated as a transient
        // readiness race (External), not a wisp-authoring bug (Structural).
        var (executor, _) = CreateExecutor(mcpReadinessWait: TimeSpan.Zero);

        var definition = new WispDefinition
        {
            Description = "MCP before readiness",
            Steps =
            [
                new WispStep
                {
                    Id = "mcp",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Mcp,
                    Server = "calendar",
                    Tool = "list_events",
                    Params = JsonDocument.Parse("""{"timeMin":"now"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-mcp-race", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(1, result.StepResults.Count);
        Assert.AreEqual(FailureCategory.External, result.StepResults[0].Error!.Category,
            "An MCP management tool absent before the bridge index is transient, not Structural");
        StringAssert.Contains(result.StepResults[0].Error!.Message, "not registered yet");
    }

    [TestMethod]
    public async Task ExecuteAsync_DirectUploadStep_IsRecordedForTheSpawningConversation()
    {
        // #665: a direct step runs outside any agent loop; its upload still becomes an artifact of
        // the conversation whose subagent spawned the wisp.
        var registry = new FakeToolRegistry();
        registry.Register(
            new ToolRegistration { Name = "mcp_invoke_tool", Description = "MCP", Source = "mcp:management" },
            new FakeToolExecutor("uploaded"));
        var work = new SessionWorkRegistry();
        work.LinkSession("subagent-abc123", "session/s1");
        var executor = new WispExecutor(registry, new FakeWorkingMemory(), agentLoopRunner: null!,
            new WispOptions(), NullLogger<WispExecutor>.Instance, sessionWorkRegistry: work);

        var definition = new WispDefinition
        {
            Description = "Upload the deck",
            Steps =
            [
                new WispStep
                {
                    Id = "upload",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Mcp,
                    Server = "onedrive",
                    Tool = "upload_file",
                    Params = JsonDocument.Parse("""{"local_path":"drafts/deck.md","remote_path":"/Talks/deck.md"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-upload-1", parentSessionId: "subagent/abc123", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.StepResults[0].Error?.Message);
        var artifact = work.GetSnapshot("s1").Artifacts.Single();
        Assert.AreEqual("drafts/deck.md", artifact.Path);
        Assert.AreEqual("onedrive:/Talks/deck.md", artifact.RemoteTarget);
    }

    [TestMethod]
    public async Task ExecuteAsync_McpManagementToolRegistersDuringWait_StepSucceeds()
    {
        // The readiness wait should let a step that fires just before the bridge
        // index arrives proceed once mcp_invoke_tool registers, rather than failing.
        var toolExecutor = new FakeToolExecutor(content: """{"events":[]}""");
        var registry = new DelayedRegistrationToolRegistry(
            "mcp_invoke_tool", toolExecutor, nullLookupsBeforeRegistered: 1);
        var executor = CreateExecutorWith(registry, TimeSpan.FromSeconds(5));

        var definition = new WispDefinition
        {
            Description = "MCP after readiness wait",
            Steps =
            [
                new WispStep
                {
                    Id = "mcp",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Mcp,
                    Server = "calendar",
                    Tool = "list_events",
                    Params = JsonDocument.Parse("""{"timeMin":"now"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-mcp-wait", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, "Step should succeed once the tool registers during the wait");
        Assert.AreEqual(1, result.StepResults.Count);
        Assert.IsTrue(result.StepResults[0].IsSuccess);
        Assert.IsTrue(registry.LookupCount >= 2, "The executor should have polled at least twice");
    }

    [TestMethod]
    public async Task ExecuteAsync_NonMcpToolUnregistered_StaysStructuralWithoutWaiting()
    {
        // A genuinely-unknown non-MCP tool is an authoring bug. Even with the
        // readiness wait enabled it must fail Structural immediately (no polling,
        // no reclassification — the readiness path is scoped to MCP management tools).
        var (executor, _) = CreateExecutor(mcpReadinessWait: TimeSpan.FromSeconds(30));

        var definition = new WispDefinition
        {
            Description = "Unknown non-MCP tool",
            Steps =
            [
                new WispStep
                {
                    Id = "search",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query": "test"}""").RootElement
                }
            ]
        };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await executor.ExecuteAsync(definition, "wisp-nonmcp", CancellationToken.None);
        sw.Stop();

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(FailureCategory.Structural, result.StepResults[0].Error!.Category);
        Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(5),
            "A non-MCP tool must fail immediately without entering the readiness wait");
    }

    [TestMethod]
    public async Task ExecuteAsync_ToolReturnsError_AbortsAndClassifiesError()
    {
        var (executor, registry) = CreateExecutor();

        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor(error: "Service unavailable"));

        registry.Register(
            new ToolRegistration { Name = "execute_python_script", Description = "Script", Source = "script" },
            new FakeToolExecutor("should not be called"));

        var definition = new WispDefinition
        {
            Description = "Failing pipeline",
            Steps =
            [
                new WispStep
                {
                    Id = "search",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query": "test"}""").RootElement
                },
                new WispStep
                {
                    Id = "process",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Script,
                    Params = JsonDocument.Parse("""{"script": "print('hello')"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-test-4", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        // Only 1 step result — second step was not executed due to abort
        Assert.AreEqual(1, result.StepResults.Count);
        Assert.IsFalse(result.StepResults[0].IsSuccess);
        Assert.AreEqual(FailureCategory.External, result.StepResults[0].Error!.Category);
    }

    [TestMethod]
    public async Task ExecuteAsync_SoftErrorInOkResponse_TreatedAsFailure()
    {
        // Some MCP servers return 200 OK with {"error":"..."} instead of flagging an
        // MCP-transport error. The wisp runner must surface these as step failures.
        var (executor, registry) = CreateExecutor();

        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "", Source = "web" },
            new FakeToolExecutor(content: """{"error":"accountId is required"}"""));

        var definition = new WispDefinition
        {
            Description = "Soft-error",
            Steps =
            [
                new WispStep
                {
                    Id = "s",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query":"x"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-soft", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.IsNotNull(result.FailedStep?.Error);
        StringAssert.Contains(result.FailedStep!.Error!.Message, "accountId is required");
        Assert.AreEqual(FailureCategory.Structural, result.FailedStep.Error.Category,
            "'is required' classifies as Structural via ClassifyToolError");
    }

    // ── HTTP-style soft errors (issue #783) ──────────────────────────────────

    [TestMethod]
    public async Task ExecuteAsync_HttpStyleNotFoundInOkResponse_TreatedAsDataFailure()
    {
        // GitHub's REST error body, forwarded by an MCP server as a successful result.
        var (executor, registry) = CreateExecutor();

        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "", Source = "web" },
            new FakeToolExecutor(content:
                """{"message":"Not Found","documentation_url":"https://docs.github.com/rest/issues/issues#get-an-issue","status":"404"}"""));

        var definition = new WispDefinition
        {
            Description = "Http-soft-error",
            Steps =
            [
                new WispStep
                {
                    Id = "s",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query":"x"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-http-soft", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.IsNotNull(result.FailedStep?.Error);
        Assert.AreEqual("HTTP 404: Not Found", result.FailedStep!.Error!.Message);
        Assert.AreEqual(FailureCategory.Data, result.FailedStep.Error.Category);
    }

    [TestMethod]
    [DataRow("""{"message":"Not Found","status":"404"}""", "HTTP 404: Not Found", FailureCategory.Data)]
    [DataRow("""{"message":"Not Found","status":404}""", "HTTP 404: Not Found", FailureCategory.Data)]
    [DataRow("""{"message":"Gone","status":410}""", "HTTP 410: Gone", FailureCategory.Data)]
    [DataRow("""{"message":"Validation Failed","status":"422"}""", "HTTP 422: Validation Failed", FailureCategory.Structural)]
    [DataRow("""{"message":"Bad Request","status":400}""", "HTTP 400: Bad Request", FailureCategory.Structural)]
    [DataRow("""{"message":"Bad credentials","status":"401"}""", "HTTP 401: Bad credentials", FailureCategory.External)]
    [DataRow("""{"message":"API rate limit exceeded","status":"403"}""", "HTTP 403: API rate limit exceeded", FailureCategory.External)]
    [DataRow("""{"message":"Too Many Requests","status":429}""", "HTTP 429: Too Many Requests", FailureCategory.External)]
    [DataRow("""{"message":"Server Error","status":"500"}""", "HTTP 500: Server Error", FailureCategory.External)]
    [DataRow("""{"message":"Service Unavailable","status":503}""", "HTTP 503: Service Unavailable", FailureCategory.External)]
    [DataRow("""{"message":"Last","status":599}""", "HTTP 599: Last", FailureCategory.External)]
    public void TryExtractSoftError_HttpStyleErrorBody_IsASoftError(
        string content, string expectedMessage, FailureCategory expectedCategory)
    {
        var softError = WispExecutor.TryExtractSoftError(content);

        Assert.IsNotNull(softError);
        Assert.AreEqual(expectedMessage, softError.Message);
        Assert.AreEqual(expectedCategory, softError.Category);
    }

    [TestMethod]
    // A resource that merely has status/message fields is data.
    [DataRow("""{"message":"Fix the build","status":"open"}""")]
    [DataRow("""{"message":"OK","status":200}""")]
    [DataRow("""{"message":"Created","status":"201"}""")]
    [DataRow("""{"message":"Moved","status":301}""")]
    [DataRow("""{"message":"Almost","status":399}""")]
    [DataRow("""{"message":"Past the range","status":600}""")]
    // Not an integer status.
    [DataRow("""{"message":"Not Found","status":404.5}""")]
    [DataRow("""{"message":"Not Found","status":"404 Not Found"}""")]
    [DataRow("""{"message":"Not Found","status":" 404"}""")]
    [DataRow("""{"message":"Not Found","status":"-404"}""")]
    [DataRow("""{"message":"Not Found","status":true}""")]
    [DataRow("""{"message":"Not Found","status":null}""")]
    [DataRow("""{"message":"Not Found","status":{"code":404}}""")]
    // A status with no usable message.
    [DataRow("""{"status":404}""")]
    [DataRow("""{"message":"","status":404}""")]
    [DataRow("""{"message":"   ","status":404}""")]
    [DataRow("""{"message":{"text":"Not Found"},"status":404}""")]
    [DataRow("""{"message":"Not Found"}""")]
    // Only the top level counts.
    [DataRow("""{"result":{"message":"Not Found","status":404}}""")]
    [DataRow("""[{"message":"Not Found","status":404}]""")]
    // Not JSON objects at all.
    [DataRow("just plain text output")]
    [DataRow("")]
    [DataRow(null)]
    [DataRow("{ not json")]
    public void TryExtractSoftError_NotAnErrorShape_ReturnsNull(string? content)
    {
        Assert.IsNull(WispExecutor.TryExtractSoftError(content));
    }

    [TestMethod]
    public void TryExtractSoftError_StringErrorProperty_LeavesCategoryToTheCaller()
    {
        var softError = WispExecutor.TryExtractSoftError("""{"error":"accountId is required"}""");

        Assert.IsNotNull(softError);
        Assert.AreEqual("accountId is required", softError.Message);
        Assert.IsNull(softError.Category);
    }

    [TestMethod]
    public void TryExtractSoftError_StringErrorProperty_WinsOverHttpStatus()
    {
        var softError = WispExecutor.TryExtractSoftError(
            """{"error":"repository is required","message":"Bad Request","status":400}""");

        Assert.IsNotNull(softError);
        Assert.AreEqual("repository is required", softError.Message);
        Assert.IsNull(softError.Category);
    }

    [TestMethod]
    public void TryExtractSoftError_NonStringErrorProperty_StillChecksHttpStatus()
    {
        var softError = WispExecutor.TryExtractSoftError(
            """{"error":{"code":"x"},"message":"Not Found","status":404}""");

        Assert.IsNotNull(softError);
        Assert.AreEqual("HTTP 404: Not Found", softError.Message);
    }

    [TestMethod]
    public async Task ExecuteAsync_ResponseContainingErrorFieldThatIsNotTopLevel_RemainsSuccess()
    {
        // A legitimate data payload that happens to contain an `error` key nested
        // inside should NOT be misclassified as a soft error. The detector only
        // looks at the top-level `error` property being a string.
        var (executor, registry) = CreateExecutor();

        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "", Source = "web" },
            new FakeToolExecutor(content: """{"results":[{"error":"diagnostic info"}]}"""));

        var definition = new WispDefinition
        {
            Description = "Nested-error",
            Steps =
            [
                new WispStep
                {
                    Id = "s",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query":"x"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-nested", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, "Nested 'error' field should not trigger soft-error detection");
    }

    [TestMethod]
    public async Task ExecuteAsync_NonJsonResponse_NotMisclassifiedAsSoftError()
    {
        var (executor, registry) = CreateExecutor();

        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "", Source = "web" },
            new FakeToolExecutor(content: "just plain text output"));

        var definition = new WispDefinition
        {
            Description = "Plain-text",
            Steps =
            [
                new WispStep
                {
                    Id = "s",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query":"x"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-text", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
    }

    // ── On-failure branching ─────────────────────────────────────────────────

    [TestMethod]
    public async Task ExecuteAsync_OnFailure_SkipTo_SkipsIntermediateSteps()
    {
        var (executor, registry) = CreateExecutor();

        registry.Register(
            new ToolRegistration { Name = "mcp_invoke_tool", Description = "MCP", Source = "mcp" },
            new FakeToolExecutor(error: "Missing required parameter"));

        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor("fallback result"));

        var definition = new WispDefinition
        {
            Description = "With skip_to",
            Steps =
            [
                new WispStep
                {
                    Id = "risky",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Mcp,
                    Server = "test-server",
                    Tool = "test_tool",
                    OnFailure = new OnFailureAction { Action = "skip_to", SkipTo = "fallback" }
                },
                new WispStep
                {
                    Id = "skipped",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query": "should be skipped"}""").RootElement
                },
                new WispStep
                {
                    Id = "fallback",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query": "fallback"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-test-5", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(3, result.StepResults.Count);

        // First step failed but had on_failure
        Assert.IsFalse(result.StepResults[0].IsSuccess);
        Assert.AreEqual("risky", result.StepResults[0].StepId);

        // Second step was skipped
        Assert.IsTrue(result.StepResults[1].WasSkipped);
        Assert.AreEqual("skipped", result.StepResults[1].StepId);

        // Third step executed as fallback
        Assert.IsTrue(result.StepResults[2].IsSuccess);
        Assert.AreEqual("fallback", result.StepResults[2].StepId);
        Assert.AreEqual("fallback result", result.StepResults[2].Content);
    }

    [TestMethod]
    public async Task ExecuteAsync_OnFailure_Abort_StopsExecution()
    {
        var (executor, registry) = CreateExecutor();

        registry.Register(
            new ToolRegistration { Name = "mcp_invoke_tool", Description = "MCP", Source = "mcp" },
            new FakeToolExecutor(error: "Something broke"));

        var definition = new WispDefinition
        {
            Description = "With abort",
            Steps =
            [
                new WispStep
                {
                    Id = "risky",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Mcp,
                    Server = "test",
                    Tool = "test_tool",
                    OnFailure = new OnFailureAction { Action = "abort" }
                },
                new WispStep
                {
                    Id = "never",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query": "never runs"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-test-6", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(1, result.StepResults.Count);
    }

    // ── MCP gateway integration ──────────────────────────────────────────────

    [TestMethod]
    public async Task ExecuteAsync_McpStep_PassesServerAndToolCorrectly()
    {
        var (executor, registry) = CreateExecutor();

        var capturedRequest = (ToolInvokeRequest?)null;
        registry.Register(
            new ToolRegistration { Name = "mcp_invoke_tool", Description = "MCP", Source = "mcp" },
            new CapturingToolExecutor(r => capturedRequest = r, "ok"));

        var definition = new WispDefinition
        {
            Description = "MCP test",
            Steps =
            [
                new WispStep
                {
                    Id = "call_mcp",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Mcp,
                    Server = "onedrive",
                    Tool = "download_file",
                    Params = JsonDocument.Parse("""{"path": "/reports/Q1.xlsx"}""").RootElement
                }
            ]
        };

        await executor.ExecuteAsync(definition, "wisp-test-7", CancellationToken.None);

        Assert.IsNotNull(capturedRequest);
        Assert.AreEqual("mcp_invoke_tool", capturedRequest!.ToolName);

        var args = JsonDocument.Parse(capturedRequest.Arguments!).RootElement;
        Assert.AreEqual("onedrive", args.GetProperty("server_name").GetString());
        Assert.AreEqual("download_file", args.GetProperty("tool_name").GetString());
    }

    // ── Cancellation ─────────────────────────────────────────────────────────

    [TestMethod]
    public async Task ExecuteAsync_Cancelled_ReturnsExternalError()
    {
        var (executor, registry) = CreateExecutor();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor("results"));

        var definition = new WispDefinition
        {
            Description = "Cancelled",
            Steps =
            [
                new WispStep
                {
                    Id = "search",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query": "test"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-test-8", cts.Token);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(FailureCategory.External, result.StepResults[0].Error!.Category);
    }

    // ── Gateway validation ───────────────────────────────────────────────────

    [TestMethod]
    public async Task ExecuteAsync_DirectStep_NoGateway_ReturnsStructuralError()
    {
        var (executor, _) = CreateExecutor();

        var definition = new WispDefinition
        {
            Description = "No gateway",
            Steps =
            [
                new WispStep
                {
                    Id = "bad",
                    Mode = StepMode.Direct
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-test-9", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(FailureCategory.Structural, result.StepResults[0].Error!.Category);
    }

    // ── Working memory output ────────────────────────────────────────────────

    [TestMethod]
    public async Task ExecuteAsync_OutputTo_WritesToSharedVolume()
    {
        var tempDir = CreateTempSharedVolume();
        try
        {
            var memory = new FakeWorkingMemory();
            var (executor, registry) = CreateExecutor(memory, tempDir);

            registry.Register(
                new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
                new FakeToolExecutor("important data"));

            var definition = new WispDefinition
            {
                Description = "With output_to",
                Steps =
                [
                    new WispStep
                    {
                        Id = "search",
                        Mode = StepMode.Direct,
                        Gateway = GatewayType.Web,
                        Tool = "web_search",
                        Params = JsonDocument.Parse("""{"query": "test"}""").RootElement,
                        OutputTo = "wisp-test/results.json"
                    }
                ]
            };

            var result = await executor.ExecuteAsync(definition, "wisp-out-1", CancellationToken.None);

            Assert.IsTrue(result.IsSuccess);
            // Verify file written to disk
            var filePath = Path.Combine(tempDir, "wisp-test", "results.json");
            Assert.IsTrue(File.Exists(filePath));
            Assert.AreEqual("important data", await File.ReadAllTextAsync(filePath));
            // Working memory entries still present but with short TTL (not immediately deleted)
            Assert.IsTrue(memory.Store.Count > 0, "Entries should persist with short TTL on success");
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    // ── Execution result metadata ────────────────────────────────────────────

    [TestMethod]
    public async Task ExecuteAsync_RecordsDuration()
    {
        var (executor, registry) = CreateExecutor();

        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor("results"));

        var definition = new WispDefinition
        {
            Description = "Duration test",
            Steps =
            [
                new WispStep
                {
                    Id = "search",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query": "test"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-dur-1", CancellationToken.None);

        Assert.IsTrue(result.Duration > TimeSpan.Zero);
        Assert.IsTrue(result.StepResults[0].Duration >= TimeSpan.Zero);
        Assert.AreEqual("wisp-dur-1", result.WispId);
        Assert.AreSame(definition, result.Definition);
    }

    [TestMethod]
    public async Task ExecuteAsync_FailedStep_AvailableViaFailedStepProperty()
    {
        var (executor, registry) = CreateExecutor();

        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor(error: "boom"));

        var definition = new WispDefinition
        {
            Description = "Failed step property test",
            Steps =
            [
                new WispStep
                {
                    Id = "failing",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query": "test"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-fail-1", CancellationToken.None);

        Assert.IsNotNull(result.FailedStep);
        Assert.AreEqual("failing", result.FailedStep!.StepId);
    }

    // ── Phase 2: Shared volume data flow ────────────────────────────────────

    [TestMethod]
    public async Task ExecuteAsync_OutputTo_NoSharedVolumePath_StillSucceeds()
    {
        var memory = new FakeWorkingMemory();
        var (executor, registry) = CreateExecutor(memory, sharedVolumePath: null);

        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor("data"));

        var definition = new WispDefinition
        {
            Description = "No shared volume",
            Steps =
            [
                new WispStep
                {
                    Id = "search",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query": "test"}""").RootElement,
                    OutputTo = "output.json"
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-no-vol", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual("data", result.StepResults[0].Content);
    }

    [TestMethod]
    public async Task ExecuteAsync_InputFrom_ReadsFromSharedVolume()
    {
        var tempDir = CreateTempSharedVolume();
        try
        {
            // Pre-populate a file on the shared volume
            var inputDir = Path.Combine(tempDir, "data");
            Directory.CreateDirectory(inputDir);
            await File.WriteAllTextAsync(Path.Combine(inputDir, "input.json"), """{"revenue": 1000}""");

            var memory = new FakeWorkingMemory();
            var (executor, registry) = CreateExecutor(memory, tempDir);

            registry.Register(
                new ToolRegistration { Name = "execute_python_script", Description = "Script", Source = "script" },
                new FakeToolExecutor("processed"));

            var definition = new WispDefinition
            {
                Description = "Input from shared volume",
                Steps =
                [
                    new WispStep
                    {
                        Id = "process",
                        Mode = StepMode.Direct,
                        Gateway = GatewayType.Script,
                        Params = JsonDocument.Parse("""{"script": "print('hello')"}""").RootElement,
                        InputFrom = "data/input.json"
                    }
                ]
            };

            var result = await executor.ExecuteAsync(definition, "wisp-input-1", CancellationToken.None);

            // Direct steps with input_from just resolve templates — file reading
            // is primarily for llm steps. Direct step should still execute successfully.
            Assert.IsTrue(result.IsSuccess);
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [TestMethod]
    public async Task ExecuteAsync_InputFrom_PriorStepOutputTo_UsesInMemoryContent()
    {
        var tempDir = CreateTempSharedVolume();
        try
        {
            var memory = new FakeWorkingMemory();
            var (executor, registry) = CreateExecutor(memory, tempDir);

            registry.Register(
                new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
                new FakeToolExecutor("search results data"));

            registry.Register(
                new ToolRegistration { Name = "execute_python_script", Description = "Script", Source = "script" },
                new FakeToolExecutor("processed"));

            var definition = new WispDefinition
            {
                Description = "Cross-step data flow via output_to/input_from",
                Steps =
                [
                    new WispStep
                    {
                        Id = "search",
                        Mode = StepMode.Direct,
                        Gateway = GatewayType.Web,
                        Tool = "web_search",
                        Params = JsonDocument.Parse("""{"query": "test"}""").RootElement,
                        OutputTo = "wisp-data/search.json"
                    },
                    new WispStep
                    {
                        Id = "process",
                        Mode = StepMode.Direct,
                        Gateway = GatewayType.Script,
                        Params = JsonDocument.Parse("""{"script": "print('hello')"}""").RootElement,
                        InputFrom = "wisp-data/search.json"
                    }
                ]
            };

            var result = await executor.ExecuteAsync(definition, "wisp-flow-1", CancellationToken.None);

            Assert.IsTrue(result.IsSuccess);
            Assert.AreEqual(2, result.StepResults.Count);
            // Shared volume received the write from step 1
            var filePath = Path.Combine(tempDir, "wisp-data", "search.json");
            Assert.IsTrue(File.Exists(filePath));
            Assert.AreEqual("search results data", await File.ReadAllTextAsync(filePath));
        }
        finally
        {
            CleanupTempDir(tempDir);
        }
    }

    [TestMethod]
    public async Task ExecuteAsync_WorkingMemory_CleanedUpOnSuccess()
    {
        var memory = new FakeWorkingMemory();
        var (executor, registry) = CreateExecutor(memory);

        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor("results"));

        var definition = new WispDefinition
        {
            Description = "Cleanup test",
            Steps =
            [
                new WispStep
                {
                    Id = "search",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query": "test"}""").RootElement,
                    OutputTo = "out.json"
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-cleanup", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess);
        // Working memory entries should still exist (with short TTL) so calling agent can inspect
        var wispKeys = memory.Store.Keys.Where(k => k.StartsWith("wisp/")).ToList();
        Assert.IsTrue(wispKeys.Count > 0, "Wisp working memory should persist with short TTL on success");
    }

    [TestMethod]
    public async Task ExecuteAsync_WorkingMemory_KeptOnFailure()
    {
        var memory = new FakeWorkingMemory();
        var (executor, registry) = CreateExecutor(memory);

        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor("search data"));

        registry.Register(
            new ToolRegistration { Name = "execute_python_script", Description = "Script", Source = "script" },
            new FakeToolExecutor(error: "script failed"));

        var definition = new WispDefinition
        {
            Description = "Failure preserves memory",
            Steps =
            [
                new WispStep
                {
                    Id = "search",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query": "test"}""").RootElement,
                    OutputTo = "data/search.json"
                },
                new WispStep
                {
                    Id = "process",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Script,
                    Params = JsonDocument.Parse("""{"script": "print('fail')"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-keep", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        // Working memory should be preserved for debugging
        var wispKeys = memory.Store.Keys.Where(k => k.StartsWith("wisp/")).ToList();
        Assert.IsTrue(wispKeys.Count > 0, "Wisp working memory should be kept on failure for debugging");
    }

    // ── A2A step guardrails ──────────────────────────────────────────────────

    [TestMethod]
    public async Task ExecuteAsync_TwoSequentialA2ASteps_RunInlineAndEachReturnsItsAnswer()
    {
        // #912: an A2A step returned once dispatched, so the second was refused while the first
        // was pending and the abort cancelled the first. A wisp now runs agent calls inline:
        // invoke_agent waits for the answer and returns it, as this fake does.
        var (executor, registry) = CreateExecutor();
        var inlineFlags = new List<bool>();
        registry.Register(
            new ToolRegistration { Name = "invoke_agent", Description = "A2A", Source = "a2a" },
            new DelegateToolExecutor(request =>
            {
                inlineFlags.Add(A2AInlineResultContext.IsActive);
                var provider = JsonDocument.Parse(request.Arguments!).RootElement
                    .GetProperty("metadata").GetProperty("providerId").GetString();
                return Task.FromResult(new ToolInvokeResponse
                {
                    ToolCallId = request.ToolCallId, ToolName = "invoke_agent",
                    Content = $"mentions from {provider}"
                });
            }));

        WispStep Mentions(string provider) => new()
        {
            Id = provider,
            Mode = StepMode.Direct,
            Gateway = GatewayType.A2A,
            Agent = "SocialAgent",
            Skill = "recent-mentions",
            Message = "recent mentions",
            Metadata = JsonDocument.Parse($$"""{"providerId":"{{provider}}"}""").RootElement
        };

        var result = await executor.ExecuteAsync(
            new WispDefinition { Description = "Both providers", Steps = [Mentions("mastodon"), Mentions("bluesky")] },
            "wisp-a2a-seq", "session/parent", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        CollectionAssert.AreEqual(new[] { true, true }, inlineFlags, "each agent call runs inline");
        Assert.AreEqual("mentions from mastodon", result.StepResults[0].Content);
        Assert.AreEqual("mentions from bluesky", result.StepResults[1].Content);
        Assert.AreEqual(0, result.StepsNotRun.Count);
        Assert.IsFalse(A2AInlineResultContext.IsActive, "the flag ends with the wisp");
    }

    [TestMethod]
    public async Task ExecuteAsync_WispAborts_ListsTheStepsItNeverReached()
    {
        var (executor, registry) = CreateExecutor();
        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor(error: "boom"));

        WispStep Search(string id) => new()
        {
            Id = id, Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_search",
            Params = JsonDocument.Parse("""{"query":"x"}""").RootElement
        };

        var result = await executor.ExecuteAsync(
            new WispDefinition { Description = "d", Steps = [Search("first"), Search("second"), Search("third")] },
            "wisp-not-run", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("first", result.FailedStep!.StepId);
        CollectionAssert.AreEqual(new[] { "second", "third" }, result.StepsNotRun.ToArray());
    }

    [TestMethod]
    public async Task ExecuteAsync_A2AStepWithOutputTo_IsAllowed_NowThatTheStepReturnsTheAnswer()
    {
        // output_to on an A2A step was refused while the step returned a dispatch
        // acknowledgement: the file would have held that, not the agent's answer.
        var (executor, registry) = CreateExecutor();

        var invoked = false;
        registry.Register(
            new ToolRegistration { Name = "invoke_agent", Description = "A2A", Source = "a2a" },
            new CapturingToolExecutor(_ => invoked = true, "the agent's answer"));

        var definition = new WispDefinition
        {
            Description = "A2A + output_to",
            Steps =
            [
                new WispStep
                {
                    Id = "call",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.A2A,
                    Agent = "foragent",
                    Skill = "research",
                    Message = "find something",
                    OutputTo = "foragent_result.json"
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-a2a-output-to", CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.FailedStep?.Error?.Message);
        Assert.IsTrue(invoked);
        Assert.AreEqual("the agent's answer", result.StepResults[0].Content);
    }

    [TestMethod]
    [DataRow(null, DisplayName = "no parent session")]
    [DataRow("session/parent", DisplayName = "spawned from a session")]
    public async Task ExecuteAsync_WispAborts_CancelsTheA2ATasksThisWispDispatched(string? parentSessionId)
    {
        var (_, registry) = CreateExecutor();
        var canceller = new RecordingA2ACanceller();
        var executor = CreateExecutorWithCanceller(registry, canceller);

        // As InvokeAgentExecutor does: the task is tracked under the request's session (the
        // parent's, when there is one) and recorded in the current dispatch scope.
        string? trackedUnder = null;
        registry.Register(
            new ToolRegistration { Name = "invoke_agent", Description = "A2A", Source = "a2a" },
            new DelegateToolExecutor(request =>
            {
                trackedUnder = request.SessionId;
                A2ADispatchScope.Record("abc123");
                return Task.FromResult(new ToolInvokeResponse
                {
                    ToolCallId = "c", ToolName = "invoke_agent",
                    Content = "Task dispatched to agent 'foragent' with task_id: abc123."
                });
            }));
        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor(error: "boom"));

        // A task the parent dispatched itself, outside the wisp: it must not be recorded.
        using (A2ADispatchScope.Begin())
            A2ADispatchScope.Record("parent-task");

        var definition = new WispDefinition
        {
            Description = "A2A dispatch then failing step",
            Steps =
            [
                new WispStep
                {
                    Id = "dispatch",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.A2A,
                    Agent = "foragent",
                    Skill = "research",
                    Message = "find something"
                },
                new WispStep
                {
                    Id = "boom",
                    Mode = StepMode.Direct,
                    Gateway = GatewayType.Web,
                    Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query":"x"}""").RootElement
                }
            ]
        };

        var result = await executor.ExecuteAsync(definition, "wisp-cancel-1", parentSessionId, CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(parentSessionId ?? "wisp-cancel-1", trackedUnder);
        Assert.AreEqual(0, canceller.Calls.Count, "never by session: the parent's session holds other tasks");
        Assert.AreEqual(1, canceller.TaskCalls.Count,
            "The wisp abort should trigger exactly one cancellation pass");
        CollectionAssert.AreEqual(new[] { "abc123" }, canceller.TaskCalls[0].TaskIds.ToArray());
        Assert.AreEqual(1, result.CancelledAgentTasks, "the result says a call was cancelled, not only the log");
    }

    [TestMethod]
    public async Task ExecuteAsync_WispAbortsWithoutDispatchingA2A_CancelsNothing()
    {
        var (_, registry) = CreateExecutor();
        var canceller = new RecordingA2ACanceller();
        var executor = CreateExecutorWithCanceller(registry, canceller);
        registry.Register(
            new ToolRegistration { Name = "web_search", Description = "Search", Source = "web" },
            new FakeToolExecutor(error: "boom"));

        var result = await executor.ExecuteAsync(new WispDefinition
        {
            Description = "d",
            Steps =
            [
                new WispStep
                {
                    Id = "boom", Mode = StepMode.Direct, Gateway = GatewayType.Web, Tool = "web_search",
                    Params = JsonDocument.Parse("""{"query":"x"}""").RootElement
                }
            ]
        }, "wisp-cancel-2", "session/parent", CancellationToken.None);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(0, canceller.Calls.Count + canceller.TaskCalls.Count);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static (WispExecutor Executor, FakeToolRegistry Registry) CreateExecutor(
        FakeWorkingMemory? memory = null,
        string? sharedVolumePath = null,
        TimeSpan? mcpReadinessWait = null)
    {
        var registry = new FakeToolRegistry();
        memory ??= new FakeWorkingMemory();
        var options = new WispOptions { SharedVolumePath = sharedVolumePath };
        if (mcpReadinessWait is { } wait)
            options.McpReadinessWait = wait;
        var logger = NullLogger<WispExecutor>.Instance;

        // WispExecutor needs AgentLoopRunner for LLM steps, but direct-mode tests
        // don't exercise that path. Pass null and rely on the test not calling LLM steps.
        var executor = new WispExecutor(registry, memory, agentLoopRunner: null!, options, logger);
        return (executor, registry);
    }

    /// <summary>
    /// Builds an executor backed by an arbitrary <see cref="IToolRegistry"/> (e.g.
    /// the delayed-registration double) with a specific MCP readiness wait.
    /// </summary>
    private static WispExecutor CreateExecutorWith(
        IToolRegistry registry, TimeSpan mcpReadinessWait)
    {
        var options = new WispOptions { McpReadinessWait = mcpReadinessWait };
        return new WispExecutor(
            registry, new FakeWorkingMemory(), agentLoopRunner: null!, options,
            NullLogger<WispExecutor>.Instance);
    }

    private static WispExecutor CreateExecutorWithCanceller(
        FakeToolRegistry registry, ISessionA2ACanceller canceller)
    {
        var memory = new FakeWorkingMemory();
        var options = new WispOptions();
        var logger = NullLogger<WispExecutor>.Instance;
        return new WispExecutor(
            registry, memory, agentLoopRunner: null!, options, logger,
            llmClient: null, a2aCanceller: canceller);
    }

    private static string CreateTempSharedVolume()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rockbot-wisp-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupTempDir(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { /* best-effort */ }
    }
}

// ── Test doubles ─────────────────────────────────────────────────────────────

internal sealed class RecordingA2ACanceller : ISessionA2ACanceller
{
    public List<(string SessionId, string Reason)> Calls { get; } = [];
    public List<(IReadOnlyList<string> TaskIds, string Reason)> TaskCalls { get; } = [];

    public Task<int> CancelForSessionAsync(string sessionId, string reason, CancellationToken ct)
    {
        Calls.Add((sessionId, reason));
        return Task.FromResult(1);
    }

    public Task<int> CancelTasksAsync(IReadOnlyCollection<string> taskIds, string reason, CancellationToken ct)
    {
        TaskCalls.Add((taskIds.ToList(), reason));
        return Task.FromResult(taskIds.Count);
    }
}

internal sealed class FakeToolExecutor(string? content = null, string? error = null) : IToolExecutor
{
    public Task<ToolInvokeResponse> ExecuteAsync(ToolInvokeRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (error is not null)
        {
            return Task.FromResult(new ToolInvokeResponse
            {
                ToolCallId = request.ToolCallId,
                ToolName = request.ToolName,
                Content = error,
                IsError = true
            });
        }

        return Task.FromResult(new ToolInvokeResponse
        {
            ToolCallId = request.ToolCallId,
            ToolName = request.ToolName,
            Content = content
        });
    }
}

internal sealed class TrackingToolExecutor(string content, List<string> callOrder, string trackingName) : IToolExecutor
{
    public Task<ToolInvokeResponse> ExecuteAsync(ToolInvokeRequest request, CancellationToken ct)
    {
        callOrder.Add(trackingName);
        return Task.FromResult(new ToolInvokeResponse
        {
            ToolCallId = request.ToolCallId,
            ToolName = request.ToolName,
            Content = content
        });
    }
}

internal sealed class CapturingToolExecutor(Action<ToolInvokeRequest> capture, string content) : IToolExecutor
{
    public Task<ToolInvokeResponse> ExecuteAsync(ToolInvokeRequest request, CancellationToken ct)
    {
        capture(request);
        return Task.FromResult(new ToolInvokeResponse
        {
            ToolCallId = request.ToolCallId,
            ToolName = request.ToolName,
            Content = content
        });
    }
}

internal sealed class FakeToolRegistry : IToolRegistry
{
    private readonly Dictionary<string, (ToolRegistration Registration, IToolExecutor Executor)> _tools = new();

    public IReadOnlyList<ToolRegistration> GetTools() =>
        _tools.Values.Select(t => t.Registration).ToList();

    public IToolExecutor? GetExecutor(string toolName) =>
        _tools.TryGetValue(toolName, out var entry) ? entry.Executor : null;

    public void Register(ToolRegistration registration, IToolExecutor executor) =>
        _tools[registration.Name] = (registration, executor);

    public bool Unregister(string toolName) =>
        _tools.Remove(toolName);
}

/// <summary>
/// Registry double that simulates the MCP management-tool registration race:
/// <see cref="GetExecutor"/> returns null for the first
/// <see cref="_nullLookupsBeforeRegistered"/> lookups of the target tool, then the
/// real executor — mimicking the first McpServersIndexed message arriving shortly
/// after a wisp step begins. Count-based and deterministic (no wall-clock sleeps).
/// </summary>
internal sealed class DelayedRegistrationToolRegistry(
    string toolName, IToolExecutor executor, int nullLookupsBeforeRegistered) : IToolRegistry
{
    private int _lookups;

    public int LookupCount => _lookups;

    public IReadOnlyList<ToolRegistration> GetTools() => [];

    public IToolExecutor? GetExecutor(string name)
    {
        if (!string.Equals(name, toolName, StringComparison.Ordinal))
            return null;
        return _lookups++ < nullLookupsBeforeRegistered ? null : executor;
    }

    public void Register(ToolRegistration registration, IToolExecutor toolExecutor) =>
        throw new NotSupportedException();

    public bool Unregister(string name) => throw new NotSupportedException();
}

internal sealed class FakeWorkingMemory : IWorkingMemory
{
    public Dictionary<string, string> Store { get; } = new();

    public Task SetAsync(string key, string value, TimeSpan? ttl = null,
        string? category = null, IReadOnlyList<string>? tags = null)
    {
        Store[key] = value;
        return Task.CompletedTask;
    }

    public Task<string?> GetAsync(string key) =>
        Task.FromResult(Store.TryGetValue(key, out var v) ? v : null);

    public Task<IReadOnlyList<WorkingMemoryEntry>> ListAsync(string? prefix = null) =>
        Task.FromResult<IReadOnlyList<WorkingMemoryEntry>>([]);

    public Task DeleteAsync(string key)
    {
        Store.Remove(key);
        return Task.CompletedTask;
    }

    public Task ClearAsync(string? prefix = null)
    {
        if (prefix is null)
        {
            Store.Clear();
        }
        else
        {
            var keysToRemove = Store.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var key in keysToRemove)
                Store.Remove(key);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<WorkingMemoryEntry>> SearchAsync(MemorySearchCriteria criteria, string? prefix = null) =>
        Task.FromResult<IReadOnlyList<WorkingMemoryEntry>>([]);
}

