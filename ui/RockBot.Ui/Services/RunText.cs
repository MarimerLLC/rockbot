namespace RockBot.Ui.Services;

/// <summary>
/// The pure helpers behind the Operations panel's Background runs section: the card's name, its
/// meta line, the section's empty line and the stop confirm — the wording the panel shows for a
/// run, so it can be tested like the other panels' wording (ScheduleText, QuestionText).
/// </summary>
public static class RunText
{
    /// <summary>The runs section's empty line.</summary>
    public const string NoRuns = "No background runs.";

    /// <summary>The stop confirm, shown inline on the card as the operations' cancel confirm is;
    /// stopping a run tells the session that started it.</summary>
    public const string StopConfirm = "Stop it? Its session is told.";

    /// <summary>What a run is called on its card: its task.</summary>
    public static string TaskOf(BackgroundRun run) => run.Task;

    /// <summary>The card's meta line: the status, the model, when it started and how many model
    /// calls it has made. The session links beside it are the panel's, not the wording's.</summary>
    public static string Meta(BackgroundRun run, Func<DateTimeOffset, string> when) =>
        $"{run.Status} · model {run.Model} · started {when(run.Created)} · step {run.Steps}";
}
