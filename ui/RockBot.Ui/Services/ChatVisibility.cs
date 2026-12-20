namespace RockBot.Ui.Services;

/// <summary>
/// Which parts of the transcript a front end draws at a detail level, as v1's
/// ChatVisibility does (Ported from MarimerLLC/rockbot src/RockBot.UserProxy.ChatState/ChatVisibility.cs
/// at ff6c5cc, trimmed to v2's transcript). The level filters rendering only: the transcript holds
/// everything either way. Simple leaves the agent's working detail out — the tool cards and the
/// event lines — and shows what is meant for the person: their messages, the agent's replies, the
/// run's notes and errors. Detailed shows everything.
/// </summary>
public static class ChatVisibility
{
    /// <summary>The transcript as drawn at <paramref name="detailed"/>, in order. A null transcript
    /// draws nothing; Detailed draws every item.</summary>
    public static IReadOnlyList<Item> Visible(IReadOnlyList<Item>? items, bool detailed)
    {
        if (items is null || detailed)
            return items ?? [];
        var visible = new List<Item>(items.Count);
        foreach (var item in items)
        {
            if (item.Kind is not (ItemKind.Tool or ItemKind.Event))
                visible.Add(item);
        }
        return visible;
    }
}