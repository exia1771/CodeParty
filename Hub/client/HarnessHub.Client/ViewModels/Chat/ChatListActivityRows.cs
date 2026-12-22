using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>Shared trajectory formatting, span duration, failure detection, and compact icon+count helpers.</summary>
internal static class ChatListTimeFormat
{
    internal static string? FormatSpanDuration(TimeSpan span)
    {
        if (span <= TimeSpan.Zero) return null;
        return FormatMsDuration((long)Math.Round(span.TotalMilliseconds));
    }

    internal static string FormatMsDuration(long ms)
    {
        if (ms < 0) ms = 0;
        if (ms < 1000) return $"{ms}ms";
        if (ms < 60_000) return string.Create(CultureInfo.InvariantCulture, $"{ms / 1000.0:0.0}s");
        var totalSeconds = (long)Math.Round(ms / 1000.0);
        if (totalSeconds < 3600)
        {
            var minutes = totalSeconds / 60;
            var seconds = totalSeconds % 60;
            return string.Create(CultureInfo.InvariantCulture, $"{minutes}m {seconds:00}s");
        }

        var hours = totalSeconds / 3600;
        var remMinutes = (totalSeconds % 3600) / 60;
        return string.Create(CultureInfo.InvariantCulture, $"{hours}h {remMinutes:00}m");
    }

    internal static bool IsFailedRow(object row) => row switch
    {
        ChatListActivityRowViewModel activity => activity.IsFailed,
        ChatListBackgroundRowViewModel background => background.IsFailed,
        ChatListThoughtRowViewModel thought => thought.IsFailed,
        MessageItemViewModel message => message.IsFailed,
        InteractionCardViewModel interaction => interaction.IsDeliveryProblem,
        ChatListActivityGroupViewModel group => group.HasFailures,
        _ => false
    };

    internal static bool IsRunningRow(object row) => row switch
    {
        ChatListPhaseRowViewModel phase => phase.IsActive,
        ChatListActivityRowViewModel activity => activity.IsRunning,
        ChatListBackgroundRowViewModel background => background.IsRunning,
        ChatListThoughtRowViewModel thought => thought.StatusIconKind == "Play",
        ChatListActivityGroupViewModel group => group.StatusIconKind == "Play",
        _ => false
    };

    internal static (DateTimeOffset? MinStart, DateTimeOffset? MaxEnd) ComputeTimeSpan(IEnumerable<object> source)
    {
        DateTimeOffset? minStart = null;
        DateTimeOffset? maxEnd = null;
        foreach (var row in source)
        {
            var (start, end) = BoundsOf(row);
            if (start is null) continue;
            if (minStart is null || start < minStart) minStart = start;
            var resolvedEnd = end is not null && end >= start ? end : start;
            if (maxEnd is null || resolvedEnd > maxEnd) maxEnd = resolvedEnd;
        }
        return (minStart, maxEnd);
    }

    internal static (DateTimeOffset? Start, DateTimeOffset? End) BoundsOf(object row) => row switch
    {
        ChatListActivityRowViewModel activity => (
            activity.StartedAt == default ? null : activity.StartedAt,
            activity.View.EndedAt is { } ended && ended != default
                ? ended
                : activity.View.DurationMs is > 0 and var ms && activity.StartedAt != default
                    ? activity.StartedAt + TimeSpan.FromMilliseconds(ms)
                    : activity.StartedAt == default ? null : activity.StartedAt),
        ChatListBackgroundRowViewModel bg => (
            bg.StartedAt == default ? null : bg.StartedAt,
            bg.Item.Row.Source.Task.EndedAt is { } bgEnd && bgEnd != default
                ? bgEnd
                : bg.Item.Row.Source.Task.UpdatedAt != default ? bg.Item.Row.Source.Task.UpdatedAt : bg.StartedAt),
        ChatListThoughtRowViewModel thought => (
            thought.StartedAt == default ? null : thought.StartedAt,
            thought.StartedAt == default ? null : thought.StartedAt),
        MessageItemViewModel msg => (msg.CreatedAt == default ? null : msg.CreatedAt, msg.CreatedAt == default ? null : msg.CreatedAt),
        InteractionCardViewModel card => (card.CreatedAt == default ? null : card.CreatedAt, card.CreatedAt == default ? null : card.CreatedAt),
        ApprovalRunViewModel { Cards.Count: > 0 } run => (run.Cards[0].CreatedAt, run.Cards[^1].CreatedAt),
        DecisionCardViewModel dec => (dec.CreatedAt == default ? null : dec.CreatedAt, dec.CreatedAt == default ? null : dec.CreatedAt),
        TaskCardViewModel task => (task.CreatedAt == default ? null : task.CreatedAt, task.CreatedAt == default ? null : task.CreatedAt),
        ChatListPhaseRowViewModel phase => (
            phase.StartedAt == default ? null : phase.StartedAt,
            phase.Task.EndedAt is { } pEnd && pEnd != default ? pEnd : phase.StartedAt),
        _ => (null, null)
    };

    internal static ChatListActivityTag[] BuildCompactTags(IEnumerable<object> source) =>
        source
            .Where(row => row is ChatListActivityRowViewModel { IsPlan: false }
                or ChatListThoughtRowViewModel
                or ChatListBackgroundRowViewModel
                or MessageItemViewModel)
            .Select(row => row switch
            {
                ChatListActivityRowViewModel tool => (tool.IconKind, tool.KindLabel),
                ChatListThoughtRowViewModel thought => (thought.IconKind, thought.KindLabel),
                ChatListBackgroundRowViewModel background => (background.TagIcon, background.KindLabel),
                MessageItemViewModel { ReplyToMessageId: not null } => ("PaperPlane", Loc.T("Chat.0063")),
                MessageItemViewModel { IsReply: true } => ("PaperPlane", Loc.T("Chat.0174")),
                _ => ("PaperPlane", Loc.T("Chat.List.Messages"))
            })
            .CountBy(category => category)
            .Select(pair => new ChatListActivityTag(pair.Key.Item1, pair.Key.Item2, pair.Value))
            .ToArray();
}

/// <summary>
/// Single top run-summary header for the trajectory view (2026-12-22 Item 5):
/// actor/title, status pill, start–end time, wall-clock total duration, activity count, failure count,
/// step progress bars, and counts feeding the inline All / Key / Failed segmented filter.
/// Missing values are omitted rather than fabricated as zeroes.
/// </summary>
public sealed class ChatListRunSummaryViewModel : ObservableObject
{
    private bool hasContent;
    private MemberViewModel? actor;
    private string title = string.Empty;
    private bool showStatusPill;
    private bool isRunning;
    private DateTimeOffset? minStart;
    private DateTimeOffset? maxEnd;
    private int activityCount;
    private int failureCount;
    private int stepsCompleted;
    private int stepsTotal;
    private IReadOnlyList<ChatListPhaseSegment> segments = [];

    public ChatListRunSummaryViewModel()
    {
        AppLocalization.Current.RegisterWeak(this, static target => ((ChatListRunSummaryViewModel)target).OnPropertyChanged(string.Empty));
    }

    public bool HasContent => hasContent;
    public MemberViewModel? Actor => actor;
    public bool HasActorAvatar => actor is not null;
    public string Title => title;
    public bool ShowStatusPill => showStatusPill;
    public bool IsRunning => isRunning;
    public string StatusPillText => isRunning ? Loc.T("Trace.Header.Running") : Loc.T("Trace.Header.Completed");
    public int ActivityCount => activityCount;
    public int FailureCount => failureCount;
    public bool HasFailures => failureCount > 0;
    public string FailedFilterCountText => failureCount.ToString(CultureInfo.InvariantCulture);

    public string SubtitlePrefixText
    {
        get
        {
            var parts = new List<string>(3);
            if (minStart is { } start)
            {
                var startText = start.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
                if (maxEnd is { } end && end > start)
                {
                    var endText = end.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
                    parts.Add(string.Equals(startText, endText, StringComparison.Ordinal)
                        ? startText
                        : $"{startText} – {endText}");
                    if (ChatListTimeFormat.FormatSpanDuration(end - start) is { Length: > 0 } span)
                        parts.Add(span);
                }
                else
                {
                    parts.Add(startText);
                }
            }

            if (activityCount > 0)
                parts.Add(Loc.F("Trace.Header.ActivitiesCount", activityCount));

            return string.Join(" · ", parts);
        }
    }

