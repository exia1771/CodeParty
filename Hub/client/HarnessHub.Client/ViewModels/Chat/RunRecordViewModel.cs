using System.Globalization;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// One attempt at a legacy task, ended or not: who ran it, through which harness, how it ended, and what the
/// last report said (model, effort, whole-tree totals). Numbers come from the service as reported;
/// a run that never reported shows unknowns, not zeros.
/// </summary>
public sealed class RunRecordViewModel(
    int attemptNumber,
    string runnerName,
    string executionState,
    DateTimeOffset? startedAt,
    DateTimeOffset? endedAt,
    string? harnessText,
    bool isFinal,
    RunViewModel? run)
{
    public int AttemptNumber { get; } = attemptNumber;

    public string Title => Loc.F("Chat.0477", AttemptNumber, RunnerName);

    public string RunnerName { get; } = runnerName;

    public string StateText { get; } = StateLabel(executionState);

    /// <summary>True when the attempt is over (succeeded, failed, canceled, interrupted).</summary>
    public bool IsEnded => endedAt is not null;

    public string TimeText
    {
        get
        {
            if (startedAt is not { } start)
            {
                return Loc.T("Chat.0478");
            }

            var from = Format(start);
            return endedAt is { } end
                ? $"{from} – {Format(end)}（{Duration(end - start)}）"
                : Loc.F("Chat.0479", from);
        }
    }

    /// <summary>"Codex CLI 0.9" / "接入方未声明"; the harness is whatever the reporting connector declared.</summary>
    public string HarnessText { get; } = harnessText ?? Loc.T("Conn.0084");

    /// <summary>The service marked the last report as final (the run has ended).</summary>
    public bool IsFinal { get; } = isFinal;

    public string ReportText => run is null
        ? Loc.T("Chat.0480")
        : run.Snapshot.ObservedAt is null
            ? Loc.T("Chat.0481")
            : IsFinal ? Loc.F("Chat.0482", run.UpdatedText) : run.UpdatedText;

    public string? ModelSummary => run?.Snapshot.ObservedAt is null ? null : run.ModelSummary;

    /// <summary>Whole-tree totals from the service; falls back to the run's own reported usage.</summary>
    public string? UsageText => run switch
    {
        null => null,
        { TotalLine: { } total } => total,
        _ => $"{run.UsageLine} · {run.CostText}"
    };

    public string? UsageNote => run?.TotalNote;

    public override string ToString() => $"{Title}，{StateText}，{TimeText}，{HarnessText}";

    private static string Format(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        return local.Date == DateTime.Today
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString(Loc.T("Usage.0048"), CultureInfo.InvariantCulture);
    }

    private static string Duration(TimeSpan span) => span.TotalMinutes switch
    {
        < 1 => Loc.T("Chat.0483"),
        < 60 => Loc.F("Ui.0184", (int)span.TotalMinutes),
        _ => Loc.F("Chat.0484", (int)span.TotalHours, span.Minutes)
    };

    private static string StateLabel(string state) => state switch
    {
        "accepted" => Loc.T("Chat.0485"),
        "running" => Loc.T("Ui.0053"),
        "cancel_requested" => Loc.T("Chat.0486"),
        "succeeded" => Loc.T("Ui.0063"),
        "failed" => Loc.T("Ui.0061"),
        "canceled" => Loc.T("Ui.0064"),
        "interrupted" => Loc.T("Chat.0487"),
        "unknown" => Loc.T("Usage.0037"),
        _ => state
    };
}
