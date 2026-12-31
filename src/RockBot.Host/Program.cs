using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.AI;
using RockBot.Host;
using RockBot.Kernel;
using RockBot.Kernel.Mcp;
using RockBot.Kernel.Store;
using RockBot.Kernel.Workspace;
using RockBot.Telemetry;
// The BCL has a Microsoft.Extensions.Hosting.HostOptions too, imported by the web SDK's implicit usings.
using HostOptions = RockBot.Host.HostOptions;

var builder = WebApplication.CreateBuilder(args);
// Traces, metrics and logs over OTLP when Telemetry:Enabled is set.
builder.AddRockBotTelemetry("rockbot-host");

// Everything reads configuration when it is resolved, so test hosts can override settings.
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<IConfiguration>().GetSection("Kernel").Get<KernelOptions>() ?? new KernelOptions());
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<IConfiguration>().GetSection("Host").Get<HostOptions>() ?? new HostOptions());
// An upload body may hold several files up to the cap; let the form reader accept ten times the cap.
builder.Services.Configure<FormOptions>(options =>
{
    var host = builder.Configuration.GetSection("Host").Get<HostOptions>() ?? new HostOptions();
    options.MultipartBodyLengthLimit = (int)Math.Min(host.MaxUploadBytes * 10, int.MaxValue);
});
builder.Services.AddSingleton(sp =>
{
    var options = sp.GetRequiredService<KernelOptions>();
    Directory.CreateDirectory(options.DataDirectory);
    return new KernelStore(Path.Combine(options.DataDirectory, "kernel.db"));
});
builder.Services.AddSingleton<IModelCatalog>(sp =>
    ModelConfiguration.Build(
        sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger("Models")));
builder.Services.AddSingleton(sp =>
{
    var settings = sp.GetRequiredService<IConfiguration>().GetSection("Sandbox").Get<SandboxSettings>() ?? new SandboxSettings();
    if (string.IsNullOrWhiteSpace(settings.Url) || string.IsNullOrWhiteSpace(settings.Token))
        throw new InvalidOperationException("Sandbox:Url and Sandbox:Token must be set.");
    return new SandboxConnection
    {
        BaseAddress = new Uri(settings.Url.EndsWith('/') ? settings.Url : settings.Url + "/"),
        Token = settings.Token,
    };
});
// No overall timeout: the sandbox bounds each command itself (at most 600 seconds).
builder.Services.AddSingleton<ISandbox>(sp =>
    new SandboxClient(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, sp.GetRequiredService<SandboxConnection>()));
builder.Services.AddSingleton<WorkspaceContextLoader>();
builder.Services.AddSingleton(sp => new ToolSet(
[
    .. WorkspaceTools.Create(sp.GetRequiredService<ISandbox>(), sp.GetRequiredService<IModelCatalog>()),
    .. KernelTools.Create(
        sp.GetRequiredService<KernelStore>(), sp.GetRequiredService<IModelCatalog>(), sp.GetRequiredService<SessionRunner>,
        sp.GetRequiredService<KernelOptions>(), location: sp.GetRequiredService<UserLocation>()),
    .. McpBridge(sp) is { } bridge ? [.. McpTools.Create(bridge, sp.GetRequiredService<ISandbox>()), NotifyTool.Create(bridge), AskUserTool.Create(bridge), WatchTool.Create(bridge),
        A2ATool.Create(bridge, bridge, sp.GetRequiredService<ISandbox>()), A2ATool.CreateReply(sp.GetRequiredService<A2AInbound>())] : (AIFunction[])[],
]));
builder.Services.AddSingleton<PromptBuilder>();
builder.Services.AddSingleton<Compactor>();
builder.Services.AddSingleton<HistoryMirror>();
builder.Services.AddSingleton<AgentLoop>();
builder.Services.AddSingleton<Titler>();
builder.Services.AddSingleton<Notifier>();
// The slots the runner's background turns take (#976); the runner is built below with it.
builder.Services.AddSingleton(sp => new BackgroundSlots(sp.GetRequiredService<KernelOptions>()));
builder.Services.AddSingleton(sp => new A2AInbound(McpBridge(sp)));
builder.Services.AddSingleton<SessionRunner>(sp => ActivatorUtilities.CreateInstance<SessionRunner>(sp,
    // A background run hands its operations to its parent when it ends; without a bridge there are none.
    McpBridge(sp) is { } owners ? [owners] : []));