    public bool HasSubtitleBeforeFailure => !string.IsNullOrEmpty(SubtitlePrefixText);
    public string FailureSubtitleText => HasFailures ? Loc.F("Trace.Header.FailuresCount", failureCount) : string.Empty;
    public bool HasSubtitle => HasSubtitleBeforeFailure || HasFailures;

    public IReadOnlyList<ChatListPhaseSegment> Segments => segments;
    public bool HasSteps => stepsTotal > 0;
    public string StepsFractionText => HasSteps ? Loc.F("Trace.Header.StepsFraction", stepsCompleted, stepsTotal) : string.Empty;

    public string AccessibleText => HasFailures
        ? $"{Title} · {SubtitlePrefixText} · {FailureSubtitleText}"
        : $"{Title} · {SubtitlePrefixText}";

    internal void Update(
        bool nextHasContent,
        MemberViewModel? nextActor,
        string nextTitle,
        bool nextShowStatusPill,
        bool nextIsRunning,
        DateTimeOffset? nextMinStart,
        DateTimeOffset? nextMaxEnd,
        int nextActivityCount,
        int nextFailureCount,
        int nextStepsCompleted,
        int nextStepsTotal,
        IReadOnlyList<ChatListPhaseSegment> nextSegments)
    {
        if (hasContent == nextHasContent
            && ReferenceEquals(actor, nextActor)
            && string.Equals(title, nextTitle, StringComparison.Ordinal)
            && showStatusPill == nextShowStatusPill
            && isRunning == nextIsRunning
            && minStart == nextMinStart
            && maxEnd == nextMaxEnd
            && activityCount == nextActivityCount
            && failureCount == nextFailureCount
            && stepsCompleted == nextStepsCompleted
            && stepsTotal == nextStepsTotal
            && segments.SequenceEqual(nextSegments))
        {
            return;
        }

        hasContent = nextHasContent;
        actor = nextActor;
        title = nextTitle;
        showStatusPill = nextShowStatusPill;
        isRunning = nextIsRunning;
        minStart = nextMinStart;
        maxEnd = nextMaxEnd;
        activityCount = nextActivityCount;
        failureCount = nextFailureCount;
        stepsCompleted = nextStepsCompleted;
        stepsTotal = nextStepsTotal;
        segments = nextSegments;
        OnPropertyChanged(string.Empty);
    }

    internal void Clear() => Update(false, null, string.Empty, false, false, null, null, 0, 0, 0, 0, []);
}

/// <summary>
/// A phase header in the list, backed by the authoritative SessionTask. The title, range, step counts
/// and duration all come from that task; inferred tasks keep their label and no duration is invented.
/// </summary>
public sealed class ChatListPhaseRowViewModel : ObservableObject
{
    private const int MaxSegments = 12;
    private SessionTaskViewModel task;
    private IReadOnlyList<ChatListPhaseSegment> segments;
    private int itemCount;
    private int failureCount;
    private TimeSpan? boundSpan;
    private IReadOnlyList<ChatListActivityTag> collapsedTags = [];

    public ChatListPhaseRowViewModel(SessionTaskViewModel task)
    {
        this.task = task;
        segments = BuildSegments(task);
        AppLocalization.Current.RegisterWeak(this, static target => ((ChatListPhaseRowViewModel)target).OnPropertyChanged(string.Empty));
    }

    public SessionTaskViewModel Task => task;

    public Guid TaskId => Task.TaskId;

    public DateTimeOffset StartedAt => Task.StartedAt;

    public string Title => Task.Title;

    public string StartTimeText => StartedAt.ToLocalTime().ToString("HH:mm");

    public string TimeText => Task.EndedAt is { } ended
        ? $"{StartTimeText}–{ended.ToLocalTime():HH:mm}"
        : Loc.F("Chat.List.PhaseFrom", StartTimeText);

    public string OriginText => Task.OriginLabel;

    public bool IsInferred => Task.IsInferred;

    public bool IsActive => Task.IsActive;

    public bool IsCompleted => Task.IsCompleted;

    public int ItemCount => itemCount;

    public int FailureCount => failureCount;

    public bool HasFailures => failureCount > 0;

    public string IconKind => IsActive ? "Play" : "Check";

    public string HeaderIconKind => HasFailures ? "Warning" : IconKind;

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
    public IReadOnlyList<ChatListPhaseSegment> Segments => segments;

    public string? DurationText => Task.DurationText;

    public bool HasDuration => Task.DurationText is not null;

    public string? DisplayDurationText => Task.DurationText
        ?? (Task.EndedAt is { } ended && ended > Task.StartedAt ? ChatListTimeFormat.FormatSpanDuration(ended - Task.StartedAt) : null)
        ?? (boundSpan is { } span ? ChatListTimeFormat.FormatSpanDuration(span) : null);

    public string MetaText
    {
        get
        {
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(DisplayDurationText)) parts.Add(DisplayDurationText!);
            if (itemCount > 0) parts.Add(Loc.F("Trace.Phase.ItemsCount", itemCount));
            return string.Join(" · ", parts);
        }
    }

    public bool HasMetaText => !string.IsNullOrEmpty(MetaText);

    public string? FailureMetaText => HasFailures ? Loc.F("Trace.Header.FailuresCount", failureCount) : null;

    public bool HasFailureMetaSeparator => HasMetaText && HasFailures;

    public IReadOnlyList<ChatListActivityTag> CollapsedTags => collapsedTags;

    public string AccessibleText => HasFailures
        ? $"{Loc.F("Chat.List.PhaseAccessible", Title, TimeText, OriginText)} · {FailureMetaText}"
        : Loc.F("Chat.List.PhaseAccessible", Title, TimeText, OriginText);

    internal void UpdateStats(int nextItemCount, int nextFailureCount, TimeSpan? nextSpan, IReadOnlyList<ChatListActivityTag> nextTags)
    {
        if (itemCount == nextItemCount
            && failureCount == nextFailureCount
            && boundSpan == nextSpan
            && collapsedTags.SequenceEqual(nextTags))
        {
            return;
        }

        itemCount = nextItemCount;
        failureCount = nextFailureCount;
        boundSpan = nextSpan;
        collapsedTags = nextTags;
        OnPropertyChanged(nameof(ItemCount));
        OnPropertyChanged(nameof(FailureCount));
        OnPropertyChanged(nameof(HasFailures));
        OnPropertyChanged(nameof(HeaderIconKind));
        OnPropertyChanged(nameof(DisplayDurationText));
        OnPropertyChanged(nameof(MetaText));
        OnPropertyChanged(nameof(HasMetaText));
        OnPropertyChanged(nameof(FailureMetaText));
        OnPropertyChanged(nameof(HasFailureMetaSeparator));
        OnPropertyChanged(nameof(CollapsedTags));
        OnPropertyChanged(nameof(AccessibleText));
    }

    /// <summary>
    /// Refreshes the backing task in place so unchanged phases retain their row identity and WPF container,
    /// while genuine progress/title/status changes still notify bindings immediately.
    /// </summary>
    internal void Update(SessionTaskViewModel next)
    {
        var previous = task;
        task = next;
        if (ReferenceEquals(previous, next)) return;
        if (string.Equals(previous.Title, next.Title, StringComparison.Ordinal)
            && string.Equals(previous.Status, next.Status, StringComparison.Ordinal)
            && string.Equals(previous.Origin, next.Origin, StringComparison.Ordinal)
            && previous.StartedAt == next.StartedAt
            && previous.EndedAt == next.EndedAt
            && previous.StepsTotal == next.StepsTotal
            && previous.StepsCompleted == next.StepsCompleted
            && string.Equals(previous.DurationText, next.DurationText, StringComparison.Ordinal))
        {
            return;
        }

        var nextSegments = BuildSegments(next);
        if (!segments.SequenceEqual(nextSegments)) segments = nextSegments;
        OnPropertyChanged(string.Empty);
    }

    private static IReadOnlyList<ChatListPhaseSegment> BuildSegments(SessionTaskViewModel source)
    {
        if (source.StepsTotal is not > 0 || source.StepsCompleted is not { } completed || completed < 0) return [];
        var total = source.StepsTotal.Value;
        var count = Math.Min(total, MaxSegments);
        var done = total <= MaxSegments ? Math.Min(completed, count) : (int)Math.Round(completed * count / (double)total);
        var current = source.IsActive && done < count ? 1 : 0;
        var result = new List<ChatListPhaseSegment>(count);
        for (var index = 0; index < count; index++)
            result.Add(new ChatListPhaseSegment(index < done, index == done && current == 1));
        return result;
    }
}

