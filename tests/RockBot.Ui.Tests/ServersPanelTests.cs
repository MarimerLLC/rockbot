using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using RockBot.Ui.Components;
using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>
/// The Servers tab of the agent info dialog (#981), rendered with bUnit against a recording
/// handler standing in for the Host: the two lists and the config tag, the inline Remove confirm,
/// the editor's save JSON — the form's fields over the settings the list returned, the mask kept,
/// the unknown keys kept — the JSON round trip, and Escape closing the editor before the dialog.
/// </summary>
[TestClass]
public sealed class ServersPanelTests
{
    // The bridge's GET /servers answer, as camelCase outside and PascalCase in the settings
    // (src/RockBot.Bridge/Servers/ServerAdminEndpoints.cs): one MCP server the user added, one
    // the bridge's configuration defines, and one A2A agent.
    private const string ServersJson = """
        {"mcp":[
          {"name":"docs","source":"user","settings":{"Url":"https://docs.test/mcp","TransportMode":"sse"},"status":null},
          {"name":"bridge-default","source":"config","settings":{"Url":"https://cfg.test/mcp"},"status":"not connected"}
        ],
         "a2a":[
          {"name":"helper","source":"user","settings":{"Url":"https://a2a.test","Effect":"writes"},"status":null}
         ]}
        """;

    // The same list with one MCP server carrying everything the editor doesn't show and a mask.
    private const string RichServersJson = """
        {"mcp":[
          {"name":"docs","source":"user","settings":{
            "Url":"https://docs.test/mcp","TransportMode":"sse",
            "Headers":{"Authorization":"••••••"},
            "Auth":"oauth","OAuth":{"ClientId":"cid","ClientSecret":"••••••","Scopes":["read"]},
            "AllowedTools":["search"],"DeniedTools":[],
            "TimeoutSeconds":45,"Tasks":true,"TaskTimeoutMinutes":90,
            "Elicitation":"ask-user","TrustAnnotations":false,
            "ToolEffects":{"fetch":"read-only"},"Files":{"Enabled":true}},
           "status":null}],
         "a2a":[]}
        """;

    // The usage report the dialog reads when it opens (GET /usage?runs=30).
    private const string UsageJson = """
        {"since":"2026-12-13T15:04:05Z","periods":[],"models":[],"runs":[]}
        """;

    private RecordingHandler _handler = null!;
    private BunitContext _ctx = null!;

    [TestInitialize]
    public void Init()
    {
        _handler = new RecordingHandler();
        var http = new HttpClient(_handler) { BaseAddress = new Uri("http://host.test/") };
        _ctx = new BunitContext();
        _ctx.Services.AddSingleton(new HostClient(http, new StubFactory(http)));
    }

    [TestCleanup]
    public void Cleanup() => _ctx.Dispose();

    [TestMethod]
    public void BothListsRenderAndConfigEntriesHaveNoButtons()
    {
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("bridge-default", cut.Markup));

        // Both lists, with their entries.
        Assert.Contains("MCP servers", cut.Markup);
        Assert.Contains("A2A agents", cut.Markup);
        Assert.Contains("docs", cut.Markup);
        Assert.Contains("helper", cut.Markup);
        // The row lines: the URL, and the status after it.
        Assert.Contains("https://docs.test/mcp", cut.Markup);
        Assert.Contains("https://cfg.test/mcp", cut.Markup);
        Assert.Contains("not connected", cut.Markup);

