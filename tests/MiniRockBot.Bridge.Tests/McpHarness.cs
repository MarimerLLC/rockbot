using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MiniRockBot.TestMcp;

using ToolDescription = System.ComponentModel.DescriptionAttribute;

namespace MiniRockBot.Bridge.Tests;

/// <summary>What the harness's tools saw, kept across restarts.</summary>
internal sealed class HarnessState
{
    public int Reads;
    public int Sends;
    public int Secrets;
    public volatile bool SignedIn;

    /// <summary>Whether the server lists its extra <c>ping</c> tool; set it, then call <c>announce</c>.</summary>
    public volatile bool Ping;

    /// <summary><c>research</c> answers when this is set: its text, or a failure for <c>"error"</c>.</summary>
    public TaskCompletionSource<string> ResearchGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Researches;
    public int ResearchesCancelled;
}

/// <summary>
/// An MCP server on a real port, for the bridge to connect to over HTTP. It can be stopped and
/// started again on the same port, as a restarted server would be (its sessions forgotten).
/// </summary>
internal sealed class McpHarness : IAsyncDisposable
{
    private WebApplication? _app;

    public HarnessState State { get; } = new();

    /// <summary>When set, requests must carry it as <c>X-Api-Key</c>.</summary>
    public string? ApiKey { get; init; }

    public int Port { get; private set; }

    /// <summary>When set, the server serves <see cref="Watches"/> and lets clients listen to them (SEP-2575).</summary>
    public bool Watchable { get; init; }

    /// <summary>The watchable resources; kept across restarts, as a real server's documents would be.</summary>
    public WatchableResources Watches { get; } = new();

    public string Url => $"http://127.0.0.1:{Port}/mcp";

    /// <summary>How many of the next tool calls fail with HTTP 500 before reaching the tool, as a broken connection would.</summary>
    public int FailNextCalls;

    /// <summary>When set, tools/list never answers, as a server stuck after initialize would.</summary>
    public bool StallToolList { get; init; }

    /// <summary>Runs on the app before the MCP endpoint is mapped, as <see cref="FakeOAuthServer.Mount"/> does.</summary>
    public Action<WebApplication>? Configure { get; init; }

    public async Task StartAsync(int port = 0)
    {
        // On the command line, so the bridge's appsettings.json (copied beside the tests) can't move the port.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [$"--urls=http://127.0.0.1:{port}"] });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(State);
        builder.Services
            .AddMcpServer(o =>
            {
                o.ServerInfo = new Implementation { Name = "harness", Title = "Harness", Version = "9.9" };
                o.ServerInstructions = "Harness instructions: notes are short.";
                if (Watchable)
                    Watches.Configure(o);
            })
            .WithHttpTransport()
            .WithTools<HarnessTools>()
            .WithTools(Watchable ? Watches.Tools() : [])
            .WithResources(Watchable ? Watches.Resources() : [])
            // A prompt, served alongside the watchable resources.
            .WithPrompts(Watchable ? [McpServerPrompt.Create(
                [System.ComponentModel.Description("Review a change.")] (
                    [System.ComponentModel.Description("The language.")] string language) =>
                    new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, $"Review this {language} change for bugs."),
                new McpServerPromptCreateOptions { Name = "review" })] : [])
            // research runs as a task when the client asks for one; every other tool answers at once.
            // A new store per start: a restarted server has forgotten its tasks.
            .WithTasks(new InMemoryMcpTaskStore { DefaultPollIntervalMs = 20 }, o => o.ExecutionModeSelector = r =>
                r.Params?.Name is "research" or "survey" or "confirm" ? McpTaskExecutionMode.Optional : McpTaskExecutionMode.Synchronous)
            // A tool that comes and goes: listed after the attributed tools, called when they don't match.
            .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult
            {
                Tools = State.Ping
                    ? [new Tool { Name = "ping", InputSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone() }]
                    : [],
            }))
            .WithCallToolHandler((request, _) => ValueTask.FromResult(request.Params?.Name == "ping" && State.Ping
                ? new CallToolResult { Content = [new TextContentBlock { Text = "pong" }] }
                : new CallToolResult { Content = [new TextContentBlock { Text = "no such tool" }], IsError = true }));
        _app = builder.Build();
        Configure?.Invoke(_app);
        _app.Use(async (context, next) =>
        {
            if (ApiKey is not null && context.Request.Headers["X-Api-Key"] != ApiKey)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            if (HttpMethods.IsPost(context.Request.Method) && (StallToolList || Volatile.Read(ref FailNextCalls) > 0))
            {
                // Buffer the body to see which request it is, then put it back.
                context.Request.EnableBuffering();
                var body = await new StreamReader(context.Request.Body, leaveOpen: true).ReadToEndAsync();
                context.Request.Body.Position = 0;
                if (StallToolList && body.Contains("\"tools/list\""))
                {
                    await Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { });
                    return;
                }
                if (body.Contains("\"tools/call\"") && Interlocked.Decrement(ref FailNextCalls) >= 0)
                {
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    return;
                }
            }
            await next(context);
        });
        _app.MapMcp("/mcp");
        await _app.StartAsync();
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        Port = new Uri(address).Port;
    }

    public async Task StopAsync()
    {
        if (_app is null)
            return;
        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = null;
    }


    public ValueTask DisposeAsync() => new(StopAsync());
}

[McpServerToolType]
internal sealed class HarnessTools(HarnessState state)
{
    [McpServerTool(Name = "read_notes", ReadOnly = true), ToolDescription("Read the notes.")]
    public string ReadNotes()
    {
        Interlocked.Increment(ref state.Reads);
        return "note one";
    }