/// <summary>One piece of a phase progress bar: finished, running now, failed, or not started.</summary>
public sealed record ChatListPhaseSegment(bool IsDone, bool IsCurrent, bool IsFailed = false);

/// <summary>
/// A background command / subagent row. It wraps the existing authoritative card so status, owner,
/// times and the existing detail fields are not copied into a second model.
/// </summary>
public sealed class ChatListBackgroundRowViewModel : ObservableObject
{
    public ChatListBackgroundRowViewModel(BackgroundTaskItemViewModel item)
    {
        Item = item;
        PropertyChangedEventManager.AddHandler(item, OnRowChanged, nameof(BackgroundTaskItemViewModel.Row));
        CollectionChangedEventManager.AddHandler(item.Operations, OnOperationsChanged);
    }

    // All display properties delegate to the current snapshot of the same task.
    private void OnRowChanged(object? sender, PropertyChangedEventArgs args) => OnPropertyChanged(string.Empty);

    private void OnOperationsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        OnPropertyChanged(nameof(CopyText));
        OnPropertyChanged(nameof(HasCopyText));
    }

    public BackgroundTaskItemViewModel Item { get; }

    public DateTimeOffset StartedAt => Item.Row.Source.Task.StartedAt;

    public string Title => Item.Title;

    /// <summary>Full untruncated title for expanded details; compact rows continue using <see cref="Title"/>.</summary>
    public string DetailTitle => Item.Row.Source.Task.Title is { } rawTitle && !string.IsNullOrWhiteSpace(rawTitle)
        ? rawTitle.Trim()
        : Title;

    /// <summary>Full original content for the hover copy-all action.</summary>
    public string? CopyText
    {
        get
        {
            if (Item.HasDetail && Item.HasResult) return $"{Item.Detail}\n\n{Item.Result}";
            if (Item.HasDetail) return Item.Detail;
            if (Item.HasResult) return Item.Result;
            if (Item.Operations.Count > 0)
                return string.Join("\n", Item.Operations.Select(operation => operation.Title));
            return string.IsNullOrWhiteSpace(DetailTitle) ? null : DetailTitle;
        }
    }

    public bool HasCopyText => !string.IsNullOrEmpty(CopyText);

    public string OwnerLine => Item.OwnerLine;

    public string StatusText => Item.StatusText;

    public string TimeText => StartedAt.ToLocalTime().ToString("HH:mm");

    public string TimesText => Item.TimesText;

    public string KindLabel => IsSubagent ? Loc.T("Chat.List.Subagents") : Item.KindLabel;

    public string TagIcon => IsSubagent ? "Bot" : "Terminal";

    public string IconKind => Item.IsSubagent ? "Bot" : Item.IsCommand ? "Prompt" : Item.KindIcon;

    public bool IsSubagent => Item.IsSubagent;

    public bool IsLive => Item.IsLive;

    public bool IsRunning => Item.IsLiveRunning;

    public bool IsFailed => string.Equals(Item.StatusKey, ReceiverWorkItemStatuses.Failed, StringComparison.OrdinalIgnoreCase);

    public bool ShowStatusIcon => !string.Equals(Item.StatusKey, ReceiverWorkItemStatuses.Completed, StringComparison.OrdinalIgnoreCase);

    private bool showOwnerName = true;
    public bool ShowOwnerName
    {
        get => showOwnerName;
        internal set => SetProperty(ref showOwnerName, value);
    }

    public string AccessibleText => Item.AccessibleName;

    /// <summary>The real reference this row can be queried by: member, session and task id.</summary>
    public ActivityBackgroundRef Reference =>
        new(Item.Row.Source.MembershipId, Item.Row.Source.SessionKey, Item.Row.Source.Task.Id);

    private ActivityTurnAttribution? attribution;

    /// <summary>The mapping the attribution query confirmed for this row; the list never derives it itself.</summary>
    public ActivityTurnAttribution? Attribution => attribution;

    public bool IsUnattributed => attribution is null;

    /// <summary>Proven user anchor for cross-tab locating. The delivered source message is never used as a user root.</summary>
    public Guid? UserAnchorMessageId => attribution?.AnchorMessageId;

    public void AttachAttribution(ActivityTurnAttribution? value)
    {
        if (SetProperty(ref attribution, value, nameof(Attribution))) OnPropertyChanged(nameof(UserAnchorMessageId));
    }
}

public sealed record ChatListPlanStep(string Text, string Status, int OperationCount)
{
    public string? CountText => OperationCount > 0 ? Loc.F("Background.0044", OperationCount) : null;
}

