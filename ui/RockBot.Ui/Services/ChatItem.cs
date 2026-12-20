using System.Text;

namespace RockBot.Ui.Services;

/// <summary>What a transcript entry is: a message, a tool call, an event, or a note about the
/// run. Simple view draws the messages and the notes; Detailed also draws the tool calls and the
/// events (<see cref="ChatVisibility"/>).</summary>
public enum ItemKind { User, Assistant, Tool, Event, Notice, Error }

/// <summary>One entry of the transcript: a message, a tool call, or a note about the run.</summary>
public sealed class Item(ItemKind kind, DateTimeOffset at)
{
    public ItemKind Kind { get; } = kind;
    public DateTimeOffset At { get; } = at;
    public StringBuilder Text { get; } = new();
    public string? Id { get; init; }
    public string? ToolName { get; init; }
    public StringBuilder Args { get; } = new();
    public string? Result { get; set; }

    /// <summary>Set when the message is an event the session took, not the user's words.</summary>
    public EventMessage? Event { get; init; }

    /// <summary>Set when the item was added as part of a run this page streamed: the Save
    /// button waits for the run's end on those, so a half-finished reply is not saved.</summary>
    public bool FromRun { get; set; }

    private int _renderedLength = -1;
    private string _html = "";

    /// <summary>The text as sanitized HTML, rendered again only when the text has grown.</summary>
    public string Html()
    {
        if (_renderedLength != Text.Length)
        {
            _html = SafeMarkdownRenderer.RenderSafe(Text.ToString());
            LinkedPages = SafeMarkdownRenderer.LinkedPages(_html);
            _renderedLength = Text.Length;
        }
        return _html;
    }

    /// <summary>The workspace pages the text links to; current after <see cref="Html"/>.</summary>
    public IReadOnlyList<string> LinkedPages { get; private set; } = [];
}