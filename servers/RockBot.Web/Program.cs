using System.Net;
using System.Text;
using ModelContextProtocol.Protocol;
using RockBot.Web;
using RockBot.Web.Browser;
using RockBot.Web.Fetch;
using RockBot.Web.Search;

// An MCP server for the open web: web_search (Brave) and web_fetch (plain HTTP, the GitHub API for
// issues and pull requests, and a headless Chromium for pages that need it). It holds no cookies
// or sign-ins, and reaches only public addresses. Settings: the Web section (see WebOptions).
var builder = WebApplication.CreateBuilder(args);
RockBot.Telemetry.TelemetrySetup.AddRockBotTelemetry(builder, "rockbot-web");
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

var options = builder.Configuration.GetSection("Web").Get<WebOptions>() ?? new WebOptions();
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<NetworkGuard>();
builder.Services.AddSingleton<BraveSearch>();
builder.Services.AddSingleton<GuardProxy>();
builder.Services.AddSingleton<PageRenderer>();
builder.Services.AddSingleton<PageFetcher>();

// Every client connects through the guard, so neither a URL nor a redirect reaches a private address.
SocketsHttpHandler Guarded(IServiceProvider services) => new()
{
    ConnectCallback = services.GetRequiredService<NetworkGuard>().ConnectAsync,
    UseProxy = false,
    AutomaticDecompression = DecompressionMethods.All,
    MaxAutomaticRedirections = 10,
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
};
builder.Services.AddHttpClient(BraveSearch.HttpClientName).ConfigurePrimaryHttpMessageHandler(Guarded);
builder.Services.AddHttpClient(PageFetcher.HttpClientName, client =>
{
    // A browser's user agent, so sites don't refuse the request as a bot's.
    client.DefaultRequestHeaders.UserAgent.ParseAdd(PageRenderer.UserAgent);
    client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,*/*;q=0.8");
    client.Timeout = TimeSpan.FromSeconds(Math.Max(1, options.FetchTimeoutSeconds));
}).ConfigurePrimaryHttpMessageHandler(Guarded);
builder.Services.AddHttpClient(PageFetcher.GitHubClientName, client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("rockbot-web/1.0");
    client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    client.Timeout = TimeSpan.FromSeconds(Math.Max(1, options.FetchTimeoutSeconds));
}).ConfigurePrimaryHttpMessageHandler(Guarded);

builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = new Implementation { Name = "rockbot-web", Title = "Web search and fetch", Version = "1.0.0" };
        o.ServerInstructions =
            "Search the public web with web_search, then read pages with web_fetch, which returns the whole page " +
            "as Markdown (or a file, for PDFs and images). Look at a workspace HTML page with render_html, which " +
            "renders it and returns a screenshot. Pages are read anonymously: nothing signed in is reachable.";
    })
    .WithHttpTransport()
    .WithTools<WebTools>();

var app = builder.Build();

if (string.IsNullOrEmpty(options.ApiKey))
    app.Logger.LogWarning("Web:ApiKey is not set: anyone who can reach /mcp can use this server.");
app.Use(async (context, next) =>
{
    if (!string.IsNullOrEmpty(options.ApiKey) && context.Request.Path.StartsWithSegments("/mcp")
        && context.Request.Headers.Authorization != $"Bearer {options.ApiKey}")
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    await next(context);
});

app.MapGet("/health", () => "ok");
app.MapMcp("/mcp");
app.Run();

/// <summary>For WebApplicationFactory in tests.</summary>
public partial class Program;