        // The config entry is tagged and has no Edit or Remove; the user's entries have both.
        Assert.AreEqual("config", cut.Find("span.info-tag").TextContent.Trim());
        Assert.IsEmpty(cut.FindAll("button[aria-label='Edit MCP server bridge-default']"));
        Assert.IsEmpty(cut.FindAll("button[aria-label='Remove MCP server bridge-default']"));
        Assert.HasCount(1, cut.FindAll("button[aria-label='Edit MCP server docs']"));
        Assert.HasCount(1, cut.FindAll("button[aria-label='Remove MCP server docs']"));
        Assert.HasCount(1, cut.FindAll("button[aria-label='Edit A2A agent helper']"));
        Assert.HasCount(1, cut.FindAll("button[aria-label='Remove A2A agent helper']"));
    }

    [TestMethod]
    public async Task RemoveAsksInlineAndTheConfirmDeletes()
    {
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("docs", cut.Markup));

        // The trash button asks; nothing is sent yet.
        await cut.Find("button[aria-label='Remove MCP server docs']").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("Remove 'docs'?", cut.Markup));
        Assert.AreEqual(0, _handler.Of(HttpMethod.Delete, "/servers/mcp/docs").Count());

        // Keep cancels the question.
        await Button(cut, "Keep").ClickAsync();
        cut.WaitForAssertion(() => Assert.DoesNotContain("Remove 'docs'?", cut.Markup));
        Assert.AreEqual(0, _handler.Of(HttpMethod.Delete, "/servers/mcp/docs").Count());

        // Asking again and confirming deletes, and the list is read again after.
        await cut.Find("button[aria-label='Remove MCP server docs']").ClickAsync();
        await Button(cut, "Remove").ClickAsync();
        cut.WaitForAssertion(() => Assert.AreEqual(1, _handler.Of(HttpMethod.Delete, "/servers/mcp/docs").Count()));
        cut.WaitForAssertion(() => Assert.AreEqual(2, _handler.Of(HttpMethod.Get, "/servers").Count()));
    }

    [TestMethod]
    public async Task AddOpensTheEditorAndSaveSendsTheForm()
    {
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("Add MCP server", cut.Markup));

        await Button(cut, "Add MCP server").ClickAsync();
        cut.WaitForAssertion(() => Assert.AreEqual("Add MCP server", cut.Find("#rb-server-editor-title").TextContent.Trim()));

        await cut.Find("#rb-server-name").InputAsync("newserver");
        await cut.Find("#rb-server-url").InputAsync("https://new.test/mcp");
        await Button(cut, "Save").ClickAsync();

        cut.WaitForAssertion(() =>
        {
            var put = _handler.Of(HttpMethod.Put, "/servers/mcp/newserver").Single();
            Assert.IsNotNull(put.Body);
            var settings = JsonNode.Parse(put.Body)!.AsObject();
            Assert.AreEqual("https://new.test/mcp", settings["Url"]?.GetValue<string>());
            Assert.AreEqual("auto", settings["TransportMode"]?.GetValue<string>());
            Assert.AreEqual(0, settings["Headers"]?.AsObject().Count);
            Assert.AreEqual(0, settings["AllowedTools"]?.AsArray().Count);
            Assert.AreEqual(0, settings["DeniedTools"]?.AsArray().Count);
            Assert.AreEqual(60, settings["TimeoutSeconds"]?.GetValue<int>());
            Assert.AreEqual(60d, settings["TaskTimeoutMinutes"]?.GetValue<double>());
            Assert.IsFalse(settings["Tasks"]?.GetValue<bool>());
            Assert.AreEqual("off", settings["Elicitation"]?.GetValue<string>());
            Assert.IsTrue(settings["TrustAnnotations"]?.GetValue<bool>());
            // The form says no sign-in, so there is no OAuth block.
            Assert.IsNull(settings["Auth"]);
            Assert.IsNull(settings["OAuth"]);
        });
        // The editor closed and the list was read again after the save.
        cut.WaitForAssertion(() => Assert.DoesNotContain("rb-server-editor", cut.Markup));
        cut.WaitForAssertion(() => Assert.AreEqual(2, _handler.Of(HttpMethod.Get, "/servers").Count()));
    }

    [TestMethod]
    public async Task EditKeepsTheFieldsTheFormDoesntShowAndTheMaskedSecret()
    {
        _handler.Responder = request =>
            request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/servers"
                ? Json(RichServersJson)
                : null;
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("docs", cut.Markup));

        await cut.Find("button[aria-label='Edit MCP server docs']").ClickAsync();
        // Renaming is not supported: the name is read-only, with the hint.
        cut.WaitForAssertion(() =>
        {
            Assert.IsTrue(cut.Find("#rb-server-name").HasAttribute("readonly"));
            Assert.Contains("The name cannot be changed here", cut.Markup);
        });

        await Button(cut, "Save").ClickAsync();

        cut.WaitForAssertion(() =>
        {
            var put = _handler.Of(HttpMethod.Put, "/servers/mcp/docs").Single();
            var settings = JsonNode.Parse(put.Body!)!.AsObject();
            // The fields the form shows, as the form had them.
            Assert.AreEqual("https://docs.test/mcp", settings["Url"]?.GetValue<string>());
            Assert.AreEqual("sse", settings["TransportMode"]?.GetValue<string>());
            Assert.AreEqual("oauth", settings["Auth"]?.GetValue<string>());
            Assert.AreEqual("cid", settings["OAuth"]?["ClientId"]?.GetValue<string>());
            // A mask left in a field keeps the stored secret: the mask goes back as it came.
            Assert.AreEqual("••••••", settings["OAuth"]?["ClientSecret"]?.GetValue<string>());
            Assert.AreEqual("••••••", settings["Headers"]?["Authorization"]?.GetValue<string>());
            // The fields the form doesn't show keep their values.
            Assert.AreEqual("read-only", settings["ToolEffects"]?["fetch"]?.GetValue<string>());
            Assert.IsTrue(settings["Files"]?["Enabled"]?.GetValue<bool>());
            Assert.AreEqual(45, settings["TimeoutSeconds"]?.GetValue<int>());
            Assert.AreEqual(90d, settings["TaskTimeoutMinutes"]?.GetValue<double>());
            Assert.IsTrue(settings["Tasks"]?.GetValue<bool>());
            Assert.AreEqual("ask-user", settings["Elicitation"]?.GetValue<string>());
            Assert.IsFalse(settings["TrustAnnotations"]?.GetValue<bool>());
        });
    }

    [TestMethod]
    public async Task TheJsonBoxTakesAStandardEntryAndSendsItConverted()
    {
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("Add MCP server", cut.Markup));

        await Button(cut, "Add MCP server").ClickAsync();
        await Button(cut, "Advanced (JSON)").ClickAsync();

        // The box holds the form's settings merged over the empty form: the bridge's shape. (A
        // bound textarea carries its text in the value attribute — Blazor's JS turns that into the
        // element's value property in a browser; in bUnit's DOM it stays an attribute.)
        cut.WaitForAssertion(() => Assert.IsNotNull(cut.Find("#rb-server-json")));
        var box = cut.Find("#rb-server-json");
        var merged = JsonNode.Parse(box.GetAttribute("value")!)!.AsObject();
        Assert.IsNotNull(merged["Url"]);
        Assert.AreEqual("auto", merged["TransportMode"]?.GetValue<string>());

        // A standard mcpServers entry, typed in: the name fills the field and the form is
        // converted when the box is left.
        await box.InputAsync("""{"mcpServers":{"jsonserver":{"url":"https://json.test/mcp","type":"http"}}}""");
        await Button(cut, "Back to the form").ClickAsync();

        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("jsonserver", cut.Find("#rb-server-name").GetAttribute("value"));
            Assert.AreEqual("https://json.test/mcp", cut.Find("#rb-server-url").GetAttribute("value"));
            Assert.AreEqual("streamable-http", cut.Find("#rb-server-transport option[selected]").TextContent.Trim());
        });

        await Button(cut, "Save").ClickAsync();
        cut.WaitForAssertion(() =>
        {
            var put = _handler.Of(HttpMethod.Put, "/servers/mcp/jsonserver").Single();
            var settings = JsonNode.Parse(put.Body!)!.AsObject();
            Assert.AreEqual("https://json.test/mcp", settings["Url"]?.GetValue<string>());
            Assert.AreEqual("streamable-http", settings["TransportMode"]?.GetValue<string>());
            Assert.IsNull(settings["url"]);
            Assert.IsNull(settings["type"]);
        });
    }

    [TestMethod]
    public async Task AnInvalidJsonBoxStaysOpenWithItsMessage()
    {
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("Add MCP server", cut.Markup));

        await Button(cut, "Add MCP server").ClickAsync();
        await Button(cut, "Advanced (JSON)").ClickAsync();
        await cut.Find("#rb-server-json").InputAsync("{oops");
        await Button(cut, "Back to the form").ClickAsync();

        // Still in the JSON mode, with the message under the box; saving refuses too.
        cut.WaitForAssertion(() =>
        {
            Assert.IsNotNull(cut.Find("#rb-server-json"));
            Assert.Contains("that is not valid JSON", cut.Markup);
        });
        await Button(cut, "Save").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("that is not valid JSON", cut.Markup));
        Assert.AreEqual(0, _handler.Requests.Count(r => r.Method == HttpMethod.Put));
    }

    [TestMethod]
    public async Task EscapeClosesTheEditorBeforeTheDialog()
    {
        var closed = false;
        var cut = _ctx.Render<AgentInfoDialog>(parameters => parameters
            .Add(p => p.Models, ["strong"])
            .Add(p => p.DefaultModel, "strong")
            .Add(p => p.OnClose, EventCallback.Factory.Create(this, () => closed = true)));

        cut.WaitForAssertion(() => Assert.Contains("Agent info", cut.Markup));
        await cut.Find("#rb-info-tab-servers").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("Add MCP server", cut.Markup));

        await Button(cut, "Add MCP server").ClickAsync();
        cut.WaitForAssertion(() => Assert.IsNotNull(cut.Find("#rb-server-editor")));

        await cut.Find("#rb-server-editor").KeyDownAsync(Key.Escape);

        // The editor is gone and the list is back — and the dialog stayed open.
        cut.WaitForAssertion(() => Assert.DoesNotContain("rb-server-editor", cut.Markup));
        cut.WaitForAssertion(() => Assert.Contains("Add MCP server", cut.Markup));
        Assert.IsFalse(closed);
        Assert.Contains("Agent info", cut.Markup);
    }

    [TestMethod]
    public async Task TheReloadTokenReadsTheListAgain()
    {
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.AreEqual(1, _handler.Of(HttpMethod.Get, "/servers").Count()));

        cut.Render(parameters => parameters.Add(p => p.ReloadToken, 1));
        cut.WaitForAssertion(() => Assert.AreEqual(2, _handler.Of(HttpMethod.Get, "/servers").Count()));
    }

    /// <summary>A button by its text, however the markup wraps it.</summary>
    private static IElement Button<T>(IRenderedComponent<T> cut, string text) where T : IComponent =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == text);

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    /// <summary>The Host as the tests see it: every request is recorded, and the responder
    /// decides the answer — <see cref="ServersJson"/> for the list and <see cref="UsageJson"/>
    /// for the usage by default, 204 for everything else.</summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<Recorded> Requests { get; } = new();

        public Func<HttpRequestMessage, HttpResponseMessage?>? Responder { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Enqueue(new Recorded(request.Method, request.RequestUri!.AbsolutePath, body));
            return Responder?.Invoke(request)
                ?? (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/servers" ? Json(ServersJson)
                : request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/usage" ? Json(UsageJson)
                : new HttpResponseMessage(HttpStatusCode.NoContent));
        }

        public IEnumerable<Recorded> Of(HttpMethod method, string path) =>
            Requests.Where(r => r.Method == method && r.Path == path);
    }

    private sealed record Recorded(HttpMethod Method, string Path, string? Body);

    /// <summary>The stream factory the HostClient asks for; the tests never stream.</summary>
    private sealed class StubFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
