namespace RockBot.Ui.Services;

/// <summary>A message the user typed for a background run, as the Operations panel sends it to the
/// page: the run's id and the message.</summary>
public sealed record RunMessageRequest(string RunId, string Message);

/// <summary>
/// The pure helpers behind the Operations panel's Background runs section: the card's name, its
/// meta line, the section's empty line, the stop confirm and the message box — the wording the panel shows for a
/// run, so it can be tested like the other panels' wording (ScheduleText, QuestionText).
/// </summary>
public static class RunText
{
    /// <summary>The runs section's empty line.</summary>
    public const string NoRuns = "No background runs.";

    /// <summary>The stop confirm, shown inline on the card as the operations' cancel confirm is;
    /// stopping a run tells the session that started it.</summary>
    public const string StopConfirm = "Stop it? Its session is told.";

    /// <summary>The Message button on a run's card, finished runs included: the message goes to the
    /// run itself, and its outcome still reaches the session that started it.</summary>
    public const string MessageLabel = "Message";

    /// <summary>The box the Message button opens: what it is for, and its two buttons.</summary>
    public const string MessagePlaceholder = "More instructions, or a follow-up question…";
    public const string SendLabel = "Send";
    public const string CancelLabel = "Cancel";

    /// <summary>What happens next, in a few words, once the message was sent. <paramref name="state"/>
    /// is what the Host answered: working, queued or restarted.</summary>
    public static string Sent(string state) => state switch
    {
        "working" => "It is working: the message joins its turn at the next model step.",
        "queued" => "It is queued: it takes the message when it starts.",
        _ => "It runs again on its history with the message.",
    };

    /// <summary>What a run is called on its card: its task.</summary>
    public static string TaskOf(BackgroundRun run) => run.Task;

    /// <summary>The card's meta line: the status, the model, when it started and how many model
    /// calls it has made. The session links beside it are the panel's, not the wording's.</summary>
    public static string Meta(BackgroundRun run, Func<DateTimeOffset, string> when) =>
        $"{run.Status} · model {run.Model} · started {when(run.Created)} · step {run.Steps}";
}
