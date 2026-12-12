using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;

namespace MiniRockBot.TestMcp;

/// <summary>
/// Polls for checklist item 9: the agent creates one, people vote (<c>POST /fixture/poll/{n}/vote</c>
/// with <c>Name:option</c>, as the scenario runner does), and its status is a watchable resource,
/// <c>fixture://watch/poll-{n}</c>, that says who is still to vote and, at the end, the result.
/// </summary>
public sealed class Polls(WatchableResources watches)
{
    private sealed record Poll(string Title, IReadOnlyList<string> Options, IReadOnlyList<string> Voters, Dictionary<string, string> Votes);

    private readonly Lock _gate = new();
    private readonly List<Poll> _polls = [];

    public string Create(string title, IReadOnlyList<string> options, IReadOnlyList<string> voters)
    {
        lock (_gate)
        {
            _polls.Add(new Poll(title, options, voters, new(StringComparer.OrdinalIgnoreCase)));
            var number = _polls.Count;
            watches.Set($"poll-{number}", Status(_polls[^1]));
            return $"poll-{number}";
        }
    }

    /// <summary>Records <c>Name:option</c>; false when there is no such poll, voter or option.</summary>
    public bool Vote(int number, string vote)
    {
        var parts = vote.Split(':', 2, StringSplitOptions.TrimEntries);
        lock (_gate)
        {
            if (number < 1 || number > _polls.Count || parts.Length != 2)
                return false;
            var poll = _polls[number - 1];
            var voter = poll.Voters.FirstOrDefault(v => string.Equals(v, parts[0], StringComparison.OrdinalIgnoreCase));
            var option = poll.Options.FirstOrDefault(o => string.Equals(o, parts[1], StringComparison.OrdinalIgnoreCase));
            if (voter is null || option is null)
                return false;
            poll.Votes[voter] = option;
            watches.Set($"poll-{number}", Status(poll));
            return true;
        }
    }

    private static string Status(Poll poll)
    {
        var text = new StringBuilder($"Poll: {poll.Title}\nOptions: {string.Join(", ", poll.Options)}\n");
        text.Append("Votes: ").AppendLine(poll.Votes.Count == 0 ? "none yet" : string.Join("; ", poll.Votes.Select(v => $"{v.Key}: {v.Value}")));
        var waiting = poll.Voters.Where(v => !poll.Votes.ContainsKey(v)).ToList();
        if (waiting.Count > 0)
            return text.Append("Still to vote: ").Append(string.Join(", ", waiting)).ToString();
        var tally = poll.Options.Select(o => (Option: o, Count: poll.Votes.Values.Count(v => v == o))).OrderByDescending(t => t.Count).ToList();
        return text.Append("Everyone has voted. Result: ").Append(string.Join(", ", tally.Select(t => $"{t.Option} {t.Count}"))).ToString();
    }
}

[McpServerToolType]
public sealed class PollTools(Polls polls)
{
    [McpServerTool(Name = "create_poll", Destructive = false),
     Description("Create a poll and invite the voters. Returns its id; its status is the resource fixture://watch/{id}, which changes as people vote.")]
    public string CreatePoll(
        [Description("What the poll is about.")] string title,
        [Description("The choices.")] string[] options,
        [Description("Who votes (first names).")] string[] voters)
    {
        var id = polls.Create(title, options, voters);
        return $"Created {id} and invited {string.Join(", ", voters)}. Its status: fixture://watch/{id}.";
    }
}
