using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// A phase header in the list, backed by the authoritative SessionTask. The title, range, step counts
/// and duration all come from that task; inferred tasks keep their label and no duration is invented.
/// </summary>
public sealed class ChatListPhaseRowViewModel(SessionTaskViewModel task)
{
    public SessionTaskViewModel Task { get; } = task;

    public Guid TaskId => Task.TaskId;

    public DateTimeOffset StartedAt => Task.StartedAt;

    public string Title => Task.Title;

    public string TimeText => Task.EndedAt is { } ended
        ? $"{Task.StartedAt.ToLocalTime():HH:mm}–{ended.ToLocalTime():HH:mm}"
        : Loc.F("Chat.List.PhaseFrom", Task.StartedAt.ToLocalTime().ToString("HH:mm"));

    public string OriginText => Task.OriginLabel;

    public bool IsInferred => Task.IsInferred;

    public bool IsActive => Task.IsActive;

    public bool IsCompleted => Task.IsCompleted;

    public string IconKind => IsActive ? "Play" : "Check";

    public string? StepsText => Task.HasSteps ? Task.StepsText : null;

    public bool HasSteps => Task.HasSteps;

    /// <summary>Real step counts for the segmented progress; null when the task never had a plan.</summary>
    public int? StepsTotal => Task.StepsTotal;

    public int? StepsCompleted => Task.StepsCompleted;

    public bool HasProgress => StepsTotal is > 0 && StepsCompleted is { } completed && completed >= 0;

    /// <summary>
    /// One segment of the phase progress bar, derived from the task's own step counts. A task without a
    /// plan has no segments, and a very long plan is scaled into at most twelve segments instead of
    /// drawing a bar wider than the row.
    /// </summary>
    public IReadOnlyList<ChatListPhaseSegment> Segments
    {
        get
        {
            if (!HasProgress || StepsTotal is not { } total || StepsCompleted is not { } completed) return [];
            var count = Math.Min(total, MaxSegments);
            var done = total <= MaxSegments ? Math.Min(completed, count) : (int)Math.Round(completed * count / (double)total);
            var current = IsActive && done < count ? 1 : 0;
            var segments = new List<ChatListPhaseSegment>(count);
            for (var index = 0; index < count; index++)
                segments.Add(new ChatListPhaseSegment(index < done, index == done && current == 1));
            return segments;
        }
    }

    private const int MaxSegments = 12;

    public string? DurationText => Task.DurationText;

    public bool HasDuration => Task.DurationText is not null;

    public string AccessibleText => Loc.F("Chat.List.PhaseAccessible", Title, TimeText, OriginText);
}

/// <summary>One piece of a phase progress bar: finished, running now, or not started.</summary>
public sealed record ChatListPhaseSegment(bool IsDone, bool IsCurrent);

/// <summary>
/// A background command / subagent row. It wraps the existing authoritative card so status, owner,
/// times and the existing detail fields are not copied into a second model.
/// </summary>
public sealed class ChatListBackgroundRowViewModel(BackgroundTaskItemViewModel item)
{
    public BackgroundTaskItemViewModel Item { get; } = item;

    public DateTimeOffset StartedAt => Item.Row.Source.Task.StartedAt;

    public string Title => Item.Title;

    public string OwnerLine => Item.OwnerLine;

    public string StatusText => Item.StatusText;

    public string TimeText => StartedAt.ToLocalTime().ToString("HH:mm");

    public string TimesText => Item.TimesText;

    public string KindLabel => Item.KindLabel;

    public string IconKind => Item.IsSubagent ? "People" : Item.KindIcon;

    public bool IsSubagent => Item.IsSubagent;

    public bool IsLive => Item.IsLive;

    public bool IsRunning => Item.IsLiveRunning;

    public string AccessibleText => Item.AccessibleName;

    /// <summary>The real reference this row can be queried by: member, session and task id.</summary>
    public ChatListBackgroundRef Reference =>
        new(Item.Row.Source.MembershipId, Item.Row.Source.SessionKey, Item.Row.Source.Task.Id);

