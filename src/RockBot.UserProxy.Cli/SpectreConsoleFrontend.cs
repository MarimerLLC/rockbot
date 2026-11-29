using Spectre.Console;

namespace RockBot.UserProxy.Cli;

/// <summary>
/// Spectre.Console implementation of <see cref="IUserFrontend"/>.
/// Renders agent replies as panels and errors as red markup.
/// </summary>
/// <param name="viewingSessionId">The CLI's <c>--session</c>; null treats each reply as in its own session.</param>
internal sealed class SpectreConsoleFrontend(string? viewingSessionId = null) : IUserFrontend
{
    public Task DisplayReplyAsync(AgentReply reply, CancellationToken cancellationToken = default)
    {
        var anchor = ReplyOriginFormatter.RenderAnchor(
            reply.Origin, reply.Source, reply.SessionId, currentChannel: "cli", viewingSessionId, DateTimeOffset.UtcNow);
        if (anchor is not null)
            AnsiConsole.MarkupLine($"[dim]{Markup.Escape(anchor)}[/]");

        var panel = new Panel(SpectreMarkupConverter.ToSpectreMarkup(reply.Content))
        {
            Header = new PanelHeader(Markup.Escape(reply.AgentName)),
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.Blue)
        };

        AnsiConsole.Write(panel);

        // The terminal can't render binary attachments — show a dim placeholder line per
        // attachment so the user knows one was produced (and its filename / type).
        if (reply.Attachments is { Count: > 0 })
        {
            foreach (var att in reply.Attachments)
                AnsiConsole.MarkupLine($"[dim]{Markup.Escape(AttachmentPlaceholder.Render(att))}[/]");
        }
        return Task.CompletedTask;
    }

    public Task DisplayStatusAsync(AgentReply reply, CancellationToken cancellationToken = default)
    {
        // Render ephemeral progress as a single dim line rather than a panel,
        // so unsolicited subagent / A2A progress doesn't stack as bubbles.
        AnsiConsole.MarkupLine(
            $"[dim italic]{Markup.Escape(reply.AgentName)}: {SpectreMarkupConverter.ToSpectreMarkup(reply.Content)}[/]");
        return Task.CompletedTask;
    }

    public Task DisplayErrorAsync(string message, CancellationToken cancellationToken = default)
    {
        AnsiConsole.MarkupLine($"[red]Error:[/] {Markup.Escape(message)}");
        return Task.CompletedTask;
    }

    // #871: one line when a call is queued for approval; the agent's reply says the rest.
    public Task OnPendingActionAsync(PendingActionNotice notice, CancellationToken cancellationToken = default)
    {
        if (notice is { State: PendingActionState.Pending, AnswersSession: null } && PlainConsoleFrontend.IsForThisSession(notice, viewingSessionId))
            AnsiConsole.MarkupLine($"[yellow]Approval needed[/] {Markup.Escape(notice.ActionId)}: {Markup.Escape(notice.Summary)} — run [bold]rockbot approvals approve {Markup.Escape(notice.ActionId)}[/] (add [bold]--edit[/] to change it first) or [bold]reject[/].");
        return Task.CompletedTask;
    }
}
