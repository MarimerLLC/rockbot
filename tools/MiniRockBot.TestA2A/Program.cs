using A2A;
using A2A.AspNetCore;
using MiniRockBot.TestA2A;

// A test A2A agent (see TestAgent): the agent card at /.well-known/agent-card.json, JSON-RPC at /a2a.
// TestA2A:Name names it, TestA2A:ApiKey (when set) is required as X-Api-Key, TestA2A:PublicUrl is
// the endpoint its card names, and TestA2A:SlowSeconds is how long research takes.
var builder = WebApplication.CreateSlimBuilder(args);
var options = builder.Configuration.GetSection("TestA2A").Get<TestAgentOptions>() ?? new TestAgentOptions();
var card = options.Card(builder.Configuration["TestA2A:PublicUrl"] ?? "http://testa2a:8080/a2a");
builder.Services.AddSingleton(options);
builder.Services.AddA2AAgent<TestAgent>(card);

var app = builder.Build();
var apiKey = app.Configuration["TestA2A:ApiKey"];
app.Use(async (context, next) =>
{
    // The card is public, as agent cards are; the endpoint needs the key.
    if (!string.IsNullOrEmpty(apiKey) && context.Request.Path.StartsWithSegments("/a2a") && context.Request.Headers["X-Api-Key"] != apiKey)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    await next(context);
});
app.MapGet("/health", () => Results.Ok());
app.MapA2A("/a2a");
app.MapWellKnownAgentCard(card);
app.Run();
