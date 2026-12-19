using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using HarnessHub.Client.ViewModels.Members;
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
public sealed class ChatListPhaseRowViewModel : ObservableObject
{
    private const int MaxSegments = 12;
    private SessionTaskViewModel task;
    private IReadOnlyList<ChatListPhaseSegment> segments;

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
    public IReadOnlyList<ChatListPhaseSegment> Segments => segments;

    public string? DurationText => Task.DurationText;

    public bool HasDuration => Task.DurationText is not null;

    public string AccessibleText => Loc.F("Chat.List.PhaseAccessible", Title, TimeText, OriginText);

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

/// <summary>One piece of a phase progress bar: finished, running now, or not started.</summary>
public sealed record ChatListPhaseSegment(bool IsDone, bool IsCurrent);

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
    private string? snapshotSummary;
    private string? snapshotDetail;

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

    internal void AttachSnapshotSummary(string? value, string? detail = null)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var normalizedDetail = string.IsNullOrWhiteSpace(detail) ? null : detail.TrimEnd('\r', '\n');
        if (string.Equals(snapshotSummary, normalized, StringComparison.Ordinal)
            && string.Equals(snapshotDetail, normalizedDetail, StringComparison.Ordinal))
        {
            return;
        }
        snapshotSummary = normalized;
        snapshotDetail = normalizedDetail;
        OnPropertyChanged(nameof(HasExplicitSummary));
        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(PreviewTip));
        OnPropertyChanged(nameof(DetailSummary));
        OnPropertyChanged(nameof(CopyText));
        OnPropertyChanged(nameof(HasCopyText));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(AccessibleText));
    }

    private void RefreshLabels()
    {
        OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StepsText));
        OnPropertyChanged(nameof(Timing));
        OnPropertyChanged(nameof(MetaText));
        OnPropertyChanged(nameof(HasExplicitSummary));
        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(PreviewTip));
        OnPropertyChanged(nameof(DetailSummary));
        OnPropertyChanged(nameof(CopyText));
        OnPropertyChanged(nameof(HasCopyText));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(AccessibleText));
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
            "read" or "search" => "Search",
            "fetch" => "Globe",
            _ => "Activity"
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
        var parts = new List<string>(4) { KindLabel };
        if (includeSteps && View.StepsTotal is > 0 && StepsText is { Length: > 0 } steps) parts.Add(steps);
        if (!string.IsNullOrWhiteSpace(StatusText)) parts.Add(StatusText);
        if (DurationText is { Length: > 0 } duration) parts.Add(duration);
        return string.Join(" · ", parts);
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

    public string StatusIconKind => View.Status switch
    {
        "observed" => "Info",
        ReceiverWorkItemStatuses.Failed => "Warning",
        ReceiverWorkItemStatuses.Cancelled => "Stop",
        _ => IsCompleted ? "Check" : IsRunning ? "Play" : "More"
    };

    public string StatusText => Loc.T($"Chat.List.Status.{StatusIconKind}");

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

    public MemberViewModel Owner { get; } = owner;
    public string Key { get; } = key;
    public string OwnerName => Owner.Name;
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
}

/// <summary>One consecutive friend run. Keep the original row objects for expansion and locating.</summary>
public sealed class ChatListActivityGroupViewModel : ObservableObject
{
    private readonly ObservableCollection<object> items;
    private bool isExpanded;

    public ChatListActivityGroupViewModel(string key, IReadOnlyList<object> initialItems)
    {
        Key = key;
        items = new ObservableCollection<object>(initialItems);
        Tags = BuildTags();
        AppLocalization.Current.RegisterWeak(this, static target => ((ChatListActivityGroupViewModel)target).RefreshLabels());
        foreach (var row in items) Subscribe(row);
        RecomputeMetadata();
    }

    public string Key { get; private set; }
    public IReadOnlyList<object> Items => items;
    public MemberViewModel? Owner { get; private set; }
    public string? OwnerName => Owner?.Name ?? Items.OfType<ChatListBackgroundRowViewModel>().FirstOrDefault()?.Item.Owner.Name;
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