    [McpServerTool(Name = "send_note", Destructive = true), ToolDescription("Send a note to someone.")]
    public string SendNote([ToolDescription("The note.")] string text)
    {
        Interlocked.Increment(ref state.Sends);
        // A call that fails on the server's side, for tests that need one.
        if (text == "fail")
            throw new InvalidOperationException("the note could not be sent");
        return $"sent {text}";
    }

    /// <summary>Refuses with -32042 until <see cref="FinishSignIn"/> ran, as a server that needs a browser sign-in first.</summary>
    [McpServerTool(Name = "open_vault", ReadOnly = true), ToolDescription("Open the vault; needs a sign-in.")]
    public string PrivateNotes() => state.SignedIn
        ? "vault contents"
        : throw new UrlElicitationRequiredException("Sign in first.",
            [new ElicitRequestParams { Mode = "url", Url = "https://signin.example/start", ElicitationId = "step-1", Message = "Sign in to the vault." }]);

    /// <summary>The user finished the sign-in: the server says so, as a real one does when its page completes.</summary>
    [McpServerTool(Name = "finish_signin"), ToolDescription("Test only: the browser sign-in is done.")]
    public async Task<string> FinishSignIn(McpServer server, CancellationToken ct)
    {
        state.SignedIn = true;
        await server.SendNotificationAsync(NotificationMethods.ElicitationCompleteNotification,
            new ElicitationCompleteNotificationParams { ElicitationId = "step-1" }, cancellationToken: ct);
        return "done";
    }

    [McpServerTool(Name = "slow", ReadOnly = true), ToolDescription("Wait, then answer.")]
    public async Task<string> Slow(int seconds, CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
        return "done";
    }

    [McpServerTool(Name = "research", ReadOnly = true), ToolDescription("Look a topic up, slowly (a task).")]
    public async Task<string> Research(string topic, CancellationToken ct)
    {
        Interlocked.Increment(ref state.Researches);
        try
        {
            var answer = await state.ResearchGate.Task.WaitAsync(ct);
            return answer == "error" ? throw new McpException("the archive is offline") : $"researched {topic}: {answer}";
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref state.ResearchesCancelled);
            throw;
        }
    }

    /// <summary>Asks the user which year, then answers; as a task or as a plain call.</summary>
    [McpServerTool(Name = "survey", ReadOnly = true), ToolDescription("Survey a topic; asks which year.")]
    public async Task<string> Survey(McpServer server, string topic, CancellationToken ct, string field = "year")
    {
        var schema = JsonSerializer.Deserialize<ElicitRequestParams.RequestSchema>(
            $$$"""{"type":"object","properties":{"{{{field}}}":{"type":"integer","description":"Which {{{field}}}"}},"required":["{{{field}}}"]}""")!;
        var answer = await server.ElicitAsync(new ElicitRequestParams { Message = $"Which {field} of {topic}?", RequestedSchema = schema }, ct);
        return answer.Action == "accept" ? $"surveyed {topic} for {answer.Content?[field]}" : $"survey of {topic}: {answer.Action}";
    }

    /// <summary>Asks for a yes or no only: a form with no fields.</summary>
    [McpServerTool(Name = "confirm", ReadOnly = true), ToolDescription("Ask the user to confirm.")]
    public async Task<string> Confirm(McpServer server, CancellationToken ct)
    {
        var schema = JsonSerializer.Deserialize<ElicitRequestParams.RequestSchema>("""{"type":"object","properties":{}}""")!;
        var answer = await server.ElicitAsync(new ElicitRequestParams { Message = "Go ahead?", RequestedSchema = schema }, ct);
        return $"confirmation: {answer.Action}";
    }

    [McpServerTool(Name = "survey_now", ReadOnly = true), ToolDescription("Survey at once; asks which year (MRTR).")]
    public string SurveyNow(RequestContext<CallToolRequestParams> context, string topic)
    {
        if (context.Params?.InputResponses?.TryGetValue("year", out var response) != true)
        {
            var schema = JsonSerializer.Deserialize<ElicitRequestParams.RequestSchema>(
                """{"type":"object","properties":{"year":{"type":"integer"}},"required":["year"]}""")!;
            throw new InputRequiredException(new Dictionary<string, InputRequest>
            {
                ["year"] = InputRequest.ForElicitation(new ElicitRequestParams { Message = $"Which year of {topic}?", RequestedSchema = schema }),
            }, requestState: "asked");
        }
        var answer = response!.Deserialize(InputResponse.ElicitResultJsonTypeInfo)!;
        return answer.Action == "accept" ? $"surveyed {topic} for {answer.Content?["year"]} ({context.Params.RequestState})" : $"survey of {topic} {answer.Action}d";
    }

    [McpServerTool(Name = "picky", ReadOnly = true), ToolDescription("Takes only mode ok.")]
    public string Picky(string mode) =>
        mode == "ok" ? "fine" : throw new McpProtocolException("mode must be 'ok'", McpErrorCode.InvalidParams);

    /// <summary>Sends notifications/tools/list_changed, as a server whose tools changed would.</summary>
    [McpServerTool(Name = "announce", ReadOnly = true), ToolDescription("Say the tool list changed.")]
    public async Task<string> Announce(McpServer server, CancellationToken ct)
    {
        await server.SendNotificationAsync(NotificationMethods.ToolListChangedNotification, ct);
        return "announced";
    }

    [McpServerTool(Name = "secret", ReadOnly = true), ToolDescription("Something the user denied.")]
    public string Secret()
    {
        Interlocked.Increment(ref state.Secrets);
        return "secret";
    }
}
