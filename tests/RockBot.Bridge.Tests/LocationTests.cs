using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RockBot.Bridge.Location;

namespace RockBot.Bridge.Tests;

/// <summary><c>GET /location</c>: the user's latest fix from an OwnTracks Recorder, cut down to zone, city and country (#973).</summary>
[TestClass]
public sealed class LocationTests
{
    private const string HostToken = "host-token";
    private const string SandboxToken = "sandbox-token";

    // Fictional places only.
    private const string Fixes = """
        [
          { "tst": 1700000000, "lat": 1.5, "lon": 2.5, "tzname": "America/Chicago", "addr": "1 Main St, Springfield, IL 62701, USA", "cc": "US" },
          { "tst": 1700000600, "lat": 3.5, "lon": 4.5, "tzname": "Europe/Amsterdam", "locality": "Zuiderdam", "addr": "Damrak 1, 1012 LG Zuiderdam, Netherlands", "cc": "NL" }
        ]
        """;

    private readonly string _data = TestData.NewDirectory();
    private WebApplication? _recorder;
    private string? _query, _authorization;
    private WebApplicationFactory<Program>? _bridge;

    [TestCleanup]
    public async Task Cleanup()
    {
        _bridge?.Dispose();
        if (_recorder is not null)
            await _recorder.DisposeAsync();
        TestData.Delete(_data);
    }

    private async Task<string> StartRecorderAsync(string body)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = ["--urls=http://127.0.0.1:0"] });
        builder.Logging.ClearProviders();
        _recorder = builder.Build();
        _recorder.MapGet("/api/0/last", (HttpContext context) =>
        {
            _query = context.Request.QueryString.Value;
            _authorization = context.Request.Headers.Authorization.ToString();
            return Results.Text(body, "application/json");
        });
        await _recorder.StartAsync();
        return _recorder.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    private HttpClient Bridge(params (string Key, string Value)[] settings)
    {
        _bridge = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:HostToken", HostToken);
            b.UseSetting("Bridge:SandboxToken", SandboxToken);
            b.UseSetting("Bridge:DataDirectory", _data);
            foreach (var (key, value) in settings)
                b.UseSetting(key, value);
        });
        var client = _bridge.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", HostToken);
        return client;
    }

    [TestMethod]
    public async Task NoSource_Is404()
    {
        using var response = await Bridge().GetAsync("/location");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task NewestFix_GivesZoneCityAndCountry_NeverCoordinates()
    {
        var url = await StartRecorderAsync(Fixes);
        var http = Bridge(("Bridge:Location:BaseUrl", url), ("Bridge:Location:User", "alice"), ("Bridge:Location:Device", "phone"),
            ("Bridge:Location:Username", "proxy"), ("Bridge:Location:Password", "secret"));

        using var response = await http.GetAsync("/location");
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync();

        var fix = JsonSerializer.Deserialize<LocationFix>(text, JsonSerializerOptions.Web)!;
        Assert.AreEqual("Europe/Amsterdam", fix.Zone);
        Assert.AreEqual("Zuiderdam", fix.City);
        Assert.AreEqual("NL", fix.Country);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1700000600), fix.ReportedAt);
        Assert.DoesNotContain("lat", text);
        Assert.DoesNotContain("Damrak", text);
        StringAssert.Contains(_query, "user=alice");
        StringAssert.Contains(_query, "device=phone");
        Assert.DoesNotContain("lat", _query!);
        Assert.AreEqual("Basic " + Convert.ToBase64String("proxy:secret"u8.ToArray()), _authorization);
    }

    [TestMethod]
    public async Task NoFix_Is204()
    {
        var url = await StartRecorderAsync("[]");
        using var response = await Bridge(("Bridge:Location:BaseUrl", url)).GetAsync("/location");
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
    }

    [TestMethod]
    public async Task SourceDown_Is502()
    {
        using var response = await Bridge(("Bridge:Location:BaseUrl", "http://127.0.0.1:1")).GetAsync("/location");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [TestMethod]
    public async Task SandboxToken_IsRefused()
    {
        var http = Bridge();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", SandboxToken);
        using var response = await http.GetAsync("/location");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("unnamed road, Springfield, IL 62701, USA", "Springfield")]
    [DataRow("Damrak 1, 1012 LG Zuiderdam, Netherlands", "Zuiderdam")]
    [DataRow("1 Main St, USA", null)]
    [DataRow(null, null)]
    public void CityFromAddress(string? address, string? city) =>
        Assert.AreEqual(city, UserLocationSource.CityFromAddress(address));
}