    private ChatListTurnAttribution? attribution;

    /// <summary>The mapping the attribution query confirmed for this row; the list never derives it itself.</summary>
    public ChatListTurnAttribution? Attribution => attribution;

    public bool IsUnattributed => attribution is null;

    /// <summary>Real chat anchor: the user-triggered root when proven, otherwise the delivered source message.</summary>
    public Guid? ChatAnchorMessageId => attribution?.AnchorMessageId ?? attribution?.SourceMessageId;

    public void AttachAttribution(ChatListTurnAttribution? value) => attribution = value;
}

/// <summary>
/// A tool observation or an observed plan change from the bounded timeline contract. Summary is the
/// only display text; when it is absent the fixed subtype label is used, never a raw command or prompt.
/// </summary>
public sealed class ChatListActivityRowViewModel(TimelineActivityView view)
{
    public TimelineActivityView View { get; } = view;

    public DateTimeOffset StartedAt => View.StartedAt == default ? View.ObservedAt : View.StartedAt;

    public string TimeText => StartedAt.ToLocalTime().ToString("HH:mm");

    public bool IsPlan => string.Equals(View.Kind, "plan", StringComparison.OrdinalIgnoreCase);

    public bool IsSkill => !IsPlan && string.Equals(View.Subtype, "skill", StringComparison.OrdinalIgnoreCase);

    public bool IsTool => !IsPlan && !IsSkill;

    /// <summary>
    /// Strict native-turn discriminator for folding adjacent observations: branch, membership, session and
    /// the receiver's own turn key. It is null when no turn was reported, and a null key never folds — an
    /// empty turn key means the turn is unknown (old receiver, restored or trimmed history, or a protocol
    /// that did not report one), not that nearby rows belong together. A confirmed action from the
    /// attribution query is deliberately not used here: one action can span several native turns.
    /// The key is never treated as a message id, an execution id or a link to a user message.
    /// </summary>
    public string? GroupKey => string.IsNullOrEmpty(View.TurnKey)
        ? null
        : $"{View.BranchId:N}|{View.MembershipId:N}|{View.SessionKey}|{View.TurnKey}";

    private ChatListTurnAttribution? attribution;

    /// <summary>The mapping the attribution query confirmed for this observation; the list never derives it.</summary>
    public ChatListTurnAttribution? Attribution => attribution;

    /// <summary>True when no confirmed mapping exists; the row stays at its own time position.</summary>
    public bool IsUnattributed => attribution is null;

    /// <summary>Real chat anchor: the proven user-triggered root, otherwise the delivered source message.</summary>
    public Guid? ChatAnchorMessageId => attribution?.AnchorMessageId ?? attribution?.SourceMessageId;

    public void AttachAttribution(ChatListTurnAttribution? value) => attribution = value;

    public string IconKind => IsPlan ? "Decision"
        : IsSkill ? "Sparkle"
        : View.Subtype switch
        {
            "command" => "Terminal",
            "edit" => "Edit",
            "read" or "search" => "Search",
            "fetch" => "Globe",
            _ => "Activity"
        };

    public string KindLabel => IsPlan ? Loc.T($"Chat.List.Plan.{View.Subtype}") : Loc.T($"Chat.List.Tool.{View.Subtype}");

    public string Title => string.IsNullOrWhiteSpace(View.Summary) ? KindLabel : View.Summary!;

    public bool IsCompleted => string.Equals(View.Status, ReceiverWorkItemStatuses.Completed, StringComparison.OrdinalIgnoreCase);

    public bool IsRunning => string.Equals(View.Status, ReceiverWorkItemStatuses.Running, StringComparison.OrdinalIgnoreCase);

    /// <summary>Status glyph for the right column: a check when the observation finished, a play while it runs.</summary>
    public string StatusIconKind => IsCompleted ? "Check" : IsRunning ? "Play" : "More";

    public string? DurationText => View.DurationMs is { } duration
        ? duration < 1000 ? $"{duration}ms" : $"{duration / 1000.0:0.0}s"
        : null;

    public bool HasDuration => DurationText is not null;

