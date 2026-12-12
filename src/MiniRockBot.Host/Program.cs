using System.Security.Cryptography;
using System.Text;
using MiniRockBot.Host;
using MiniRockBot.Kernel;
using MiniRockBot.Kernel.Store;

var builder = WebApplication.CreateBuilder(args);

// Everything reads configuration when it is resolved, so test hosts can override settings.
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<IConfiguration>().GetSection("Kernel").Get<KernelOptions>() ?? new KernelOptions());
builder.Services.AddSingleton(sp =>
{
    var options = sp.GetRequiredService<KernelOptions>();
    Directory.CreateDirectory(options.DataDirectory);
    return new KernelStore(Path.Combine(options.DataDirectory, "kernel.db"));
});
builder.Services.AddSingleton<IModelCatalog>(sp =>
    ModelConfiguration.Build(
        sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger("Models")));
builder.Services.AddSingleton(_ => new ToolSet([]));
builder.Services.AddSingleton<PromptBuilder>();
builder.Services.AddSingleton<AgentLoop>();

var app = builder.Build();

var accessToken = app.Configuration["Host:AccessToken"];
if (string.IsNullOrWhiteSpace(accessToken))
    throw new InvalidOperationException("Host:AccessToken is not set. Set it with dotnet user-secrets or an environment variable.");

var expected = Encoding.UTF8.GetBytes($"Bearer {accessToken}");
app.Use(async (context, next) =>
{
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
app.Run();

/// <summary>Entry point, visible to the integration tests.</summary>
public partial class Program;