// One bridge client for the tools and the runner, built once the configuration is final.
builder.Services.AddSingleton(sp => new BridgeClient(CreateMcpBridge(sp)));
// The user's location, from the bridge's source when it has one (#973).
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<UserLocation>(sp, McpBridge(sp) is { } source ? [source] : []));
// The schedule commands the web UI and the CLI call (#972); the model's schedule tool holds its own.
builder.Services.AddSingleton(sp => new ScheduleCommands(
    sp.GetRequiredService<KernelStore>(), sp.GetRequiredService<IModelCatalog>(), sp.GetRequiredService<UserLocation>()));
// The rules for messaging a background run, which the Host's run endpoint calls with.
builder.Services.AddSingleton(sp => new RunCommands(
    sp.GetRequiredService<KernelStore>(), sp.GetRequiredService<IModelCatalog>(),
    () => sp.GetRequiredService<SessionRunner>(), sp.GetRequiredService<KernelOptions>()));
builder.Services.AddSingleton<Scheduler>();
builder.Services.AddHostedService<KernelService>();
// A sign-in's start and callback each wait up to a minute at the bridge.
builder.Services.AddHttpClient(SignInEndpoints.HttpClientName, c => c.Timeout = TimeSpan.FromMinutes(3));
builder.Services.AddHttpClient(ApprovalEndpoints.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);

var app = builder.Build();

var accessToken = app.Configuration["Host:AccessToken"];
if (string.IsNullOrWhiteSpace(accessToken))
    throw new InvalidOperationException("Host:AccessToken is not set. Set it with dotnet user-secrets or an environment variable.");

var expected = Encoding.UTF8.GetBytes($"Bearer {accessToken}");
// The bridge's events and usage take the bridge's token, and only that (the bridge has no access token).
var bridgeToken = app.Configuration["Bridge:Token"];
var expectedBridge = string.IsNullOrWhiteSpace(bridgeToken) ? null : Encoding.UTF8.GetBytes($"Bearer {bridgeToken}");
app.Use(async (context, next) =>
{
    if (context.Request.Path.Equals(ApprovalEndpoints.EventsPath, StringComparison.OrdinalIgnoreCase)
        || context.Request.Path.Equals(UsageEndpoints.RecordPath, StringComparison.OrdinalIgnoreCase))
    {
        var presented = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
        if (expectedBridge is null || !CryptographicOperations.FixedTimeEquals(presented, expectedBridge))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        await next(context);
        return;
    }

    // The browser's return from an OAuth sign-in carries no token; see SignInEndpoints.
    if (context.Request.Path.Equals(SignInEndpoints.CallbackPath, StringComparison.OrdinalIgnoreCase) && HttpMethods.IsGet(context.Request.Method))
    {
        await next(context);
        return;
    }
    var given = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
    if (!CryptographicOperations.FixedTimeEquals(given, expected))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    await next(context);
});

await app.Services.GetRequiredService<KernelStore>().InitializeAsync();
// Resolved now so bad settings (an unknown home time zone, say) fail at startup, not on first use.
app.Services.GetRequiredService<AgentLoop>();

app.MapAgUi();
app.MapSignIn();
app.MapServers();
app.MapApprovals();
app.MapUsage();
app.MapSchedules();
app.MapRuns();
app.MapSaved();
app.MapWorkspace();
app.Run();

// The bridge's MCP and push endpoints, or null when no bridge is configured (then the agent has neither).
static McpBridgeClient? McpBridge(IServiceProvider services) => services.GetRequiredService<BridgeClient>().Client;

static McpBridgeClient? CreateMcpBridge(IServiceProvider services)
{
    var settings = services.GetRequiredService<IConfiguration>().GetSection("Bridge").Get<BridgeSettings>();
    if (string.IsNullOrWhiteSpace(settings?.Url) || string.IsNullOrWhiteSpace(settings.Token))
        return null;
    // Longer than any per-server call timeout the bridge applies, so the bridge always answers first (lesson 43).
    var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
    return new McpBridgeClient(http, new Uri(settings.Url.EndsWith('/') ? settings.Url : settings.Url + "/"), settings.Token);
}

/// <summary>Entry point, visible to the integration tests.</summary>
public partial class Program;

/// <summary>The Host's one client for the bridge; null when no bridge is configured.</summary>
internal sealed record BridgeClient(McpBridgeClient? Client);
