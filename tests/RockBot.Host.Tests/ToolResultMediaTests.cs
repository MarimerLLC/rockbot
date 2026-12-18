using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Kernel;
using RockBot.Kernel.Tests;

namespace RockBot.Host.Tests;

/// <summary>What an OpenAI-compatible alias is sent when a tool result carries a file to look at.</summary>
[TestClass]
public sealed class ToolResultMediaTests
{
    private static readonly byte[] Picture = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [TestMethod]
    public void TheFileGoesInAUserMessageRightAfterTheResult()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "look at the chart"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "read", new Dictionary<string, object?> { ["path"] = "inbox/chart.png" })]),
            new(ChatRole.Tool, [Result("c1", "[image inbox/chart.png, PNG, attached]")]),
            new(ChatRole.Assistant, "Red on the left."),
        };

        var prepared = ToolResultMediaChatClient.Prepare(messages);

        Assert.HasCount(5, prepared);
        Assert.AreEqual(ChatRole.Tool, prepared[2].Role);
        Assert.AreEqual("[image inbox/chart.png, PNG, attached]", prepared[2].Contents.OfType<FunctionResultContent>().Single().Result);
        Assert.AreEqual(ChatRole.User, prepared[3].Role);
        var file = prepared[3].Contents.OfType<DataContent>().Single();
        Assert.AreEqual("image/png", file.MediaType);
        CollectionAssert.AreEqual(Picture, file.Data.ToArray());
        Assert.AreEqual(ChatRole.Assistant, prepared[4].Role, "everything after it keeps its place");
    }

    [TestMethod]
    public void AResultWithNoFile_IsSentAsItWas()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent("c1", "     1\thello")]),
        };

        Assert.AreSame(messages, ToolResultMediaChatClient.Prepare(messages));
    }

    [TestMethod]
    public void AListOfTextWithNoFile_IsFlattenedToItsText()
    {
        // The kernel builds a result of parts for a model that cannot be shown the file; the API
        // takes the text, not a list it would serialize as JSON.
        var messages = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent("c1",
                new AIContent[] { new TextContent("[image inbox/chart.png, PNG, attached]"), new TextContent("(no image for you)") })]),
        };

        var prepared = ToolResultMediaChatClient.Prepare(messages);

        Assert.HasCount(1, prepared);
        var result = prepared[0].Contents.OfType<FunctionResultContent>().Single();
        Assert.IsInstanceOfType<string>(result.Result);
        Assert.AreEqual("[image inbox/chart.png, PNG, attached] (no image for you)", result.Result);
    }

    [TestMethod]
    public void AListOfOneTextWithNoFile_IsFlattenedToItsText()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.Tool, [new FunctionResultContent("c1", (AIContent)new TextContent("just text"))]),
        };

        var prepared = ToolResultMediaChatClient.Prepare(messages);

        Assert.HasCount(1, prepared);
        Assert.AreEqual("just text", prepared[0].Contents.OfType<FunctionResultContent>().Single().Result);
    }

    [TestMethod]
    public void SeveralResults_KeepTheirOrder_EachWithItsOwnFile()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.Tool, [Result("c1", "first")]),
            new(ChatRole.Tool, [new FunctionResultContent("c2", "second")]),
        };

        var prepared = ToolResultMediaChatClient.Prepare(messages);

        Assert.HasCount(3, prepared);
        CollectionAssert.AreEqual(new[] { "tool", "user", "tool" }, prepared.Select(m => m.Role.Value).ToArray());
        Assert.AreEqual("second", prepared[2].Contents.OfType<FunctionResultContent>().Single().Result);
    }

    [TestMethod]
    public async Task TheClientSendsTheShapedMessages_StreamingAndWhole()
    {
        var inner = new ScriptedChatClient().ReplyText("ok").ReplyText("ok");
        var client = new ToolResultMediaChatClient(inner);
        var messages = new List<ChatMessage> { new(ChatRole.Tool, [Result("c1", "look")]) };

        await client.GetResponseAsync(messages);
        await foreach (var _ in client.GetStreamingResponseAsync(messages))
        {
        }

        Assert.HasCount(2, inner.Requests);
        Assert.HasCount(2, inner.Requests[0]);
        Assert.HasCount(2, inner.Requests[1], "streaming is shaped the same as a whole call");
    }

    [TestMethod]
    public void WhatAModelCanLookAt_ComesFromTheProvider_ByDefault()
    {
        var settings = new ModelSettings();

        Assert.AreEqual(ModelInputs.Images | ModelInputs.Pdfs, ModelConfiguration.Inputs("Anthropic", settings));
        Assert.AreEqual(ModelInputs.None, ModelConfiguration.Inputs("OpenAICompatible", settings));
        Assert.AreEqual(ModelInputs.Images, ModelConfiguration.Inputs("OpenAICompatible", new ModelSettings { Images = true }));
        Assert.AreEqual(ModelInputs.Images, ModelConfiguration.Inputs("Anthropic", new ModelSettings { Pdfs = false }));
    }

    [TestMethod]
    public void TheCatalogCarriesWhatEachAliasCanLookAt()
    {
        var catalog = ModelConfiguration.Build(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bridge:Url"] = "http://bridge:8080",
            ["Bridge:Token"] = "host-token",
            ["Models:strong:Provider"] = "Anthropic",
            ["Models:strong:ModelId"] = "claude-test",
            ["Models:local:Provider"] = "OpenAICompatible",
            ["Models:local:ModelId"] = "local-test",
            ["Models:local:Images"] = "true",
        }).Build(), NullLogger.Instance);

        Assert.AreEqual(ModelInputs.Images | ModelInputs.Pdfs, catalog.Find("strong")?.Inputs);
        Assert.AreEqual(ModelInputs.Images, catalog.Find("local")?.Inputs);
    }

    /// <summary>A result whose text and file travel together, as the kernel builds one for the prompt.</summary>
    private static AIContent Result(string callId, string text) =>
        new FunctionResultContent(callId, new AIContent[] { new TextContent(text), new DataContent(Picture, "image/png") });

}
