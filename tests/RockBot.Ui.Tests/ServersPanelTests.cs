using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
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
/// the unknown keys kept — the JSON round trip, the editor's refusals (a name the list already
/// holds, a document for another server, a masked URL query on a changed base, a header value that
/// isn't a string), a reload that fails keeping the list and leaving an open editor alone, and
/// Escape closing the editor before the dialog — asking first when there are unsaved changes.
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
    public void AServerAndAnAgentWithTheSameName_BothRender()
    {
        // Live, "social" is both an MCP server and an A2A agent: the two rows must not share a key.
        _handler.Responder = r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/servers"
            ? Json("""
                {"mcp":[{"name":"social","source":"config","settings":{"Url":"https://s.test/mcp"},"status":null}],
                 "a2a":[{"name":"social","source":"config","settings":{"Url":"https://s.test/a2a"},"status":"its name is also an MCP server's, so it is not used"}]}
                """)
            : null;
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("https://s.test/a2a", cut.Markup));
        Assert.Contains("https://s.test/mcp", cut.Markup);
    }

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

    [TestMethod]
    public async Task GoingBackToTheFormKeepsWhatTheJsonBoxHeld()
    {
        _handler.Responder = request =>
            request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/servers"
                ? Json(RichServersJson)
                : null;
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("docs", cut.Markup));

        await cut.Find("button[aria-label='Edit MCP server docs']").ClickAsync();
        await Button(cut, "Advanced (JSON)").ClickAsync();

        // Change a field the form doesn't show in the box, then take the box back to the form.
        var box = cut.Find("#rb-server-json");
        var settings = JsonNode.Parse(box.GetAttribute("value")!)!.AsObject();
        var effects = new JsonObject();
        effects["fetch"] = "read-only";
        effects["post"] = "writes";
        settings["ToolEffects"] = effects;
        settings["AutoWatch"] = new JsonArray("watch-this");
        await box.InputAsync(settings.ToJsonString(new JsonSerializerOptions()));
        await Button(cut, "Back to the form").ClickAsync();
        await Button(cut, "Save").ClickAsync();

        cut.WaitForAssertion(() =>
        {
            var put = _handler.Of(HttpMethod.Put, "/servers/mcp/docs").Single();
            var saved = JsonNode.Parse(put.Body!)!.AsObject();
            // The box's ToolEffects and AutoWatch came back with the form, not the list's.
            Assert.AreEqual("read-only", saved["ToolEffects"]?["fetch"]?.GetValue<string>());
            Assert.AreEqual("writes", saved["ToolEffects"]?["post"]?.GetValue<string>());
            Assert.AreEqual("watch-this", saved["AutoWatch"]?[0]?.GetValue<string>());
            // What the box held and the change didn't touch is still there, and so are the form's fields.
            Assert.IsTrue(saved["Files"]?["Enabled"]?.GetValue<bool>());
            Assert.AreEqual("https://docs.test/mcp", saved["Url"]?.GetValue<string>());
            Assert.AreEqual(45, saved["TimeoutSeconds"]?.GetValue<int>());
        });
    }

    [TestMethod]
    public async Task AddingANameTheListAlreadyHasIsRefused()
    {
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("Add MCP server", cut.Markup));

        await Button(cut, "Add MCP server").ClickAsync();
        await cut.Find("#rb-server-name").InputAsync("docs");
        await cut.Find("#rb-server-url").InputAsync("https://new.test/mcp");
        await Button(cut, "Save").ClickAsync();

        // Refused inline, with the editor still open and nothing sent: the name is the list's.
        cut.WaitForAssertion(() => Assert.Contains("a server named docs already exists; edit it instead", cut.Markup));
        Assert.AreEqual(0, _handler.Requests.Count(r => r.Method == HttpMethod.Put));
        Assert.IsNotNull(cut.Find("#rb-server-editor"));

        // Neither the case nor the kind matters: an A2A agent's name is taken too.
        await cut.Find("#rb-server-name").InputAsync("HELPER");
        await Button(cut, "Save").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("a server named HELPER already exists; edit it instead", cut.Markup));
        Assert.AreEqual(0, _handler.Requests.Count(r => r.Method == HttpMethod.Put));
    }

    [TestMethod]
    public async Task AFailedReloadKeepsTheListAndLeavesTheOpenEditorAlone()
    {
        var reads = 0;
        _handler.Responder = request =>
            request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/servers"
                ? ++reads == 1 ? Json(ServersJson) : Fail("the bridge is down")
                : null;
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("docs", cut.Markup));

        // A reload that fails keeps the last good list, with the error above it.
        cut.Render(parameters => parameters.Add(p => p.ReloadToken, 1));
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("docs", cut.Markup);
            Assert.Contains("rb-servers-mcp-title", cut.Markup);
            Assert.Contains("the bridge is down", cut.Markup);
        });

        // A reload while the editor is open leaves the editor alone — the list is not read again.
        await cut.Find("button[aria-label='Edit MCP server docs']").ClickAsync();
        cut.Render(parameters => parameters.Add(p => p.ReloadToken, 2));
        cut.WaitForAssertion(() => Assert.IsNotNull(cut.Find("#rb-server-editor")));
        Assert.AreEqual(2, reads);

        // Closing the editor reads the list again — and that failure keeps the list too.
        await Button(cut, "Cancel").ClickAsync();
        cut.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("rb-server-editor", cut.Markup);
            Assert.Contains("docs", cut.Markup);
            Assert.Contains("the bridge is down", cut.Markup);
        });
        Assert.AreEqual(3, reads);
    }

    [TestMethod]
    public async Task LoadingShowsOnlyWhenThereIsNeitherListNorError()
    {
        var reads = 0;
        _handler.Responder = request =>
            request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/servers"
                ? ++reads == 1 ? Fail("the bridge is down") : Json(ServersJson)
                : null;
        var cut = _ctx.Render<ServersPanel>();

        // The first read failed: the error shows, and no "Loading…" stands in for the list.
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("the bridge is down", cut.Markup);
            Assert.DoesNotContain("Loading…", cut.Markup);
        });

        // A reload that succeeds brings the list, and the error goes with it.
        cut.Render(parameters => parameters.Add(p => p.ReloadToken, 1));
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("docs", cut.Markup);
            Assert.DoesNotContain("the bridge is down", cut.Markup);
        });
    }

    [TestMethod]
    public async Task AMaskedUrlQueryOnlyAppliesToTheOriginalUrl()
    {
        _handler.Responder = request =>
            request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/servers"
                ? Json("""
                    {"mcp":[{"name":"keys","source":"user","settings":{"Url":"https://keys.test/mcp?••••••"},"status":null}],
                     "a2a":[]}
                    """)
                : null;
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("keys", cut.Markup));

        await cut.Find("button[aria-label='Edit MCP server keys']").ClickAsync();

        // The field holds the masked URL, with the hint under it saying why it is hidden.
        cut.WaitForAssertion(() =>
        {
            Assert.AreEqual("https://keys.test/mcp?••••••", cut.Find("#rb-server-url").GetAttribute("value"));
            Assert.Contains("The query is hidden because it may hold a key; leave it as is to keep it.", cut.Markup);
        });

        // A changed base refuses: the mask's key only applies to the URL it was read from.
        await cut.Find("#rb-server-url").InputAsync("https://other.test/mcp?••••••");
        await Button(cut, "Save").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("type the URL's query again: it held a key that only applies to the original URL", cut.Markup));
        Assert.AreEqual(0, _handler.Requests.Count(r => r.Method == HttpMethod.Put));

        // The same base goes: the mask comes back as it is, and the bridge keeps the key behind it.
        await cut.Find("#rb-server-url").InputAsync("https://keys.test/mcp?••••••");
        await Button(cut, "Save").ClickAsync();
        cut.WaitForAssertion(() =>
        {
            var put = _handler.Of(HttpMethod.Put, "/servers/mcp/keys").Single();
            var settings = JsonNode.Parse(put.Body!)!.AsObject();
            Assert.AreEqual("https://keys.test/mcp?••••••", settings["Url"]?.GetValue<string>());
        });
    }

    [TestMethod]
    public async Task ANewServerRefusesAMaskedUrlQuery()
    {
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("Add MCP server", cut.Markup));

        await Button(cut, "Add MCP server").ClickAsync();
        await cut.Find("#rb-server-name").InputAsync("fresh");
        await cut.Find("#rb-server-url").InputAsync("https://fresh.test/mcp?••••••");
        await Button(cut, "Save").ClickAsync();

        // A new server has no original URL for the mask to apply to: refused, not stored as the query.
        cut.WaitForAssertion(() => Assert.Contains("type the URL's query again: it held a key that only applies to the original URL", cut.Markup));
        Assert.AreEqual(0, _handler.Requests.Count(r => r.Method == HttpMethod.Put));
    }

    [TestMethod]
    public async Task ADocumentForAnotherNameIsRefusedWhileEditing()
    {
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("docs", cut.Markup));

        await cut.Find("button[aria-label='Edit MCP server docs']").ClickAsync();
        await Button(cut, "Advanced (JSON)").ClickAsync();

        // A whole document for another server: the box keeps it, with the message under it.
        await cut.Find("#rb-server-json").InputAsync("""{"mcpServers":{"other":{"url":"https://other.test/mcp","type":"http"}}}""");
        await Button(cut, "Back to the form").ClickAsync();
        cut.WaitForAssertion(() =>
        {
            Assert.IsNotNull(cut.Find("#rb-server-json"));
            Assert.Contains("this document is for the server 'other', not 'docs'", cut.Markup);
        });

        // Saving refuses it too, and nothing goes to the Host.
        await Button(cut, "Save").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("this document is for the server 'other', not 'docs'", cut.Markup));
        Assert.AreEqual(0, _handler.Requests.Count(r => r.Method == HttpMethod.Put));

        // The same name in another case is this server's: the document goes in.
        await cut.Find("#rb-server-json").InputAsync("""{"mcpServers":{"DOCS":{"url":"https://other.test/mcp","type":"http"}}}""");
        await Button(cut, "Back to the form").ClickAsync();
        cut.WaitForAssertion(() => Assert.IsEmpty(cut.FindAll("#rb-server-json")));
        await Button(cut, "Save").ClickAsync();
        cut.WaitForAssertion(() =>
        {
            var put = _handler.Of(HttpMethod.Put, "/servers/mcp/docs").Single();
            var settings = JsonNode.Parse(put.Body!)!.AsObject();
            Assert.AreEqual("https://other.test/mcp", settings["Url"]?.GetValue<string>());
        });
    }

    [TestMethod]
    public async Task ANonStringHeaderValueIsRefused()
    {
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("Add MCP server", cut.Markup));

        await Button(cut, "Add MCP server").ClickAsync();
        await Button(cut, "Advanced (JSON)").ClickAsync();

        // The standard entry's lower-case headers: refused, not turned into "".
        await cut.Find("#rb-server-json").InputAsync("""{"url":"https://x.test/mcp","headers":{"Authorization":42}}""");
        await Button(cut, "Back to the form").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("the header 'Authorization' must be a string", cut.Markup));

        // The bridge's own shape is refused too — that is the one that used to slip through as "".
        await cut.Find("#rb-server-json").InputAsync("""{"Url":"https://x.test/mcp","Headers":{"Authorization":42}}""");
        await Button(cut, "Back to the form").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("the header 'Authorization' must be a string", cut.Markup));

        // Saving refuses it too.
        await Button(cut, "Save").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("the header 'Authorization' must be a string", cut.Markup));
        Assert.AreEqual(0, _handler.Requests.Count(r => r.Method == HttpMethod.Put));
    }

    [TestMethod]
    public async Task TimeoutsOutsideTheirRangeAreRefused()
    {
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("Add MCP server", cut.Markup));

        await Button(cut, "Add MCP server").ClickAsync();
        await cut.Find("#rb-server-name").InputAsync("timed");
        await cut.Find("#rb-server-url").InputAsync("https://timed.test/mcp");
        await cut.Find("#rb-server-timeout").InputAsync("0");
        await Button(cut, "Save").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("The timeout must be at least 1 second.", cut.Markup));

        await cut.Find("#rb-server-timeout").InputAsync("60");
        await cut.Find("#rb-server-task-timeout").InputAsync("-5");
        await Button(cut, "Save").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("The task timeout cannot be negative.", cut.Markup));
        Assert.AreEqual(0, _handler.Requests.Count(r => r.Method == HttpMethod.Put));

        // The A2A form has the same fields, and the same refusal.
        await Button(cut, "Cancel").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("Add A2A agent", cut.Markup));
        await Button(cut, "Add A2A agent").ClickAsync();
        await cut.Find("#rb-server-name").InputAsync("timed-agent");
        await cut.Find("#rb-server-url").InputAsync("https://agent.test");
        await cut.Find("#rb-server-task-timeout").InputAsync("-1");
        await Button(cut, "Save").ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("The task timeout cannot be negative.", cut.Markup));
        Assert.AreEqual(0, _handler.Requests.Count(r => r.Method == HttpMethod.Put));
    }

    [TestMethod]
    public async Task EscapeAsksBeforeDiscardingChanges()
    {
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("Add MCP server", cut.Markup));

        await Button(cut, "Add MCP server").ClickAsync();
        cut.WaitForAssertion(() => Assert.IsNotNull(cut.Find("#rb-server-editor")));
        await cut.Find("#rb-server-name").InputAsync("half-typed");

        // Escape stays put and asks instead of closing.
        await cut.Find("#rb-server-editor").KeyDownAsync(Key.Escape);
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Discard changes?", cut.Markup);
            Assert.IsNotNull(cut.Find("#rb-server-editor"));
        });

        // No keeps it open, asking no more.
        await Button(cut, "No").ClickAsync();
        cut.WaitForAssertion(() => Assert.DoesNotContain("Discard changes?", cut.Markup));
        Assert.IsNotNull(cut.Find("#rb-server-editor"));

        // Escape asks again, and Yes closes — without saving anything.
        await cut.Find("#rb-server-editor").KeyDownAsync(Key.Escape);
        cut.WaitForAssertion(() => Assert.Contains("Discard changes?", cut.Markup));
        await Button(cut, "Yes").ClickAsync();
        cut.WaitForAssertion(() => Assert.DoesNotContain("rb-server-editor", cut.Markup));
        Assert.AreEqual(0, _handler.Requests.Count(r => r.Method == HttpMethod.Put));
    }

    [TestMethod]
    public async Task EscapeAsksWhenTheFormChangeCameIntoTheJsonBox()
    {
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("Add MCP server", cut.Markup));

        await Button(cut, "Add MCP server").ClickAsync();
        await cut.Find("#rb-server-name").InputAsync("half-typed");
        await Button(cut, "Advanced (JSON)").ClickAsync();

        // The box is as generated, but the form's change came with it: Escape still asks.
        await cut.Find("#rb-server-editor").KeyDownAsync(Key.Escape);
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Discard changes?", cut.Markup);
            Assert.IsNotNull(cut.Find("#rb-server-editor"));
        });
    }

    [TestMethod]
    public async Task EscapeFromTheJsonBoxIsTheBoxesOwn()
    {
        var cut = _ctx.Render<ServersPanel>();
        cut.WaitForAssertion(() => Assert.Contains("Add MCP server", cut.Markup));

        await Button(cut, "Add MCP server").ClickAsync();
        await Button(cut, "Advanced (JSON)").ClickAsync();
        cut.WaitForAssertion(() => Assert.IsNotNull(cut.Find("#rb-server-json")));

        await cut.Find("#rb-server-json").KeyDownAsync(Key.Escape);

        // The box keeps its own Escape: the editor and the box are still here.
        cut.WaitForAssertion(() =>
        {
            Assert.IsNotNull(cut.Find("#rb-server-json"));
            Assert.IsNotNull(cut.Find("#rb-server-editor"));
        });
    }

    /// <summary>A button by its text, however the markup wraps it.</summary>
    private static IElement Button<T>(IRenderedComponent<T> cut, string text) where T : IComponent =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == text);

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    /// <summary>A failure the Host's reason comes out of, as the bridge's problems carry one.</summary>
    private static HttpResponseMessage Fail(string error) => new(HttpStatusCode.ServiceUnavailable)
    {
        Content = new StringContent($"{{\"error\":\"{error}\"}}", Encoding.UTF8, "application/json"),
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