        RecomputeMetadata();
        OnPropertyChanged(nameof(Owner));
        OnPropertyChanged(nameof(OwnerName));
        OnPropertyChanged(nameof(TimeText));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(CompactCount));
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(HasDuration));
        OnPropertyChanged(nameof(HasPartialDuration));
        OnPropertyChanged(nameof(Timing));
        RefreshTags();
        OnPropertyChanged(nameof(StatusIconKind));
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

        var durations = items.OfType<ChatListActivityRowViewModel>().Select(item => item.View.DurationMs).ToList();
        if (durations.Count == items.Count && durations.Any(duration => duration.HasValue))
        {
            var total = durations.Sum() ?? 0;
            DurationText = total < 1000 ? $"{total}ms" : $"{total / 1000.0:0.0}s";
            HasPartialDuration = durations.Any(duration => duration is null);
        }
        else
        {
            DurationText = null;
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
        }
        OnPropertyChanged(nameof(OwnerName));
        OnPropertyChanged(nameof(TimeText));
        RefreshTags();
        OnPropertyChanged(nameof(StatusIconKind));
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
        OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(CompactCount));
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
            if (Items.Any(item => item is ChatListActivityRowViewModel))
            {
                var suffix = DurationText ?? Timing;
                return string.IsNullOrWhiteSpace(suffix) ? StatusText : $"{StatusText} · {suffix}";
            }
            return null;
        }
    }

    public bool HasSummaryPreview => !string.IsNullOrWhiteSpace(SummaryPreview);
    public string PreviewTip => HasSummaryPreview ? $"{Preview} — {SummaryPreview}" : Preview;

    public IReadOnlyList<ChatListActivityTag> Tags { get; private set; }

    // Count by category in first-occurrence order. The original Items stay in chronological order.
    private ChatListActivityTag[] BuildTags() => Items.Select(row => row switch
    {
        ChatListActivityRowViewModel tool => (tool.IconKind, tool.KindLabel),
        ChatListThoughtRowViewModel thought => (thought.IconKind, thought.KindLabel),
        ChatListBackgroundRowViewModel background => (background.TagIcon, background.KindLabel),
        MessageItemViewModel { ReplyToMessageId: not null } => ("Reply", Loc.T("Chat.0063")),
        MessageItemViewModel { IsReply: true } => ("Reply", Loc.T("Chat.0174")),
        _ => ("Chat", Loc.T("Chat.List.Messages"))
    }).CountBy(category => category)
      .Select(pair => new ChatListActivityTag(pair.Key.Item1, pair.Key.Item2, pair.Value)).ToArray();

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
        set => SetProperty(ref isExpanded, value);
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

    public ChatListCollapsedPhaseViewModel(ChatListPhaseRowViewModel phase, IReadOnlyList<object> rows)
    {
        this.phase = phase;
        this.rows = rows;
        lastTitle = phase.Title;
        lastTimeText = phase.TimeText;
        lastDurationText = phase.DurationText;
        messageCount = CountMessages(rows);
        activityCount = CountActivities(rows);
        AppLocalization.Current.RegisterWeak(this, static target => ((ChatListCollapsedPhaseViewModel)target).RefreshLabels());
    }

    public ChatListPhaseRowViewModel Phase => phase;

    /// <summary>The rows this line stands for; the view shows them again when the line is expanded.</summary>
    public IReadOnlyList<object> Rows => rows;

    public string Title => Phase.Title;

    public string TimeText => Phase.TimeText;

    public int MessageCount => messageCount;

    public int ActivityCount => activityCount;

    public string SummaryText => Loc.F("Chat.List.PhaseCollapsedSummary", MessageCount, ActivityCount);

    public bool HasDuration => Phase.HasDuration;

    public string? DurationText => Phase.DurationText;

    public string AccessibleText => $"{Title}，{TimeText}，{SummaryText}";

    internal void Update(ChatListPhaseRowViewModel nextPhase, IReadOnlyList<object> nextRows)
    {
        var previousPhase = phase;
        phase = nextPhase;
        rows = nextRows;

        var nextTitle = nextPhase.Title;
        var nextTimeText = nextPhase.TimeText;
        var nextDurationText = nextPhase.DurationText;
        var nextMessages = CountMessages(nextRows);
        var nextActivities = CountActivities(nextRows);

        if (ReferenceEquals(previousPhase, nextPhase)
            && string.Equals(lastTitle, nextTitle, StringComparison.Ordinal)
            && string.Equals(lastTimeText, nextTimeText, StringComparison.Ordinal)
            && string.Equals(lastDurationText, nextDurationText, StringComparison.Ordinal)
            && messageCount == nextMessages
            && activityCount == nextActivities)
        {
            return;
        }

        lastTitle = nextTitle;
        lastTimeText = nextTimeText;
        lastDurationText = nextDurationText;
        messageCount = nextMessages;
        activityCount = nextActivities;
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