/// <summary>
/// A tool observation or an observed plan change from the bounded timeline contract. Summary is the
/// only display text; when it is absent the fixed subtype label is used, never a raw command or prompt.
/// </summary>
public sealed class ChatListActivityRowViewModel : ObservableObject
{
    private static readonly Regex ErrorCodePattern = new(
        @"(?:\b(?<code1>[A-Z][A-Z0-9]{1,}(?:_[A-Z0-9]+)+)\b|\b(?<code2>(?:E[A-Z]{3,12}|ERR_[A-Z0-9_]+|HTTP_[45]\d\d))\b)",
        RegexOptions.Compiled);

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".svg"
    };

    private string? snapshotSummary;
    private string? snapshotDetail;
    private IReadOnlyList<string>? snapshotPaths;
    private bool showOwnerName = true;

    public ChatListActivityRowViewModel(TimelineActivityView view) : this(view, observeLanguage: true) { }

    internal ChatListActivityRowViewModel(TimelineActivityView view, bool observeLanguage)
    {
        View = view;
        FirstSequence = view.Sequence;
        if (observeLanguage)
            AppLocalization.Current.RegisterWeak(this, static target => ((ChatListActivityRowViewModel)target).RefreshLabels());
    }

    public TimelineActivityView View { get; private set; }

    private bool revisionPending;

    // Cursors and chat snapshots need the latest DTO immediately. Notify the list once,
    // after the dispatcher batch has resolved the final owner, summary and plan steps.
    internal void Revise(TimelineActivityView view)
    {
        View = view;
        revisionPending = true;
    }

    internal void PublishRevision()
    {
        if (!revisionPending) return;
        revisionPending = false;
        OnPropertyChanged(string.Empty);
    }

    public DateTimeOffset StartedAt => View.StartedAt == default ? View.ObservedAt : View.StartedAt;

    public string TimeText => StartedAt.ToLocalTime().ToString("HH:mm");

    public bool IsPlan => string.Equals(View.Kind, "plan", StringComparison.OrdinalIgnoreCase);

    public bool IsSkill => !IsPlan && string.Equals(View.Subtype, "skill", StringComparison.OrdinalIgnoreCase);

    public bool IsCommand => !IsPlan && string.Equals(View.Subtype, "command", StringComparison.OrdinalIgnoreCase);

    public bool IsTool => !IsPlan && !IsSkill;

    // The newest version supplies status. Equal timestamps retain the first observation's order.
    internal long FirstSequence { get; set; }

    private IReadOnlyList<ChatListPlanStep>? planEntries;
    public IReadOnlyList<ChatListPlanStep>? PlanEntries
    {
        get => planEntries;
        internal set
        {
            if (!SetProperty(ref planEntries, value)) return;
            OnPropertyChanged(nameof(Preview));
            OnPropertyChanged(nameof(PreviewTip));
            OnPropertyChanged(nameof(DetailSummary));
            OnPropertyChanged(nameof(CopyText));
            OnPropertyChanged(nameof(HasCopyText));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(AccessibleText));
        }
    }

    internal void AttachSnapshotSummary(string? value, string? detail = null, IReadOnlyList<string>? paths = null)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var normalizedDetail = string.IsNullOrWhiteSpace(detail) ? null : detail.TrimEnd('\r', '\n');
        var normalizedPaths = paths is { Count: > 0 } ? paths : null;
        var samePaths = (snapshotPaths is null && normalizedPaths is null)
            || (snapshotPaths is not null && normalizedPaths is not null && snapshotPaths.SequenceEqual(normalizedPaths, StringComparer.Ordinal));
        if (string.Equals(snapshotSummary, normalized, StringComparison.Ordinal)
            && string.Equals(snapshotDetail, normalizedDetail, StringComparison.Ordinal)
            && samePaths)
        {
            return;
        }
        snapshotSummary = normalized;
        snapshotDetail = normalizedDetail;
        snapshotPaths = normalizedPaths;
        NotifyPresentationChanged();
    }

    private void NotifyPresentationChanged()
    {
        OnPropertyChanged(nameof(HasExplicitSummary));
        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(PreviewTip));
        OnPropertyChanged(nameof(DetailSummary));
        OnPropertyChanged(nameof(CopyText));
        OnPropertyChanged(nameof(HasCopyText));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(HasDisplayTitle));
        OnPropertyChanged(nameof(MutedPathText));
        OnPropertyChanged(nameof(HasMutedPathText));
        OnPropertyChanged(nameof(ErrorCode));
        OnPropertyChanged(nameof(HasErrorCode));
        OnPropertyChanged(nameof(ErrorHeadline));
        OnPropertyChanged(nameof(HasErrorHeadline));
        OnPropertyChanged(nameof(ErrorDetailBody));
        OnPropertyChanged(nameof(HasErrorDetailBody));
        OnPropertyChanged(nameof(IsMonoSummary));
        OnPropertyChanged(nameof(HasArtifactBadge));
        OnPropertyChanged(nameof(ArtifactBadgeIcon));
        OnPropertyChanged(nameof(ArtifactBadgeText));
        OnPropertyChanged(nameof(ArtifactToolTip));
        OnPropertyChanged(nameof(AccessibleText));
    }

    private void RefreshLabels()
    {
        OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StepsText));
        OnPropertyChanged(nameof(Timing));
        OnPropertyChanged(nameof(MetaText));
        NotifyPresentationChanged();
    }

    internal void RefreshPlanSteps(IReadOnlyList<ReceiverWorkPlanEntry> entries, IEnumerable<ChatListActivityRowViewModel> loaded)
    {
        // Step ids can be reused across plans. Count only loaded, de-duplicated tool observations
        // bound by the receiver to this exact task and revision, independently of list filters.
        var counts = loaded.Select(row => row.View)
            .Where(item => item.Kind == "tool" && item.PlanEntryId is not null
                && item.BranchId == View.BranchId && item.MembershipId == View.MembershipId
                && item.SessionKey == View.SessionKey && item.AgentId == View.AgentId
                && item.SessionTaskId is not null && item.SessionTaskId == View.SessionTaskId
                && item.PlanUpdatedAt is not null && item.PlanUpdatedAt == View.PlanUpdatedAt)
            .CountBy(item => item.PlanEntryId!).ToDictionary();
        var steps = entries.Select(entry => new ChatListPlanStep(entry.Text, entry.Status, counts.GetValueOrDefault(entry.Id))).ToArray();
        if (PlanEntries is null || !PlanEntries.SequenceEqual(steps)) PlanEntries = steps;
    }

    private MemberViewModel? owner;
    public MemberViewModel? Owner
    {
        get => owner;
        internal set
        {
            if (SetProperty(ref owner, value)) OnPropertyChanged(nameof(OwnerName));
        }
    }

    public string? OwnerName => Owner?.Name;

    /// <summary>False when immediately preceded by another visible row from the same friend.</summary>
    public bool ShowOwnerName
    {
        get => showOwnerName;
        internal set => SetProperty(ref showOwnerName, value);
    }

    public bool ShowKindTag => IsPlan || IsSkill;

    public bool HasFailures => false;

    public string FailedBadgeText => string.Empty;

    private bool isExpanded;
    public bool IsExpanded
    {
        get => isExpanded;
        set => SetProperty(ref isExpanded, value);
    }

    private ActivityTurnAttribution? attribution;

    /// <summary>The mapping the attribution query confirmed for this observation; the list never derives it.</summary>
    public ActivityTurnAttribution? Attribution => attribution;

    /// <summary>True when no confirmed mapping exists; the row stays at its own time position.</summary>
    public bool IsUnattributed => attribution is null;

    /// <summary>Only a confirmed user root supports navigation back to chat.</summary>
    public Guid? UserAnchorMessageId => attribution?.AnchorMessageId;

    public void AttachAttribution(ActivityTurnAttribution? value)
    {
        if (attribution == value) return;
        attribution = value;
        OnPropertyChanged(nameof(UserAnchorMessageId));
    }

    public string IconKind => IsPlan ? "Tasks"
        : IsSkill ? "Sparkle"
        : View.Subtype switch
        {
            "command" => "Terminal",
            "edit" => "Edit",
            "read" => "File",
            "search" => "Search",
            "fetch" => "Globe",
            _ => "Plug"
        };

    public string KindLabel => KindLabelFor(View);

    internal static string KindLabelFor(TimelineActivityView view) => string.Equals(view.Kind, "plan", StringComparison.OrdinalIgnoreCase)
        ? Loc.T($"Chat.List.Plan.{view.Subtype}") : Loc.T($"Chat.List.Tool.{view.Subtype}");

    public string TimeRange => View.EndedAt is { } end && end - StartedAt >= TimeSpan.FromSeconds(1)
        ? $"{StartedAt.ToLocalTime():HH:mm:ss} – {end.ToLocalTime():HH:mm:ss}"
        : StartedAt.ToLocalTime().ToString("HH:mm:ss");

    private bool IsRedundantSummary(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var trimmed = text.Trim();
        return string.Equals(trimmed, KindLabel, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(View.Subtype) && string.Equals(trimmed, View.Subtype, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when the persisted observation carries a non-generic summary beyond its own kind label.</summary>
    public bool HasOwnSummary => !IsRedundantSummary(View.Summary);

    private string? ExplicitSummary => HasOwnSummary
        ? OneLine(View.Summary!)
        : !IsRedundantSummary(snapshotSummary) ? OneLine(snapshotSummary!) : null;

    /// <summary>True when either the observation itself or a confirmed same-branch work snapshot supplied a concrete summary.</summary>
    public bool HasExplicitSummary => ExplicitSummary is not null;

    private string? PlanStepSummary
    {
        get
        {
            if (!IsPlan || PlanEntries is not { Count: > 0 } entries) return null;
            var chosen = entries.FirstOrDefault(e => string.Equals(e.Status, ReceiverWorkPlanStatuses.InProgress, StringComparison.OrdinalIgnoreCase))
                ?? entries.LastOrDefault(e => string.Equals(e.Status, ReceiverWorkPlanStatuses.Completed, StringComparison.OrdinalIgnoreCase))
                ?? entries[0];
            return string.IsNullOrWhiteSpace(chosen.Text) ? null : OneLine(chosen.Text);
        }
    }

    private string BuildFallbackSummary(bool includeSteps)
    {
        // Status and duration live in their dedicated columns; never duplicate them into summary text.
        if (includeSteps && View.StepsTotal is > 0 && StepsText is { Length: > 0 } steps)
            return $"{KindLabel} · {steps}";
        return KindLabel;
    }

    private static string OneLine(string text)
    {
        var line = MessageItemViewModel.OneLine(text);
        return line.Length > 140 ? line[..140] + "…" : line;
    }

    public string? PreviewTip => Preview;

    /// <summary>
    /// Row short description: prefers explicit summary, then confirmed same-branch snapshot / plan step,
    /// and falls back to type, status and duration when historical records lack a summary.
    /// </summary>
    public string? Preview => IsPlan
        ? HasOwnSummary ? OneLine(View.Summary!) : PlanStepSummary ?? BuildFallbackSummary(includeSteps: true)
        : ExplicitSummary ?? BuildFallbackSummary(includeSteps: false);

    /// <summary>Expanded detail summary: shows full untruncated text for tools, or fallback summary for plans without recorded entries.</summary>
    public string? DetailSummary => IsPlan
        ? (PlanEntries is { Count: > 0 } ? null : Preview)
        : HasOwnSummary ? View.Summary!.Trim()
        : !IsRedundantSummary(snapshotDetail) ? snapshotDetail
        : !IsRedundantSummary(snapshotSummary) ? snapshotSummary!.Trim() : null;

    /// <summary>Original full text for the hover copy-all button.</summary>
    public string? CopyText => IsPlan
        ? BuildPlanCopyText()
        : HasOwnSummary ? View.Summary
        : !IsRedundantSummary(snapshotDetail) ? snapshotDetail
        : !IsRedundantSummary(snapshotSummary) ? snapshotSummary : null;

    public bool HasCopyText => !string.IsNullOrEmpty(CopyText);

    private string? BuildPlanCopyText()
    {
        if (PlanEntries is { Count: > 0 } entries)
            return string.Join("\n", entries.Select(step => step.Text));
        return string.IsNullOrWhiteSpace(DetailSummary) ? null : DetailSummary;
    }

    public string? Timing => StepsText ?? DurationText;

    public double? PlanProgress => IsPlan && View.StepsTotal is > 0 && View.StepsCompleted is >= 0
        ? (double)View.StepsCompleted.Value / View.StepsTotal.Value
        : null;

    public string Title => IsPlan
        ? (HasOwnSummary ? OneLine(View.Summary!) : PlanStepSummary ?? KindLabel)
        : ExplicitSummary ?? KindLabel;

    public bool IsCompleted => string.Equals(View.Status, ReceiverWorkItemStatuses.Completed, StringComparison.OrdinalIgnoreCase);

    public bool IsRunning => string.Equals(View.Status, ReceiverWorkItemStatuses.Running, StringComparison.OrdinalIgnoreCase);

    public bool IsFailed => string.Equals(View.Status, ReceiverWorkItemStatuses.Failed, StringComparison.OrdinalIgnoreCase);

    /// <summary>Success rows omit the green check mark; only failure, running, cancelled, or observed states show a status icon.</summary>
    public bool ShowStatusIcon => !IsCompleted;

    public string StatusIconKind => View.Status switch
    {
        "observed" => "Info",
        ReceiverWorkItemStatuses.Failed => "Warning",
        ReceiverWorkItemStatuses.Cancelled => "Stop",
        _ => IsCompleted ? "Check" : IsRunning ? "Play" : "More"
    };

    /// <summary>Compact visual glyph: red cross for failures, preserving <see cref="StatusIconKind"/> semantics.</summary>
    public string DisplayStatusIconKind => IsFailed ? "Close" : StatusIconKind;

    public string StatusText => Loc.T($"Chat.List.Status.{StatusIconKind}");

    public string? DurationText => View.DurationMs is { } duration
        ? ChatListTimeFormat.FormatMsDuration(duration)
        : View.EndedAt is { } ended && StartedAt != default && ended > StartedAt
            ? ChatListTimeFormat.FormatSpanDuration(ended - StartedAt)
            : null;

    public bool HasDuration => DurationText is not null;

    public bool IsMonoSummary => IsCommand || (!IsFailed && HasMutedPathText);

    /// <summary>Explicit error code token extracted from a failed observation's summary/detail when present; never invented.</summary>
    public string? ErrorCode
    {
        get
        {
            if (!IsFailed) return null;
            var source = ExplicitSummary ?? DetailSummary;
            if (string.IsNullOrWhiteSpace(source)) return null;
            var match = ErrorCodePattern.Match(source);
            if (!match.Success) return null;
            var token = match.Groups["code1"].Success ? match.Groups["code1"].Value : match.Groups["code2"].Value;
            return token.Length is >= 4 and <= 48 ? token : null;
        }
    }

    public bool HasErrorCode => !string.IsNullOrEmpty(ErrorCode);

    private (string Headline, string? MutedDir) SplitTitleAndPath()
    {
        var raw = Preview ?? KindLabel;
        if (IsPlan) return (raw, null);

        // When a failed row carries an explicit error code, split cleanly into:
        //   DisplayTitle (short tool/subject before the code, red) + ErrorCodePill + MutedPathText (error details after).
        if (ErrorCode is { Length: > 0 } code)
        {
            var idx = raw.IndexOf(code, StringComparison.Ordinal);
            if (idx >= 0)
            {
                var before = raw[..idx].Trim(' ', ':', '：', '-', '·', '|', '[', ']');
                var after = raw[(idx + code.Length)..].Trim(' ', ':', '：', '-', '·', '|', '[', ']');
                if (before.Length > 0 && before.Length <= 48)
                    return (before, after.Length > 0 ? after : null);
                if (before.Length == 0 && after.Length > 0)
                    return (string.Empty, after);
                var combined = $"{before} {after}".Trim();
                return (combined.Length > 0 ? combined : KindLabel, null);
            }
        }

        // For file/edit/read tools whose text looks like a path, show filename prominently + muted directory behind it.
        if (!IsCommand && (View.Subtype is "edit" or "read" or "search" or "tool" || snapshotPaths is { Count: 1 }))
        {
            var candidate = snapshotPaths is { Count: 1 } && !HasOwnSummary ? snapshotPaths[0] : raw;
            if (TrySplitFilePath(candidate, out var fileName, out var directory))
                return (fileName, directory);
        }

        return (raw, null);
    }

    private static bool TrySplitFilePath(string text, out string fileName, out string directory)
    {
        fileName = string.Empty;
        directory = string.Empty;
        if (string.IsNullOrWhiteSpace(text) || text.Contains('\n') || text.Contains(" · ", StringComparison.Ordinal))
            return false;

        var trimmed = text.Trim();
        var sep = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        if (sep <= 0 || sep >= trimmed.Length - 1) return false;
        // Avoid splitting shell commands or prose sentences that just happen to contain a slash.
        var head = trimmed[..sep];
        var tail = trimmed[(sep + 1)..];
        if (tail.Contains(' ') || head.Contains("  ", StringComparison.Ordinal) || tail.Length > 80) return false;
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;

        fileName = tail;
        directory = head;
        return true;
    }

    public string DisplayTitle => SplitTitleAndPath().Headline;

    public bool HasDisplayTitle => !string.IsNullOrEmpty(DisplayTitle);

    public string? MutedPathText => SplitTitleAndPath().MutedDir;

    public bool HasMutedPathText => !string.IsNullOrEmpty(MutedPathText);

    public string? ErrorHeadline
    {
        get
        {
            if (!IsFailed || string.IsNullOrWhiteSpace(DetailSummary)) return null;
            var text = DetailSummary!;
            var idx = text.IndexOfAny(['\r', '\n']);
            return idx >= 0 ? text[..idx].Trim() : text;
        }
    }

    public bool HasErrorHeadline => !string.IsNullOrEmpty(ErrorHeadline);

    public string? ErrorDetailBody
    {
        get
        {
            if (!IsFailed || string.IsNullOrWhiteSpace(DetailSummary)) return null;
            var text = DetailSummary!;
            var idx = text.IndexOfAny(['\r', '\n']);
            if (idx < 0) return null;
            var rest = text[(idx + 1)..].TrimStart('\r', '\n');
            return string.IsNullOrWhiteSpace(rest) ? null : rest;
        }
    }

    public bool HasErrorDetailBody => !string.IsNullOrEmpty(ErrorDetailBody);

    public bool HasArtifactBadge => !IsPlan && !IsFailed && snapshotPaths is { Count: > 0 } && View.Subtype is "edit" or "tool";

    public string ArtifactBadgeIcon => snapshotPaths is { Count: > 0 } paths
        && paths.Any(path => ImageExtensions.Contains(Path.GetExtension(path)))
        ? "Image"
        : "File";

    public string ArtifactBadgeText => snapshotPaths is { Count: > 1 } paths
        ? paths.Count.ToString(CultureInfo.InvariantCulture)
        : string.Empty;

    public string? ArtifactToolTip => snapshotPaths is { Count: > 0 } paths
        ? string.Join(" · ", paths.Take(4).Select(path => Path.GetFileName(path) is { Length: > 0 } name ? name : path))
        : null;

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
            var parts = new List<string>(2);
            if (HasSteps && DurationText is { } duration) parts.Add(duration);
            if (IsObservedTime) parts.Add(Loc.T("Chat.List.ObservedTime"));
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
    }

    public string AccessibleText => $"{Owner?.Name} {KindLabel} {Title} {TimeText} {StatusText} {Timing} {MetaText}";
}

/// <summary>Desktop-only activity from the displayed work snapshot. Never put its text into navigation or group metadata.</summary>
public sealed class ChatListThoughtRowViewModel(MemberViewModel owner, string key) : ObservableObject
{
    private WorkItemViewModel? item;
    private bool expanded;
    private bool lastKnown;
    private bool showOwnerName = true;

    public MemberViewModel Owner { get; } = owner;
    public string Key { get; } = key;
    public string OwnerName => Owner.Name;
    public bool ShowOwnerName
    {
        get => showOwnerName;
        internal set => SetProperty(ref showOwnerName, value);
    }
    public bool ShowKindTag => false;
    public bool IsFailed => StatusIconKind == "Warning";
    public bool ShowStatusIcon => StatusIconKind != "Check";
    public string DisplayStatusIconKind => IsFailed ? "Close" : StatusIconKind;
    public bool HasErrorCode => false;
    public string? ErrorCode => null;
    public bool HasMutedPathText => false;
    public string? MutedPathText => null;
    public bool IsMonoSummary => false;
    public bool HasArtifactBadge => false;
    public string ArtifactBadgeIcon => "File";
    public string ArtifactBadgeText => string.Empty;
    public string? ArtifactToolTip => null;
    public string DisplayTitle => Preview ?? KindLabel;
    public bool HasDisplayTitle => !string.IsNullOrEmpty(DisplayTitle);
    public bool HasFailures => false;
    public string FailedBadgeText => string.Empty;
    public DateTimeOffset StartedAt => item?.StartedAt ?? default;
    public string TimeText => StartedAt.ToLocalTime().ToString("HH:mm");
    public string KindLabel => Loc.T("Work.0168");
    public string IconKind => "Sparkle";
    public string? Preview => IsExpanded ? null : item?.ThoughtPreview;
    public string? PreviewTip => null;
    public string? Detail => IsExpanded ? item?.Text : null;
    public string? CopyText => IsExpanded ? item?.Text : null;
    public bool HasCopyText => !string.IsNullOrEmpty(CopyText);
    public string? Timing => lastKnown ? Loc.T("Background.0025") : item?.IsRunning == true ? item.StatusLabel : item?.DurationText;
    public string StatusIconKind => item?.Status switch
    {
        ReceiverWorkItemStatuses.Running => lastKnown ? "More" : "Play",
        ReceiverWorkItemStatuses.Completed => "Check",
        ReceiverWorkItemStatuses.Cancelled => "Stop",
        ReceiverWorkItemStatuses.Failed => "Warning",
        _ => "More"
    };
    public string? StatusText => lastKnown && item?.Status == ReceiverWorkItemStatuses.Running
        ? Loc.T("Background.0007") : item?.StatusLabel;
    public string AccessibleText => $"{OwnerName} {KindLabel} {TimeText} {StatusText}";

    public bool IsExpanded
    {
        get => expanded;
        set
        {
            if (!SetProperty(ref expanded, value)) return;
            OnPropertyChanged(nameof(Preview));
            OnPropertyChanged(nameof(Detail));
            OnPropertyChanged(nameof(CopyText));
            OnPropertyChanged(nameof(HasCopyText));
        }
    }

    internal void Update(WorkItemViewModel? next, bool isLastKnown = false)
    {
        if (ReferenceEquals(next, item) && lastKnown == isLastKnown) return;
        var previous = item;
        var previousLastKnown = lastKnown;
        item = next;
        lastKnown = isLastKnown;
        if (next is null) expanded = false;
        if (previous is not null && next is not null && previousLastKnown == isLastKnown
            && previous.StartedAt == next.StartedAt
            && string.Equals(previous.Text, next.Text, StringComparison.Ordinal)
            && string.Equals(previous.Status, next.Status, StringComparison.Ordinal)
            && string.Equals(previous.DurationText, next.DurationText, StringComparison.Ordinal)
            && string.Equals(previous.ThoughtPreview, next.ThoughtPreview, StringComparison.Ordinal)
            && string.Equals(previous.StatusLabel, next.StatusLabel, StringComparison.Ordinal))
        {
            return;
        }
        OnPropertyChanged(string.Empty);
    }
}

public sealed record ChatListActivityTag(string IconKind, string Label, int Count)
{
    public string Text => Count > 1 ? $"{Label} ×{Count}" : Label;
    public string CountText => Count.ToString(CultureInfo.InvariantCulture);
    public string ToolTipText => Count > 1 ? $"{Label} ×{Count}" : Label;
}

/// <summary>One consecutive friend run. Keep the original row objects for expansion and locating.</summary>
public sealed class ChatListActivityGroupViewModel : ObservableObject
{
    public const int InitialVisibleLimit = 8;

    private readonly ObservableCollection<object> items;
    private readonly ObservableCollection<object> visibleItems = [];
    private bool isExpanded;
    private bool showAllItems;
    private bool showOwnerName = true;

    public ChatListActivityGroupViewModel(string key, IReadOnlyList<object> initialItems)
    {
        Key = key;
        items = new ObservableCollection<object>(initialItems);
        SyncVisibleItems();
        Tags = BuildTags();
        AppLocalization.Current.RegisterWeak(this, static target => ((ChatListActivityGroupViewModel)target).RefreshLabels());
        foreach (var row in items) Subscribe(row);
        RecomputeMetadata();
    }

    public string Key { get; private set; }
    public IReadOnlyList<object> Items => items;
    public ObservableCollection<object> VisibleItems => visibleItems;
    public bool ShowAllItems
    {
        get => showAllItems;
        set
        {
            if (!SetProperty(ref showAllItems, value)) return;
            SyncVisibleItems();
        }
    }
    public int HiddenItemCount => Math.Max(0, items.Count - visibleItems.Count);
    public bool HasHiddenItems => HiddenItemCount > 0;
    public string ShowRemainingText => HasHiddenItems ? Loc.F("Trace.Group.ShowRemaining", HiddenItemCount) : string.Empty;

    public void RevealChild(object child)
    {
        var idx = items.IndexOf(child);
        if (idx >= visibleItems.Count && !showAllItems)
            ShowAllItems = true;
    }

    private void SyncVisibleItems()
    {
        var limit = showAllItems ? items.Count : Math.Min(InitialVisibleLimit, items.Count);
        for (var i = visibleItems.Count - 1; i >= limit; i--)
            visibleItems.RemoveAt(i);
        for (var i = 0; i < limit; i++)
        {
            if (i < visibleItems.Count)
            {
                if (!ReferenceEquals(visibleItems[i], items[i]))
                    visibleItems[i] = items[i];
            }
            else
            {
                visibleItems.Add(items[i]);
            }
        }
        OnPropertyChanged(nameof(HiddenItemCount));
        OnPropertyChanged(nameof(HasHiddenItems));
        OnPropertyChanged(nameof(ShowRemainingText));
    }

    public MemberViewModel? Owner { get; private set; }
    public string? OwnerName => Owner?.Name ?? Items.OfType<ChatListBackgroundRowViewModel>().FirstOrDefault()?.Item.Owner.Name;
    public bool ShowOwnerName
    {
        get => showOwnerName;
        internal set => SetProperty(ref showOwnerName, value);
    }
    public bool ShowKindTag => true;
    public bool IsFailed => false;
    public bool HasErrorCode => false;
    public string? ErrorCode => null;
    public bool HasMutedPathText => false;
    public string? MutedPathText => null;
    public bool IsMonoSummary => false;
    public bool HasArtifactBadge => false;
    public string ArtifactBadgeIcon => "File";
    public string ArtifactBadgeText => string.Empty;
    public string? ArtifactToolTip => null;
    public string DisplayTitle => Title;
    public bool HasDisplayTitle => !string.IsNullOrEmpty(DisplayTitle);
    public int FailureCount { get; private set; }
    public bool HasFailures => FailureCount > 0;
    public string FailedBadgeText => HasFailures ? Loc.F("Trace.Group.FailedBadge", FailureCount) : string.Empty;
    public bool ShowStatusIcon => StatusIconKind is not "Check" and not "Warning";
    public string DisplayStatusIconKind => StatusIconKind == "Warning" ? "Close" : StatusIconKind;
    public string TimeText => items.Count == 0 ? string.Empty : items[0] switch
    {
        ChatListActivityRowViewModel tool => tool.TimeText,
        ChatListThoughtRowViewModel thought => thought.TimeText,
        ChatListBackgroundRowViewModel background => background.TimeText,
        MessageItemViewModel message => message.TimeText,
        _ => throw new InvalidOperationException()
    };

    /// <summary>
    /// Updates the grouped items in place so newly appended activities or messages preserve the group's
    /// WPF container, child containers, and inner scroll position instead of recreating the row at offset 0.
    /// </summary>
    internal void UpdateItems(string nextKey, IReadOnlyList<object> run)
    {
        if (!string.Equals(Key, nextKey, StringComparison.Ordinal))
        {
            Key = nextKey;
            OnPropertyChanged(nameof(Key));
        }

        var same = items.Count == run.Count;
        if (same)
        {
            for (var index = 0; index < run.Count; index++)
            {
                if (!ReferenceEquals(items[index], run[index]))
                {
                    same = false;
                    break;
                }
            }
        }
        if (same) return;

        var retained = run.ToHashSet(ReferenceEqualityComparer.Instance);
        for (var index = items.Count - 1; index >= 0; index--)
        {
            if (!retained.Contains(items[index]))
            {
                Unsubscribe(items[index]);
                items.RemoveAt(index);
            }
        }

        for (var index = 0; index < run.Count; index++)
        {
            if (index < items.Count && ReferenceEquals(items[index], run[index])) continue;
            var existing = -1;
            for (var scan = index + 1; scan < items.Count; scan++)
            {
                if (ReferenceEquals(items[scan], run[index]))
                {
                    existing = scan;
                    break;
                }
            }

            if (existing >= 0)
            {
                items.Move(existing, index);
            }
            else
            {
                Subscribe(run[index]);
                items.Insert(index, run[index]);
            }
        }

        SyncVisibleItems();
        RecomputeMetadata();
        OnPropertyChanged(nameof(Owner));
        OnPropertyChanged(nameof(OwnerName));
        OnPropertyChanged(nameof(TimeText));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(CompactCount));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(HasDuration));
        OnPropertyChanged(nameof(HasPartialDuration));
        OnPropertyChanged(nameof(Timing));
        OnPropertyChanged(nameof(FailureCount));
        OnPropertyChanged(nameof(HasFailures));
        OnPropertyChanged(nameof(FailedBadgeText));
        RefreshTags();
        OnPropertyChanged(nameof(StatusIconKind));
        OnPropertyChanged(nameof(DisplayStatusIconKind));
        OnPropertyChanged(nameof(ShowStatusIcon));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(SummaryPreview));
        OnPropertyChanged(nameof(HasSummaryPreview));
        OnPropertyChanged(nameof(PreviewTip));
        OnPropertyChanged(nameof(AccessibleText));
    }

    private void Subscribe(object row)
    {
        switch (row)
        {
            case ChatListBackgroundRowViewModel background:
                PropertyChangedEventManager.AddHandler(background.Item, OnActivityChanged, nameof(BackgroundTaskItemViewModel.Row));
                break;
            case ChatListActivityRowViewModel activity:
                PropertyChangedEventManager.AddHandler(activity, OnActivityChanged, nameof(ChatListActivityRowViewModel.Preview));
                break;
            case ChatListThoughtRowViewModel thought:
                PropertyChangedEventManager.AddHandler(thought, OnActivityChanged, nameof(ChatListThoughtRowViewModel.StatusIconKind));
                break;
        }
    }

    private void Unsubscribe(object row)
    {
        switch (row)
        {
            case ChatListBackgroundRowViewModel background:
                PropertyChangedEventManager.RemoveHandler(background.Item, OnActivityChanged, nameof(BackgroundTaskItemViewModel.Row));
                break;
            case ChatListActivityRowViewModel activity:
                PropertyChangedEventManager.RemoveHandler(activity, OnActivityChanged, nameof(ChatListActivityRowViewModel.Preview));
                break;
            case ChatListThoughtRowViewModel thought:
                PropertyChangedEventManager.RemoveHandler(thought, OnActivityChanged, nameof(ChatListThoughtRowViewModel.StatusIconKind));
                break;
        }
    }

    private void RecomputeMetadata()
    {
        Owner = items.Select(row => row switch
        {
            ChatListActivityRowViewModel tool => tool.Owner,
            ChatListThoughtRowViewModel thought => thought.Owner,
            MessageItemViewModel message => message.Author,
            _ => null
        }).FirstOrDefault(member => member is not null);

        FailureCount = items.Count(ChatListTimeFormat.IsFailedRow);

        // Group duration is the wall-clock span from the first item's start to the last item's end — never the sum.
        var (minStart, maxEnd) = ChatListTimeFormat.ComputeTimeSpan(items);
        if (minStart is { } start && maxEnd is { } end && end > start)
        {
            DurationText = ChatListTimeFormat.FormatSpanDuration(end - start);
            HasPartialDuration = false;
        }
        else
        {
            long? maxMs = null;
            foreach (var item in items.OfType<ChatListActivityRowViewModel>())
            {
                if (item.View.DurationMs is > 0 and var ms && (maxMs is null || ms > maxMs))
                    maxMs = ms;
            }
            DurationText = maxMs is { } fallbackMs ? ChatListTimeFormat.FormatMsDuration(fallbackMs) : null;
            HasPartialDuration = false;
        }
    }

    private void OnActivityChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is ChatListActivityRowViewModel && string.IsNullOrEmpty(args.PropertyName))
        {
            RecomputeMetadata();
            OnPropertyChanged(nameof(DurationText));
            OnPropertyChanged(nameof(HasDuration));
            OnPropertyChanged(nameof(HasPartialDuration));
            OnPropertyChanged(nameof(Timing));
            OnPropertyChanged(nameof(FailureCount));
            OnPropertyChanged(nameof(HasFailures));
            OnPropertyChanged(nameof(FailedBadgeText));
        }
        OnPropertyChanged(nameof(OwnerName));
        OnPropertyChanged(nameof(TimeText));
        RefreshTags();
        OnPropertyChanged(nameof(StatusIconKind));
        OnPropertyChanged(nameof(DisplayStatusIconKind));
        OnPropertyChanged(nameof(ShowStatusIcon));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(SummaryPreview));
        OnPropertyChanged(nameof(HasSummaryPreview));
        OnPropertyChanged(nameof(PreviewTip));
        OnPropertyChanged(nameof(AccessibleText));
    }

    private void RefreshLabels()
    {
        RefreshTags();
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(CompactCount));
        OnPropertyChanged(nameof(FailedBadgeText));
        OnPropertyChanged(nameof(ShowRemainingText));
        OnPropertyChanged(nameof(SummaryPreview));
        OnPropertyChanged(nameof(HasSummaryPreview));
        OnPropertyChanged(nameof(PreviewTip));
        OnPropertyChanged(nameof(AccessibleText));
    }

    private void RefreshTags()
    {
        var next = BuildTags();
        if (Tags.SequenceEqual(next)) return;
        Tags = next;
        OnPropertyChanged(nameof(Tags));
        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(PreviewTip));
    }

    public string Title => Loc.F("Chat.List.AggregatedTools", Items.Count);
    public string IconKind => "Layers";
    public string KindLabel => Title;
    public string CompactCount => Loc.F("Chat.List.ActivityCountShort", Items.Count);
    public string Preview => string.Join(" · ", Tags.Select(tag => tag.Text));

    /// <summary>
    /// Short non-thought summary shown beside the group's tags when space allows. Never reads from
    /// <see cref="ChatListThoughtRowViewModel"/> so thought disclosure and accessibility boundaries stay intact.
    /// </summary>
    public string? SummaryPreview
    {
        get
        {
            for (var index = Items.Count - 1; index >= 0; index--)
            {
                if (Items[index] is MessageItemViewModel message && !string.IsNullOrWhiteSpace(message.ListPreviewLine))
                    return message.ListPreviewLine;
            }
            foreach (var item in Items)
            {
                if (item is ChatListBackgroundRowViewModel background && !string.IsNullOrWhiteSpace(background.Title))
                    return background.Title;
            }
            foreach (var item in Items)
            {
                if (item is ChatListActivityRowViewModel activity && activity.HasExplicitSummary && !string.IsNullOrWhiteSpace(activity.Preview))
                    return activity.Preview;
            }
            return null;
        }
    }

    public bool HasSummaryPreview => !string.IsNullOrWhiteSpace(SummaryPreview);
    public string PreviewTip => HasSummaryPreview ? $"{Preview} — {SummaryPreview}" : Preview;

    public IReadOnlyList<ChatListActivityTag> Tags { get; private set; }

    // Count by category in first-occurrence order. The original Items stay in chronological order.
    private ChatListActivityTag[] BuildTags() => ChatListTimeFormat.BuildCompactTags(Items);

    public string? DurationText { get; private set; }
    public bool HasDuration => DurationText is not null;
    public bool HasPartialDuration { get; private set; }
    public string? Timing => HasPartialDuration ? Loc.T("Chat.List.PartialDuration") : DurationText;
    public string StatusIconKind
    {
        get
        {
            var status = "Check";
            foreach (var row in Items)
            {
                var icon = row switch
                {
                    ChatListActivityRowViewModel tool => tool.StatusIconKind,
                    ChatListThoughtRowViewModel thought => thought.StatusIconKind,
                    ChatListBackgroundRowViewModel background => background.Item.StatusKey switch
                    {
                        ReceiverWorkItemStatuses.Failed => "Warning",
                        ReceiverWorkItemStatuses.Running => "Play",
                        ReceiverWorkItemStatuses.Cancelled => "Stop",
                        ReceiverWorkItemStatuses.Completed => "Check",
                        _ => "More"
                    },
                    MessageItemViewModel { IsFailed: true } => "Warning",
                    _ => "Check"
                };
                if (icon == "Warning") return icon;
                if (icon == "Play" || status == "Check") status = icon;
            }
            return status;
        }
    }
    public string StatusText => Loc.T($"Chat.List.Status.{StatusIconKind}");
    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (!SetProperty(ref isExpanded, value)) return;
            if (!value && showAllItems) ShowAllItems = false;
        }
    }
    public string AccessibleText => $"{OwnerName} {Title} {Preview} {TimeText} {StatusText} {DurationText}";
}

