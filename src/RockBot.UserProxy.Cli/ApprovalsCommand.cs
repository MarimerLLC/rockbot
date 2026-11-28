using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;
using Spectre.Console.Cli;

namespace RockBot.UserProxy.Cli;

/// <summary>
/// <c>rockbot approvals list|approve|reject</c> (#871): tool calls the agent's consequential-action
/// gate held for the user's approval. Approving runs the stored call exactly as queued; the result
/// arrives as a reply in the action's own session, or in <c>--session</c> for actions from scheduled,
/// patrol or A2A runs.
/// </summary>
internal static class ApprovalsCommand
{
    /// <summary>Shared host setup and error handling: 0 ok, 1 error, 2 timeout, 130 cancelled.</summary>
    internal static async Task<int> RunAsync(CommonSettings settings, Func<UserProxyService, CancellationToken, Task<int>> body)
    {
        using var host = HostFactory.Build(settings, useRichFrontend: false);
        await host.StartAsync();
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += onCancel;
        try
        {
            return await body(host.Services.GetRequiredService<UserProxyService>(), cts.Token);
        }
        catch (OperationCanceledException)
        {
            AnsiConsole.MarkupLine("[yellow]Cancelled.[/]");
            return 130;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Unexpected error:[/] {ex.Message.EscapeMarkup()}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            await host.StopAsync();
        }
    }

    /// <summary>The pending action with <paramref name="id"/>, or an exit code when there is none.</summary>
    internal static async Task<(PendingActionNotice? Action, int ExitCode)> FindPendingAsync(
        UserProxyService proxy, string id, CancellationToken ct)
    {
        var list = await proxy.ListPendingActionsAsync(includeSettled: true, cancellationToken: ct);
        if (list is null)
        {
            AnsiConsole.MarkupLine("[red]The agent did not respond before the timeout.[/]");
            return (null, 2);
        }
        var action = list.Actions.FirstOrDefault(a => string.Equals(a.ActionId, id.Trim(), StringComparison.OrdinalIgnoreCase));
        if (action is null)
        {
            AnsiConsole.MarkupLine($"[red]No pending action '{id.EscapeMarkup()}'.[/] Run [bold]rockbot approvals list[/].");
            return (null, 1);
        }
        if (action.State != PendingActionState.Pending)
        {
            AnsiConsole.MarkupLine($"[yellow]{action.ActionId.EscapeMarkup()} is already {action.State.EscapeMarkup()}.[/]");
            return (null, 1);
        }
        return (action, 0);
    }

    internal static async Task<int> DecideAsync(UserProxyService proxy, CommonSettings settings, string id, bool approve,
        string? reason, CancellationToken ct)
    {
        var (action, exit) = await FindPendingAsync(proxy, id, ct);
        if (action is null) return exit;

        // The agent accepts a decision on a conversation's action only from that conversation. The
        // CLI talks to the bus directly with the operator's credentials (it can already send in any
        // --session), so it decides in the action's own conversation; a background run's action,
        // which has none, reports in --session.
        await proxy.SendActionDecisionAsync(new PendingActionDecision
        {
            ActionId = action.ActionId,
            Approve = approve,
            Reason = reason,
            SessionId = action.SessionId ?? settings.EffectiveSessionId,
            UserId = settings.EffectiveUserId,
        }, ct);

        var replyIn = action.SessionId ?? settings.EffectiveSessionId;
        AnsiConsole.MarkupLine(approve
            ? $"[green]Approved[/] {action.ActionId.EscapeMarkup()}: {action.Summary.EscapeMarkup()}. The result will arrive in session '{replyIn.EscapeMarkup()}'."
            : $"[yellow]Rejected[/] {action.ActionId.EscapeMarkup()}: {action.Summary.EscapeMarkup()}.");
        return 0;
    }
}

/// <summary><c>rockbot approvals list</c>.</summary>
internal sealed class ApprovalsListCommand : AsyncCommand<ApprovalsListCommand.Settings>
{
    public sealed class Settings : CommonSettings
    {
        [CommandOption("--all")]
        [Description("Also show actions settled in the last day (approved, rejected, expired…).")]
        public bool All { get; init; }
    }

    public override Task<int> ExecuteAsync(CommandContext context, Settings settings) =>
        ApprovalsCommand.RunAsync(settings, async (proxy, ct) =>
        {
            var list = await proxy.ListPendingActionsAsync(settings.All, cancellationToken: ct);
            if (list is null)
            {
                AnsiConsole.MarkupLine("[red]The agent did not respond before the timeout.[/]");
                return 2;
            }
            if (list.Actions.Count == 0)
            {
                AnsiConsole.MarkupLine(settings.All ? "No actions in the last day." : "Nothing is waiting for approval.");
                return 0;
            }

            var table = new Table().AddColumns("Id", "State", "Action", "From", "Expires");
            foreach (var a in list.Actions)
            {
                table.AddRow(
                    a.ActionId.EscapeMarkup(),
                    a.State.EscapeMarkup(),
                    a.Summary.EscapeMarkup(),
                    (a.SessionId is null ? a.Origin ?? "" : $"{a.Origin} ({a.SessionId})").EscapeMarkup(),
                    a.State == PendingActionState.Pending ? a.ExpiresAt.ToLocalTime().ToString("g") : "");
            }
            AnsiConsole.Write(table);
            return 0;
        });
}

/// <summary><c>rockbot approvals approve &lt;ID&gt;</c>.</summary>
internal sealed class ApprovalsApproveCommand : AsyncCommand<ApprovalsApproveCommand.Settings>
{
    public sealed class Settings : CommonSettings
    {
        [CommandArgument(0, "<ID>")]
        [Description("The approval id from 'rockbot approvals list'.")]
        public string Id { get; init; } = "";
    }

    public override Task<int> ExecuteAsync(CommandContext context, Settings settings) =>
        ApprovalsCommand.RunAsync(settings, (proxy, ct) =>
            ApprovalsCommand.DecideAsync(proxy, settings, settings.Id, approve: true, reason: null, ct));
}

/// <summary><c>rockbot approvals reject &lt;ID&gt; [--reason TEXT]</c>.</summary>
internal sealed class ApprovalsRejectCommand : AsyncCommand<ApprovalsRejectCommand.Settings>
{
    public sealed class Settings : CommonSettings
    {
        [CommandArgument(0, "<ID>")]
        [Description("The approval id from 'rockbot approvals list'.")]
        public string Id { get; init; } = "";

        [CommandOption("--reason <TEXT>")]
        [Description("Why, for the agent and the audit log.")]
        public string? Reason { get; init; }
    }

    public override Task<int> ExecuteAsync(CommandContext context, Settings settings) =>
        ApprovalsCommand.RunAsync(settings, (proxy, ct) =>
            ApprovalsCommand.DecideAsync(proxy, settings, settings.Id, approve: false, settings.Reason, ct));
}
