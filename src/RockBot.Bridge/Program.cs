using Microsoft.Extensions.Options;
using RockBot.Bridge;
using RockBot.Bridge.Approvals;
using RockBot.Bridge.Mcp;
using RockBot.Bridge.Operations;
using RockBot.Bridge.Push;
using RockBot.Bridge.Servers;
using RockBot.Telemetry;

var builder = WebApplication.CreateBuilder(args);
builder.AddRockBotTelemetry("rockbot-bridge");

// The user's own settings file (MCP servers and their keys), read last and reloaded on change, so
// servers can be added and removed without a restart. compose.yaml mounts it from config/.
if (builder.Configuration["Bridge:ConfigFile"] is { Length: > 0 } configFile)
    builder.Configuration.AddJsonFile(Path.GetFullPath(configFile), optional: true, reloadOnChange: true);

builder.Services.Configure<BridgeOptions>(builder.Configuration.GetSection("Bridge"));
// The servers and agents the user adds in the web UI: kept in the data directory (servers.json)
// and merged into the options above, a name bridge.json or the environment defines winning.
builder.Services.AddSingleton(sp => new ManagedServerStore(
    sp.GetRequiredService<IConfiguration>()["Bridge:DataDirectory"] ?? "data"));
builder.Services.AddSingleton<IConfigureOptions<BridgeOptions>, ManagedServerOptionsConfiguration>();
builder.Services.AddSingleton<IOptionsChangeTokenSource<BridgeOptions>, ManagedServerChangeTokenSource>();
// No overall timeout: a model stream runs as long as the provider sends, and ends when the Host hangs up.
// A model server that is off (a local one) answers 502 within seconds, so the Host can fall back.
builder.Services.AddHttpClient(ModelPassthrough.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15) });
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<McpServerConnections>();
builder.Services.AddSingleton<McpOAuth>();
builder.Services.AddSingleton<McpConnector>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<McpConnector>());
builder.Services.AddSingleton<McpGateway>();
builder.Services.AddSingleton<McpFiles>();
builder.Services.AddSingleton<McpUrlSteps>();
// No overall timeout: a large file takes as long as it takes, and the caller's request bounds it.
builder.Services.AddHttpClient(McpFiles.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddSingleton<RockBot.Bridge.A2A.A2AAgents>();
builder.Services.AddHttpClient(RockBot.Bridge.A2A.A2AAgents.HttpClientName);
builder.Services.AddSingleton<RockBot.Bridge.A2A.InboundA2A>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RockBot.Bridge.A2A.InboundA2A>());
builder.Services.AddSingleton<McpSignInFlow>();
builder.Services.AddSingleton(sp => new ApprovalStore(
    Path.Combine(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<BridgeOptions>>().Value.DataDirectory, "approvals.db")));
builder.Services.AddSingleton<ApprovalService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ApprovalService>());
builder.Services.AddSingleton<HostEvents>();
builder.Services.AddHttpClient(HostEvents.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton(sp => new OperationStore(
    Path.Combine(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<BridgeOptions>>().Value.DataDirectory, "operations.db")));
builder.Services.AddSingleton<TaskOperations>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TaskOperations>());
builder.Services.AddSingleton<PushService>();
builder.Services.AddHttpClient(PushService.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddHttpClient(RockBot.Bridge.Location.UserLocationSource.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<DecisionModel>();
// Each call has its own timeout (Bridge:Decision:TimeoutSeconds).
builder.Services.AddHttpClient(DecisionModel.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);

var app = builder.Build();

if (string.IsNullOrWhiteSpace(app.Configuration["Bridge:HostToken"]))
    throw new InvalidOperationException("Bridge:HostToken is not set. Set it with an environment variable or dotnet user-secrets.");
// The sandbox's token must not open what only the Host may use (models, sign-ins).
if (app.Configuration["Bridge:SandboxToken"] is { Length: > 0 } sandboxToken && sandboxToken == app.Configuration["Bridge:HostToken"])
    throw new InvalidOperationException("Bridge:SandboxToken must differ from Bridge:HostToken.");
foreach (var (alias, model) in app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<BridgeOptions>>().Value.Models)
{
    app.Logger.LogInformation("Model '{Alias}': {Provider} at {Endpoint}, {Key}", alias, model.Provider,
        string.IsNullOrWhiteSpace(model.Endpoint) ? "(default)" : model.Endpoint, string.IsNullOrWhiteSpace(model.ApiKey) ? "no key" : "key set");
}

if (app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<BridgeOptions>>().Value.Decision is { IsConfigured: true } decision)
    app.Logger.LogInformation("Decision model: deployment '{Deployment}' at {Endpoint}, key set", decision.Deployment, decision.Endpoint);
foreach (var (name, server) in app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<BridgeOptions>>().Value.Servers)
    app.Logger.LogInformation("MCP server '{Name}': {Headers} header(s){OAuth}", name, server.Headers.Count, server.UsesOAuth ? ", OAuth sign-in" : "");
foreach (var (name, agent) in app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<BridgeOptions>>().Value.Agents)
    app.Logger.LogInformation("A2A agent '{Name}': {Headers} header(s), effect {Effect}", name, agent.Headers.Count, agent.Effect);
foreach (var (name, caller) in app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<BridgeOptions>>().Value.Inbound.Callers)
    app.Logger.LogInformation("Inbound A2A caller '{Name}': {Key}", name, string.IsNullOrWhiteSpace(caller.Key) ? "no key (refused)" : "key set");

app.MapGet("/health", () => Results.Ok());
app.MapModelPassthrough();
app.MapMcpEndpoints();
app.MapMcpSignInEndpoints();
app.MapApprovalEndpoints();
app.MapOperationEndpoints();
app.MapServerAdminEndpoints();
RockBot.Bridge.A2A.A2AEndpoints.MapA2AEndpoints(app);
app.MapPushEndpoints();
app.MapDecisionEndpoints();
RockBot.Bridge.Location.UserLocationSource.MapLocationEndpoints(app);
app.Run();

/// <summary>Entry point, visible to the integration tests.</summary>
public partial class Program;