/// <summary>
/// An earlier finished phase folded into one summary line. The counts come from the rows that would
/// otherwise be shown, so a folded phase never claims more than the list actually holds.
/// </summary>
public sealed class ChatListCollapsedPhaseViewModel : ObservableObject
{
    private ChatListPhaseRowViewModel phase;
    private IReadOnlyList<object> rows;
    private string lastTitle;
    private string lastTimeText;
    private string? lastDurationText;
    private int messageCount;
    private int activityCount;
    private int failureCount;
    private IReadOnlyList<ChatListActivityTag> tags;

    public ChatListCollapsedPhaseViewModel(ChatListPhaseRowViewModel phase, IReadOnlyList<object> rows)
    {
        this.phase = phase;
        this.rows = rows;
        lastTitle = phase.Title;
        lastTimeText = phase.TimeText;
        lastDurationText = phase.DisplayDurationText;
        messageCount = CountMessages(rows);
        activityCount = CountActivities(rows);
        failureCount = rows.Count(ChatListTimeFormat.IsFailedRow);
        tags = ChatListTimeFormat.BuildCompactTags(rows);
        AppLocalization.Current.RegisterWeak(this, static target => ((ChatListCollapsedPhaseViewModel)target).RefreshLabels());
    }

    public ChatListPhaseRowViewModel Phase => phase;

