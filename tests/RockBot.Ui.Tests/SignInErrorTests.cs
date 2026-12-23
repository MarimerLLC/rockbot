using Bunit;
using RockBot.Ui.Components;
using RockBot.Ui.Services;

namespace RockBot.Ui.Tests;

/// <summary>
/// A failed sign-in's reason reaches the page twice, as the start's error and as the server's own
/// message in the list. The banner and the operations panel say it once.
/// </summary>
[TestClass]
public sealed class SignInErrorTests
{
    private const string Reason = "The sign-in failed: registration was refused.";

    private static int Count(string markup, string text) => markup.Split(text).Length - 1;

    private static async Task<string> BannerAsync(McpSignInServer server, string error)
    {
        await using var ctx = new BunitContext();
        return ctx.Render<McpSignInBanner>(p => p
            .Add(b => b.Servers, [server])
            .Add(b => b.Errors, new Dictionary<string, string> { [server.Name] = error })).Markup;
    }

    private static async Task<string> PanelAsync(McpSignInServer server, string error)
    {
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        return ctx.Render<OperationsPanel>(p => p
            .Add(o => o.SignInServers, [server])
            .Add(o => o.SignInErrors, new Dictionary<string, string> { [server.Name] = error })).Markup;
    }

    [TestMethod]
    public async Task AFailureTheServersMessageAlreadySays_IsShownOnce()
    {
        var server = new McpSignInServer("notes", "sign-in-required", false, Reason);

        Assert.AreEqual(1, Count(await BannerAsync(server, Reason), Reason), "the banner");
        Assert.AreEqual(1, Count(await PanelAsync(server, Reason), Reason), "the operations panel");
    }

    [TestMethod]
    public async Task ADifferentError_IsShownBesideTheServersMessage()
    {
        var server = new McpSignInServer("notes", "sign-in-required", false, Reason);

        foreach (var markup in new[] { await BannerAsync(server, "The Host is away."), await PanelAsync(server, "The Host is away.") })
        {
            Assert.AreEqual(1, Count(markup, Reason));
            Assert.AreEqual(1, Count(markup, "The Host is away."));
        }
    }

    [TestMethod]
    public async Task AnErrorTheBannersLineDoesNotSay_IsStillShown()
    {
        // No message to repeat, and a pending server's message, which the banner doesn't show.
        Assert.AreEqual(1, Count(await BannerAsync(new("notes", "sign-in-required", false, null), Reason), Reason));
        Assert.AreEqual(1, Count(await BannerAsync(new("notes", "pending", false, Reason), Reason), Reason));
    }
}
