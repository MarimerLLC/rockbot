// Ported from MarimerLLC/rockbot src/RockBot.UserProxy.Blazor/Program.cs at ff6c5cc.
// The RabbitMQ user proxy is replaced by HostClient.
using RockBot.Ui.Auth;
using RockBot.Ui.Components;
using RockBot.Ui.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    // The default, 32 KB, is less than a long text pasted into the composer, and a message over
    // the limit closes the connection.
    .AddHubOptions(hub => hub.MaximumReceiveMessageSize = 1024 * 1024);

var hostConnection = builder.Configuration.GetSection("Host").Get<HostConnectionOptions>() ?? new HostConnectionOptions();
HostClient.Validate(hostConnection); // fail at start, not on the first page
builder.Services.AddHttpClient<HostClient>(http => HostClient.Configure(http, hostConnection));
builder.Services.AddHttpClient(HostClient.StreamClientName, http =>
{
    HostClient.Configure(http, hostConnection);
    http.Timeout = Timeout.InfiniteTimeSpan; // runs and downloads end with the caller's token
});
// One feed per circuit: the Chat page follows the Host's notifications through it (UI.3).
builder.Services.AddScoped<FeedService>();

// The UI's own settings (Ui:MaxUploadBytes, UI.5b): the cap one attached file may have, defaulting
// to the Host's own cap so the page refuses what the Host would refuse anyway.
var uiOptions = builder.Configuration.GetSection("Ui").Get<UiOptions>() ?? new UiOptions();
builder.Services.AddSingleton(uiOptions);

// Persist the data-protection key ring when DataProtection:KeyRingPath is configured, so
// antiforgery tokens and the sign-in cookie survive a restart.
builder.Services.AddRockBotDataProtection(builder.Configuration);

// Sign-in (Auth:Enabled, off by default): with it off the deployment is gated by the network in
// front of it. Enabled with a bad configuration, this throws here rather than serving an open UI.
var authOptions = builder.Services.AddRockBotAuth(builder.Configuration);

var app = builder.Build();

app.UseRockBotPublicOrigin(authOptions);

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

if (authOptions.Enabled)
    app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRockBotAuthEndpoints(authOptions);
app.MapGet("/health", () => Results.Ok()).AllowAnonymous();
app.MapWorkspaceRaw();
app.MapWorkspaceDownload();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

/// <summary>For WebApplicationFactory in the tests.</summary>
public partial class Program;