    /// <summary>The rows this line stands for; the view shows them again when the line is expanded.</summary>
    public IReadOnlyList<object> Rows => rows;

    public string Title => Phase.Title;

    public string TimeText => Phase.TimeText;

    public int MessageCount => messageCount;

    public int ActivityCount => activityCount;

    public int FailureCount => failureCount;

    public bool HasFailures => failureCount > 0;

    public string HeaderIconKind => HasFailures ? "Warning" : "Check";

    public string SummaryText => Loc.F("Chat.List.PhaseCollapsedSummary", MessageCount, ActivityCount);

    public string MetaText => !string.IsNullOrEmpty(Phase.MetaText) ? Phase.MetaText : SummaryText;

    public string? FailureMetaText => HasFailures ? Loc.F("Trace.Header.FailuresCount", failureCount) : null;

    public bool HasFailureMetaSeparator => !string.IsNullOrEmpty(MetaText) && HasFailures;

    public IReadOnlyList<ChatListActivityTag> Tags => tags;

    public bool HasDuration => Phase.DisplayDurationText is not null;

    public string? DurationText => Phase.DisplayDurationText;

    public string AccessibleText => HasFailures
        ? $"{Title}，{TimeText}，{MetaText}，{FailureMetaText}"
        : $"{Title}，{TimeText}，{SummaryText}";

