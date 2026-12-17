using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MiniRockBot.Bridge.Tests;

/// <summary>The Host's <c>/internal/events</c>, as the bridge sees it.</summary>
internal sealed class FakeHost : IAsyncDisposable
{
    private WebApplication? _app;

    public sealed record Received(string? Session, string? Kind, string Text, string Authorization);

    public ConcurrentQueue<Received> Queue { get; } = new();

    public IReadOnlyList<Received> Events => [.. Queue];

    /// <summary>How many of the next events are refused with 503.</summary>
    public int FailNext;

    /// <summary>Events the Host refuses as bad (400).</summary>
    public int Refused;

    /// <summary>Events for a session the Host doesn't have (404).</summary>
    public int Unknown;

    public string Url { get; private set; } = "";

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = ["--urls=http://127.0.0.1:0"] });
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.MapPost("/internal/events", (JsonElement body, HttpContext context) =>
        {
            if (Interlocked.Decrement(ref FailNext) >= 0)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            var session = body.GetProperty("session").GetString();
            if (session == "refused")
            {
                Interlocked.Increment(ref Refused);
                return Results.BadRequest();
            }
            if (session == "no-such-session")
            {
                Interlocked.Increment(ref Unknown);
                return Results.NotFound();
            }
            Queue.Enqueue(new Received(session, body.GetProperty("kind").GetString(), body.GetProperty("text").GetString()!,
                context.Request.Headers.Authorization.ToString()));
            return Results.Ok();
        });
        await _app.StartAsync();
        Url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
    }
}
