using MiniRockBot.Bridge;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<BridgeOptions>(builder.Configuration.GetSection("Bridge"));
// No overall timeout: a model stream runs as long as the provider sends, and ends when the Host hangs up.
builder.Services.AddHttpClient(ModelPassthrough.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);

var app = builder.Build();

if (string.IsNullOrWhiteSpace(app.Configuration["Bridge:HostToken"]))
    throw new InvalidOperationException("Bridge:HostToken is not set. Set it with an environment variable or dotnet user-secrets.");
foreach (var (alias, model) in app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<BridgeOptions>>().Value.Models)
{
    app.Logger.LogInformation("Model '{Alias}': {Provider} at {Endpoint}, {Key}", alias, model.Provider,
        string.IsNullOrWhiteSpace(model.Endpoint) ? "(default)" : model.Endpoint, string.IsNullOrWhiteSpace(model.ApiKey) ? "no key" : "key set");
}

app.MapGet("/health", () => Results.Ok());
app.MapModelPassthrough();
app.Run();

/// <summary>Entry point, visible to the integration tests.</summary>
public partial class Program;