    internal void Update(ChatListPhaseRowViewModel nextPhase, IReadOnlyList<object> nextRows)
    {
        var previousPhase = phase;
        phase = nextPhase;
        rows = nextRows;

        var nextTitle = nextPhase.Title;
        var nextTimeText = nextPhase.TimeText;
        var nextDurationText = nextPhase.DisplayDurationText;
        var nextMessages = CountMessages(nextRows);
        var nextActivities = CountActivities(nextRows);
        var nextFailures = nextRows.Count(ChatListTimeFormat.IsFailedRow);
        var nextTags = ChatListTimeFormat.BuildCompactTags(nextRows);

        if (ReferenceEquals(previousPhase, nextPhase)
            && string.Equals(lastTitle, nextTitle, StringComparison.Ordinal)
            && string.Equals(lastTimeText, nextTimeText, StringComparison.Ordinal)
            && string.Equals(lastDurationText, nextDurationText, StringComparison.Ordinal)
            && messageCount == nextMessages
            && activityCount == nextActivities
            && failureCount == nextFailures
            && tags.SequenceEqual(nextTags))
        {
            return;
        }

        lastTitle = nextTitle;
        lastTimeText = nextTimeText;
        lastDurationText = nextDurationText;
        messageCount = nextMessages;
        activityCount = nextActivities;
        failureCount = nextFailures;
        tags = nextTags;
        OnPropertyChanged(string.Empty);
    }

    private void RefreshLabels()
    {
        lastTimeText = phase.TimeText;
        OnPropertyChanged(string.Empty);
    }

    private static int CountMessages(IReadOnlyList<object> source)
    {
        var count = 0;
        for (var index = 0; index < source.Count; index++)
            if (source[index] is MessageItemViewModel) count++;
        return count;
    }

    private static int CountActivities(IReadOnlyList<object> source)
    {
        var count = 0;
        for (var index = 0; index < source.Count; index++)
            if (source[index] is ChatListActivityRowViewModel or ChatListActivityGroupViewModel or ChatListBackgroundRowViewModel) count++;
        return count;
    }
}
