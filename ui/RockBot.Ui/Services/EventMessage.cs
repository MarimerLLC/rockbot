namespace RockBot.Ui.Services;

/// <summary>
/// A user message that isn't the user's words: an event the session took, stored as
/// <c>[Event: kind]</c> followed by its text (the plain client shows it folded, not as a bubble).
/// </summary>
public sealed record EventMessage(string Kind, string Body)
{
    /// <summary>
    /// Splits <c>"[Event: kind]\nbody"</c> into its kind and body — one optional newline after the
    /// bracket, as the plain client's regex does — or null when the text isn't an event message.
    /// </summary>
    public static EventMessage? Parse(string text)
    {
        const string prefix = "[Event: ";
        if (!text.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        var end = text.IndexOf(']', prefix.Length);
        if (end < 0)
            return null;
        var kind = text[prefix.Length..end];
        if (kind.Length == 0)
            return null;
        var bodyStart = end + 1;
        if (bodyStart < text.Length && text[bodyStart] == '\n')
            bodyStart++;
        return new EventMessage(kind, text[bodyStart..]);
    }
}
