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

    /// <summary>
    /// Approve with edits (#879): <paramref name="argumentsText"/> from <c>--args</c>, or the
    /// action's editable arguments opened in the user's editor (<c>--edit</c>). Unlike a plain
    /// approval it waits for the agent's answer, so an edit that doesn't fit the tool is reported
    /// here: 0 approved, 1 refused or no longer open, 2 no answer in time.
    /// </summary>
    internal static async Task<int> ApproveEditedAsync(UserProxyService proxy, CommonSettings settings, string id,
        string? argumentsText, bool openEditor, CancellationToken ct)
    {
        var (action, exit) = await FindPendingAsync(proxy, id, ct);
        if (action is null) return exit;
        if (string.IsNullOrEmpty(action.EditableArguments))
        {
            AnsiConsole.MarkupLine($"[red]{action.ActionId.EscapeMarkup()} can't be edited[/] (its arguments are too large or not a JSON object). Approve it as queued, or reject it.");
            return 1;
        }

        if (openEditor)
        {
            (argumentsText, var editorError) = await ApprovalEdits.EditInEditorAsync(action.EditableArguments, ct);
            if (argumentsText is null)
            {
                AnsiConsole.MarkupLine($"[red]{editorError.EscapeMarkup()}[/]");
                return 1;
            }
        }

        var edited = ApprovalEdits.TryNormalize(argumentsText, out var error);
        if (edited is null)
        {
            AnsiConsole.MarkupLine($"[red]Not sent:[/] {error.EscapeMarkup()}");
            return 1;
        }
        if (ApprovalEdits.Same(edited, action.EditableArguments))
        {
            // Leaving the editor without a change is how the user backs out of --edit, as with an
            // empty commit message: nothing is approved.
            if (openEditor)
            {
                AnsiConsole.MarkupLine($"[yellow]No changes; nothing was sent.[/] {action.ActionId.EscapeMarkup()} is still waiting for your decision.");
                return 1;
            }
            AnsiConsole.MarkupLine("[yellow]No changes;[/] approving it as queued.");
            return await DecideAsync(proxy, settings, id, approve: true, reason: null, ct);
        }

        var session = action.SessionId ?? settings.EffectiveSessionId;
        var answer = new TaskCompletionSource<(ApprovalEdits.Outcome, PendingActionNotice)>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnNotice(PendingActionNotice notice)
        {
            var outcome = ApprovalEdits.Classify(notice, action.ActionId, session, settings.EffectiveUserId);
            if (outcome != ApprovalEdits.Outcome.None)
                answer.TrySetResult((outcome, notice));
        }

        proxy.PendingActionNoticed += OnNotice;
        try
        {
            await proxy.SendActionDecisionAsync(new PendingActionDecision
            {
                ActionId = action.ActionId,
                Approve = true,
                ArgumentsJson = edited,
                SessionId = session,
                UserId = settings.EffectiveUserId,
            }, ct);

            var wait = TimeSpan.FromSeconds(settings.TimeoutSeconds is > 0 ? settings.TimeoutSeconds.Value : 30);
            (ApprovalEdits.Outcome Outcome, PendingActionNotice Notice) result;
            try
            {
                result = await answer.Task.WaitAsync(wait, ct);
            }
            catch (TimeoutException)
            {
                AnsiConsole.MarkupLine($"[yellow]Sent the edited approval of {action.ActionId.EscapeMarkup()}, but the agent did not answer within {wait.TotalSeconds:0}s.[/] Check [bold]rockbot approvals list --all[/].");
                return 2;
            }

            switch (result.Outcome)
            {
                case ApprovalEdits.Outcome.Approved:
                    AnsiConsole.MarkupLine($"[green]Approved with your edits[/] {action.ActionId.EscapeMarkup()}: {(result.Notice.EditSummary ?? result.Notice.Summary).EscapeMarkup()}. The result will arrive in session '{session.EscapeMarkup()}'.");
                    return 0;
                case ApprovalEdits.Outcome.EditRefused:
                    AnsiConsole.MarkupLine($"[red]Not approved:[/] {result.Notice.EditError.EscapeMarkup()} It is still waiting for your decision.");
                    return 1;
                default:
                    AnsiConsole.MarkupLine($"[yellow]{action.ActionId.EscapeMarkup()} is no longer open.[/] {(result.Notice.Message ?? "").EscapeMarkup()}");
                    return 1;
            }
        }
        finally
        {
            proxy.PendingActionNoticed -= OnNotice;
        }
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

/// <summary><c>rockbot approvals approve &lt;ID&gt; [--args JSON | --edit]</c>.</summary>
internal sealed class ApprovalsApproveCommand : AsyncCommand<ApprovalsApproveCommand.Settings>
{
    public sealed class Settings : CommonSettings
    {
        [CommandArgument(0, "<ID>")]
        [Description("The approval id from 'rockbot approvals list'.")]
        public string Id { get; init; } = "";

        [CommandOption("--args <JSON>")]
        [Description("Approve with these arguments instead (a JSON object): the tool's own arguments, or for a call through mcp_invoke_tool, the downstream tool's. The tool and target can't change.")]
        public string? Args { get; init; }

        [CommandOption("--edit")]
        [Description("Open the arguments in $VISUAL / $EDITOR first, and approve what you save. Leave them unchanged to cancel.")]
        public bool Edit { get; init; }

        public override ValidationResult Validate() =>
            Args is not null && Edit
                ? ValidationResult.Error("Use --args or --edit, not both.")
                : base.Validate();
    }

    public override Task<int> ExecuteAsync(CommandContext context, Settings settings) =>
        ApprovalsCommand.RunAsync(settings, (proxy, ct) => settings.Args is null && !settings.Edit
            ? ApprovalsCommand.DecideAsync(proxy, settings, settings.Id, approve: true, reason: null, ct)
            : ApprovalsCommand.ApproveEditedAsync(proxy, settings, settings.Id, settings.Args, settings.Edit, ct));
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
