using System.Globalization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Sessions;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Overview.Work;

/// <summary>One plan entry as a task last carried it (history detail; read-only, no activity).</summary>
public sealed class SessionTaskEntryViewModel
{
    public SessionTaskEntryViewModel(ReceiverWorkPlanEntry entry, int index)
    {
        Text = entry.Text;
        Status = entry.Status;
        IndexText = index.ToString(CultureInfo.InvariantCulture);
    }

    public string Text { get; }
    public string Status { get; }
    public string IndexText { get; }
    public bool IsCompleted => Status == ReceiverWorkPlanStatuses.Completed;
    public bool IsInProgress => Status == ReceiverWorkPlanStatuses.InProgress;
    public string StatusLabel => WorkText.PlanStatusLabel(Status);
    public string AccessibleName => Loc.F("Work.0151", IndexText, StatusLabel, Text);
}

/// <summary>
/// One session task (session-tasks.md): the harness's declared "one thing", or one the Hub inferred from plan changes.
/// Inferred tasks are labelled as such and never presented as the harness's own statement; unknown step counts stay blank.
/// </summary>
public sealed class SessionTaskViewModel : ObservableObject
{
    private bool isExpanded;

    public SessionTaskViewModel(SessionTaskView task, DateTimeOffset now)
    {
        TaskId = task.TaskId;
        Title = task.Title;
        Status = task.Status;
        Origin = task.Origin;
        Summary = string.IsNullOrWhiteSpace(task.Summary) ? null : task.Summary;
        StartedAt = task.StartedAt;
        EndedAt = task.EndedAt;
        StepsTotal = task.StepsTotal;
        StepsCompleted = task.StepsCompleted;
        IsPreviousSession = task.PreviousSession;
        Scope = task.Scope;
        Entries = task.Plan?.Plan.Select((entry, index) => new SessionTaskEntryViewModel(entry, index + 1)).ToArray() ?? [];
        StartedText = WorkText.Clock(task.StartedAt, now);
        EndedText = task.EndedAt is { } ended ? WorkText.Clock(ended, now) : null;
        DurationText = task.EndedAt is { } end ? WorkText.Duration(end - task.StartedAt) : null;
    }

    public Guid TaskId { get; }
    public string Title { get; }
    public string Status { get; }
    public string Origin { get; }
    public string? Summary { get; }
    public bool HasSummary => Summary is not null;
    public DateTimeOffset StartedAt { get; }
    public DateTimeOffset? EndedAt { get; }
    public int? StepsTotal { get; }
    public int? StepsCompleted { get; }
    public bool IsPreviousSession { get; }
    public IReadOnlyList<string> Scope { get; }
    public bool HasScope => Scope.Count > 0;
    public string ScopeText => string.Join("、", Scope);
    public IReadOnlyList<SessionTaskEntryViewModel> Entries { get; }
    public bool HasEntries => Entries.Count > 0;

    public bool IsActive => Status == SessionTaskStatuses.Active;
    public bool IsCompleted => Status == SessionTaskStatuses.Completed;
    public bool IsAbandoned => Status == SessionTaskStatuses.Abandoned;
    public bool IsReplaced => Status == SessionTaskStatuses.Replaced;
    public bool IsInterrupted => Status == SessionTaskStatuses.Interrupted;
    public bool IsInferred => Origin == SessionTaskOrigins.Inferred;
    public string OriginLabel => IsInferred ? Loc.T("Work.0152") : Loc.T("Work.0153");
    public string OriginTip => IsInferred ? Loc.T("Work.0154") : Loc.T("Work.0155");

    public string StatusLabel => Status switch
    {
        SessionTaskStatuses.Active => Loc.T("Ui.0053"),
        SessionTaskStatuses.Completed => Loc.T("Ui.0063"),
        SessionTaskStatuses.Abandoned => Loc.T("Work.0156"),
        SessionTaskStatuses.Replaced => Loc.T("Work.0157"),
        SessionTaskStatuses.Interrupted => Loc.T("Work.0158"),
        _ => Loc.T("Update.0057")
    };

    /// <summary>Glyph shown in the history row's status node; never colour alone.</summary>
    public string StatusGlyph => Status switch
    {
        SessionTaskStatuses.Completed => "✓",
        SessionTaskStatuses.Abandoned => "×",
        SessionTaskStatuses.Replaced => "↷",
        SessionTaskStatuses.Interrupted => "‖",
        _ => "•"
    };

    public string StartedText { get; }
    public string? EndedText { get; }
    public string? DurationText { get; }
    public string FullStartedText => WorkText.FullTime(StartedAt);
    public string TimeText => EndedText is null ? Loc.T("Background.0010") + StartedText : StartedText + " → " + EndedText;

    /// <summary>"3/5 步" from the task's last plan; empty when it never had one (not "0/0").</summary>
    public string StepsText => StepsTotal is { } total && StepsCompleted is { } done
        ? Loc.F("Work.0159", done.ToString(CultureInfo.InvariantCulture), total.ToString(CultureInfo.InvariantCulture)) : string.Empty;
    public bool HasSteps => StepsText.Length > 0;

    public string TipText => Title + "\n" + StatusLabel + " · " + OriginTip
        + Loc.T("Work.0160") + FullStartedText + (EndedAt is { } ended ? Loc.T("Work.0123") + WorkText.FullTime(ended) : string.Empty)
        + (HasSteps ? "\n" + StepsText : string.Empty) + (IsPreviousSession ? Loc.T("Work.0161") : string.Empty)
        + (HasScope ? Loc.T("Work.0162") + ScopeText : string.Empty);

    public string AccessibleName => $"{Title}，{StatusLabel}，{OriginLabel}，{TimeText}"
        + (HasSteps ? "，" + StepsText : string.Empty) + (IsPreviousSession ? Loc.T("Work.0163") : string.Empty);

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (SetProperty(ref isExpanded, value)) OnPropertyChanged(nameof(ToggleName));
        }
    }

    public string ToggleName => (IsExpanded ? Loc.T("Chat.0324") : Loc.T("Work.0164")) + Loc.T("Work.0165") + Title;
}

/// <summary>A friend's tasks in the viewed branch: the current one (if any) and the finished ones, newest first.</summary>
public sealed record FriendTasks(SessionTaskViewModel? Current, IReadOnlyList<SessionTaskViewModel> History)
{
    public static FriendTasks None { get; } = new(null, []);

    public bool IsEmpty => Current is null && History.Count == 0;

    public static FriendTasks Create(IEnumerable<SessionTaskView> tasks, DateTimeOffset now)
    {
        SessionTaskViewModel? current = null;
        var history = new List<SessionTaskViewModel>();
        foreach (var task in tasks.OrderByDescending(item => item.StartedAt).ThenByDescending(item => item.UpdatedAt))
        {
            if (task.Status == SessionTaskStatuses.Active && current is null) current = new SessionTaskViewModel(task, now);
            else if (task.Status != SessionTaskStatuses.Active) history.Add(new SessionTaskViewModel(task, now));
        }
        return new FriendTasks(current, history);
    }
}