    public string? StepsText => IsPlan && View.StepsTotal is { } total && View.StepsCompleted is { } completed
        ? Loc.F("Work.0159", completed, total)
        : null;

    public bool HasSteps => StepsText is not null;

    /// <summary>The observation time is not the receiver's own clock; the row says so instead of pretending.</summary>
    public bool IsObservedTime => !string.Equals(View.TimeSource, "receiver_observed", StringComparison.OrdinalIgnoreCase);

    public string? MetaText
    {
        get
        {
            var parts = new List<string>(3);
            if (StepsText is { } steps) parts.Add(steps);
            if (DurationText is { } duration) parts.Add(duration);
            if (IsObservedTime) parts.Add(Loc.T("Chat.List.ObservedTime"));
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
    }

    public string AccessibleText => $"{KindLabel}，{Title}，{TimeText}" + (MetaText is { } meta ? "，" + meta : string.Empty);
}

/// <summary>
/// Adjacent observations of one real activity (same agent, session and turn) folded into a single row.
/// The rows themselves are kept, so expanding shows the original observations in place; nothing is
/// summarised beyond counts and durations that the observations actually carry.
/// </summary>
public sealed class ChatListActivityGroupViewModel : ObservableObject
{
    private bool isExpanded;

    public ChatListActivityGroupViewModel(string key, IReadOnlyList<ChatListActivityRowViewModel> items)
    {
        Key = key;
        Items = items;
    }

    public string Key { get; }

    public IReadOnlyList<ChatListActivityRowViewModel> Items { get; }

    public DateTimeOffset StartedAt => Items[0].StartedAt;

    public string TimeText => Items[0].TimeText;

    public string Title => Loc.F("Chat.List.AggregatedTools", Items.Count);

    public string IconKind => Items[0].IconKind;

    public bool AllCompleted => Items.All(item => item.IsCompleted);

    public string StatusIconKind => AllCompleted ? "Check" : "Play";

    /// <summary>Sum of the durations the observations actually reported; null when none of them did.</summary>
    public string? DurationText
    {
        get
        {
            var known = Items.Where(item => item.View.DurationMs is not null).ToList();
            if (known.Count == 0) return null;
            var total = known.Sum(item => item.View.DurationMs ?? 0);
            return total < 1000 ? $"{total}ms" : $"{total / 1000.0:0.0}s";
        }
    }

    public bool HasDuration => DurationText is not null;

    /// <summary>True when at least one observation in the group reported no duration, so the sum is partial.</summary>
    public bool HasPartialDuration => HasDuration && Items.Any(item => item.View.DurationMs is null);

    public bool IsExpanded
    {
        get => isExpanded;
        set => SetProperty(ref isExpanded, value);
    }

    public string AccessibleText => $"{Title}，{TimeText}" + (DurationText is { } duration ? "，" + duration : string.Empty);
}

/// <summary>
/// An earlier finished phase folded into one summary line. The counts come from the rows that would
/// otherwise be shown, so a folded phase never claims more than the list actually holds.
/// </summary>
public sealed class ChatListCollapsedPhaseViewModel(ChatListPhaseRowViewModel phase, IReadOnlyList<object> rows)
{
    public ChatListPhaseRowViewModel Phase { get; } = phase;

    /// <summary>The rows this line stands for; the view shows them again when the line is expanded.</summary>
    public IReadOnlyList<object> Rows { get; } = rows;

    public string Title => Phase.Title;

    public string TimeText => Phase.TimeText;

    public int MessageCount => Rows.OfType<MessageItemViewModel>().Count();

    public int ActivityCount => Rows.Count(row => row is ChatListActivityRowViewModel or ChatListActivityGroupViewModel or ChatListBackgroundRowViewModel);

    public string SummaryText => Loc.F("Chat.List.PhaseCollapsedSummary", MessageCount, ActivityCount);

    public bool HasDuration => Phase.HasDuration;

    public string? DurationText => Phase.DurationText;

    public string AccessibleText => $"{Title}，{TimeText}，{SummaryText}";
}
