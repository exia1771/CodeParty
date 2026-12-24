using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Overview.Work;

/// <summary>Whose session a row belongs to. Captured on the UI thread; colours are plain values.</summary>
public sealed record WorkOwner(Guid AgentId, string Name, string Initial, Color StartColor, Color EndColor, ImageSource? Image, bool IsCurrent)
{
    /// <summary>"上次" when the route has since changed receiver instance / generation or is no longer live.</summary>
    public string StateText => IsCurrent ? string.Empty : Loc.T("Chat.0073");
}

/// <summary>A git worktree a friend's session works in (receiver-reported; R2 2026-11-10).</summary>
public sealed record WorkWorktree(string Path, string? Branch, string? Head)
{
    public string Name => System.IO.Path.GetFileName(Path.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : Path;
}

/// <summary>
/// Header above a group of changed files: the worktree (name, branch, path) and the friends using it, or — outside any
/// worktree — just the friends working here.
/// </summary>
public sealed class WorkFileGroupHeader(WorkWorktree? worktree, IReadOnlyList<WorkOwner> owners, bool anyWorktree,
    string? host = null, bool isExpanded = true) : HarnessHub.Client.Behaviors.IStableItem, INotifyPropertyChanged
{
    public WorkWorktree? Worktree { get; } = worktree;
    public IReadOnlyList<WorkOwner> Owners { get; } = owners;
    public bool HasWorktree => Worktree is not null;

    private bool expanded = isExpanded;

    /// <summary>Whether this branch/worktree group shows its changed files.</summary>
    public bool IsExpanded
    {
        get => expanded;
        private set
        {
            if (expanded == value) return;
            expanded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToggleText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccessibleName)));
        }
    }

    public string ToggleText => IsExpanded ? Loc.T("Work.0106") : Loc.T("Work.0107");
    public ICommand ToggleCommand => toggleCommand ??= new RelayCommand(() => IsExpanded = !IsExpanded);
    private ICommand? toggleCommand;
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>With worktrees elsewhere, the group outside them is named so the two are not confused.</summary>
    public string Title => Worktree?.Name ?? (anyWorktree ? Loc.T("Work.0108") : Loc.T("Work.0109"));
    public string? BranchText => Worktree?.Branch is { Length: > 0 } branch ? branch : null;
    public string? PathText => Worktree is { } worktree ? (host is { Length: > 0 } ? $"{host} · " : string.Empty) + worktree.Path
        : anyWorktree ? Loc.T("Work.0110") : null;
    public string OwnerNames => string.Join("、", Owners.Select(owner => owner.Name));
    public string AccessibleName => (Worktree is null ? Title : $"worktree {Title}" + (BranchText is { } branch ? Loc.F("Work.0111", branch) : string.Empty))
        + Loc.F("Work.0112", OwnerNames) + (IsExpanded ? Loc.T("Work.0113") : Loc.T("Work.0114"));

    public string StableKey => "group|" + host + "|" + (Worktree?.Path ?? string.Empty) + "|" + (BranchText ?? string.Empty)
        + "|" + string.Join(",", Owners.Select(owner => owner.AgentId.ToString("N")));

    bool HarnessHub.Client.Behaviors.IStableItem.SameContent(object previous) =>
        previous is WorkFileGroupHeader other && other.StableKey == StableKey && other.Title == Title && other.BranchText == BranchText;
}

/// <summary>One changed file row. Immutable; a newer snapshot builds new rows.</summary>
public sealed class WorkFileViewModel : HarnessHub.Client.Behaviors.IStableItem
{
    public WorkFileViewModel(WorkOwner owner, ReceiverWorkFile file, bool fresh, bool showOwner, DateTimeOffset now)
    {
        Owner = owner;
        Path = file.Path;
        PreviousPath = file.Change == ReceiverWorkFileChanges.Renamed ? file.PreviousPath : null;
        Change = file.Change;
        AddedLines = file.AddedLines;
        RemovedLines = file.RemovedLines;
        UpdatedAt = file.UpdatedAt;
        Worktree = file.Worktree is { } worktree ? new WorkWorktree(worktree.Path, worktree.Branch, worktree.Head) : null;
        IsFresh = fresh;
        ShowOwner = showOwner;
        (FileName, Directory) = WorkText.SplitPath(file.Path);
        var previousName = PreviousPath is { } previous ? WorkText.SplitPath(previous).Name : null;
        // A rename shows where it came from; a move keeps the same name, so the old folder is shown instead.
        DirectoryText = PreviousPath is null ? Directory
            : previousName == FileName ? WorkText.SplitPath(PreviousPath).Directory + " → " + (Directory.Length == 0 ? "./" : Directory)
            : previousName + " →";
        TimeText = WorkText.Clock(UpdatedAt, now);
    }

    public WorkOwner Owner { get; }

    /// <summary>The git worktree this file belongs to, as the receiver probed it (receiver-work-file-worktrees.md); null = 未提供.</summary>
    public WorkWorktree? Worktree { get; }

    public string Key => Owner.AgentId.ToString("N") + "|" + Path;
    string HarnessHub.Client.Behaviors.IStableItem.StableKey => Key;

    /// <summary>An unchanged file keeps its row across refreshes (no rebuild, no avatar reload, no pulse); a newer change replaces it.</summary>
    bool HarnessHub.Client.Behaviors.IStableItem.SameContent(object previous) => previous is WorkFileViewModel before
        && before.Owner == Owner && before.Path == Path && before.PreviousPath == PreviousPath && before.Change == Change
        && before.AddedLines == AddedLines && before.RemovedLines == RemovedLines && before.UpdatedAt == UpdatedAt
        && before.ShowOwner == ShowOwner && before.TimeText == TimeText && !IsFresh;
    public string Path { get; }
    public string? PreviousPath { get; }
    public string Change { get; }
    public string FileName { get; }
    public string Directory { get; }
    /// <summary>The dim line under the name: parent folder, or "old → " for renames.</summary>
    public string DirectoryText { get; }
    public bool HasDirectoryText => DirectoryText.Length > 0;
    public int? AddedLines { get; }
    public int? RemovedLines { get; }
    public DateTimeOffset UpdatedAt { get; }
    public bool IsFresh { get; }
    /// <summary>The pulse already played for this row (UI thread only).</summary>
    internal bool PulseConsumed { get; set; }
    public bool ShowOwner { get; }
    public bool IsLastKnown => !Owner.IsCurrent;
    public bool IsDeleted => Change == ReceiverWorkFileChanges.Deleted;
    public string ChangeLetter => WorkText.ChangeLetter(Change);
    public string ChangeLabel => WorkText.ChangeLabel(Change);
    /// <summary>Both counts unknown: one "--" instead of two.</summary>
    public bool LinesUnknown => AddedLines is null && RemovedLines is null;
    public string AddedText => WorkText.AddedLines(AddedLines);
    public string RemovedText => WorkText.RemovedLines(RemovedLines);
    public string TimeText { get; }
    public string FullTimeText => WorkText.FullTime(UpdatedAt);

    public string LinesSummary => LinesUnknown ? Loc.T("Work.0115")
        : Loc.F("Work.0116", (AddedLines is { } added ? added.ToString(CultureInfo.InvariantCulture) : Loc.T("Update.0057")), (RemovedLines is { } removed ? removed.ToString(CultureInfo.InvariantCulture) : Loc.T("Update.0057")));

    /// <summary>Hover / keyboard-focus tip: full path, origin of a rename, counts, time and owner.</summary>
    public string TipText => Path + (PreviousPath is { } previous ? Loc.T("Work.0117") + previous : string.Empty)
        + $"\n{ChangeLabel} · {LinesSummary}\n{FullTimeText}" + (ShowOwner ? " · " + Owner.Name : string.Empty) + (IsLastKnown ? Loc.T("Work.0118") : string.Empty);

    public string AccessibleName => $"{ChangeLabel} {Path}" + (PreviousPath is { } previous ? Loc.F("Work.0119", previous) : string.Empty)
        + $"，{LinesSummary}，{FullTimeText}" + (ShowOwner ? $"，{Owner.Name}" : string.Empty) + (IsLastKnown ? Loc.T("Work.0120") : string.Empty);
}

/// <summary>One observed activity in a step's timeline. Running items tick their elapsed time.</summary>
public sealed class WorkItemViewModel : ObservableObject, HarnessHub.Client.Behaviors.IStableItem
{
    private readonly ReceiverWorkItem item;
    private readonly bool live;
    private bool isExpanded;
    private bool isHighlighted;
    private string durationText;

    public WorkItemViewModel(ReceiverWorkItem item, DateTimeOffset stepStart, bool live, DateTimeOffset now)
    {
        this.item = item;
        this.live = live;
        OffsetText = item.StartedAt == default ? string.Empty : WorkText.Offset(item.StartedAt - stepStart);
        Paths = item.Paths;
        durationText = ComputeDuration(now);
        ObserveLanguage();
    }

    internal ReceiverWorkItem Source => item;
    public string Id => item.Id;
    public DateTimeOffset StartedAt => item.StartedAt;
    public string Kind => item.Kind;
    public string KindLabel => WorkText.KindLabel(item.Kind);
    public string KindIcon => WorkText.KindIcon(item.Kind);
    private string? ResolvedTitle => ResolveSystemOrLiveTitle(item);
    public string Title => string.IsNullOrWhiteSpace(ResolvedTitle) ? KindLabel : ResolvedTitle!;
    public string? ActivityTitle => !string.IsNullOrWhiteSpace(ResolvedTitle) ? ResolvedTitle : HasCommand ? null : Paths.FirstOrDefault();
    /// <summary>Small kind label before a native title; empty when the title is the kind label itself.</summary>
    public string KindPrefix => string.IsNullOrWhiteSpace(ResolvedTitle) ? string.Empty : KindLabel + "  ";
    public string Status => item.Status;
    public string StatusLabel => WorkText.ItemStatusLabel(item.Status);
    public string StatusIcon => WorkText.ItemStatusIcon(item.Status);
    /// <summary>Only a live route animates; a last-known "running" item is not presented as still going.</summary>
    public bool IsRunning => live && item.Status == ReceiverWorkItemStatuses.Running;
    public bool IsThought => item.Kind == ReceiverWorkItemKinds.Thought;
    public bool IsCommand => item.Kind == ReceiverWorkItemKinds.Command;
    public bool IsEdit => item.Kind == ReceiverWorkItemKinds.Edit;
    public string? Command => item.Command;
    public bool HasCommand => !string.IsNullOrEmpty(item.Command);
    public string? Text => item.Text;
    public bool HasText => !string.IsNullOrEmpty(item.Text);
    /// <summary>Thought with its text withheld (show_thoughts off): the entry and its time remain.</summary>
    public bool IsTextWithheld => IsThought && !HasText;
    public string ThoughtPreview => HasText ? FirstLine(item.Text!) : Loc.T("Work.0121");
    /// <summary>Single-line collapsed summary shared across every activity kind (command, tool, thought, edit, other).</summary>
    public string SummaryText
    {
        get
        {
            if (IsThought) return ThoughtPreview;
            if (!string.IsNullOrWhiteSpace(ResolvedTitle)) return FirstLine(ResolvedTitle!);
            if (HasCommand) return FirstLine(item.Command!);
            if (HasText) return FirstLine(item.Text!);
            if (HasPaths) return Paths.Count == 1 ? Paths[0] : Loc.F("Work.0122", Paths[0], Paths.Count);
            return KindLabel;
        }
    }

    /// <summary>
    /// Resolves structured <see cref="ReceiverWorkItem.SystemLabel"/> metadata first when advertised by
    /// newer Receivers, and falls back to exact matching of legacy Receiver <c>LiveActivity</c> default
    /// titles scoped by <c>kind</c> and <c>live-</c> activity ID. Custom and unknown titles are preserved verbatim.
    /// </summary>
    internal static string? ResolveSystemOrLiveTitle(ReceiverWorkItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.SystemLabel))
        {
            var localized = item.SystemLabel.Trim() switch
            {
                ReceiverWorkSystemLabels.Waiting => Loc.T("Work.Live.Waiting"),
                ReceiverWorkSystemLabels.Thought => Loc.T("Work.Live.Thought"),
                ReceiverWorkSystemLabels.Reply => Loc.T("Work.Live.Reply"),
                ReceiverWorkSystemLabels.Plan => Loc.T("Work.Live.Plan"),
                ReceiverWorkSystemLabels.ToolPreparation => Loc.T("Work.Live.ToolPreparation"),
                _ => null
            };
            if (localized is not null)
            {
                return string.IsNullOrWhiteSpace(item.SystemDetail)
                    ? localized
                    : $"{localized} · {item.SystemDetail.Trim()}";
            }

            // Unknown future system_label: fall back to wire title verbatim.
            return item.Title;
        }

        return ResolveLiveDefaultTitle(item.Id, item.Kind, item.Title);
    }

    internal static string? ResolveLiveDefaultTitle(string? id, string kind, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return title;
        var trimmed = title.Trim();
        var isLiveActivity = !string.IsNullOrEmpty(id) && id.StartsWith("live-", StringComparison.Ordinal);
        if (kind == ReceiverWorkItemKinds.Thought)
        {
            if (trimmed is "模型思考" or "Model thinking") return Loc.T("Work.Live.Thought");
            return title;
        }

        if (kind == ReceiverWorkItemKinds.Tool && isLiveActivity)
        {
            return trimmed switch
            {
                "等待模型输出" or "Waiting for model output" => Loc.T("Work.Live.Waiting"),
                "生成回复" or "Generating reply" => Loc.T("Work.Live.Reply"),
                "生成计划" or "Generating plan" => Loc.T("Work.Live.Plan"),
                "生成工具调用" or "Preparing tool call" => Loc.T("Work.Live.ToolPreparation"),
                _ => title
            };
        }

        return title;
    }
    /// <summary>Small kind label shown before the summary when the summary does not already equal the kind label.</summary>
    public string SummaryKindPrefix => IsThought || string.Equals(SummaryText, KindLabel, StringComparison.Ordinal)
        ? string.Empty
        : KindLabel + "  ";
    public bool CanExpand => !IsTextWithheld;
    /// <summary>Non-null only while expanded so collapsed rows never instantiate heavy detail controls (TextBox, Paths).</summary>
    public WorkItemViewModel? ExpandedContent => isExpanded ? this : null;
    public IReadOnlyList<string> Paths { get; private set; }
    public bool HasPaths => Paths.Count > 0;
    public bool HasLines => IsEdit && (item.AddedLines is not null || item.RemovedLines is not null);
    public string AddedText => WorkText.AddedLines(item.AddedLines);
    public string RemovedText => WorkText.RemovedLines(item.RemovedLines);
    public string? ExitCodeText => item.ExitCode is { } code ? Loc.T("Background.0045") + code.ToString(CultureInfo.InvariantCulture) : null;
    public bool HasExitCode => item.ExitCode is not null;
    public bool IsNonZeroExit => item.ExitCode is { } code && code != 0;
    public string OffsetText { get; }
    public string StartedText => item.StartedAt == default ? WorkText.Unknown : WorkText.FullTime(item.StartedAt);
    public string? TimeTip => item.StartedAt == default ? null : Loc.T("Background.0010") + StartedText + (item.EndedAt is { } ended ? Loc.T("Work.0123") + WorkText.FullTime(ended) : string.Empty);

    public string DurationText
    {
        get => durationText;
        private set => SetProperty(ref durationText, value);
    }

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            var next = value && CanExpand;
            if (SetProperty(ref isExpanded, next))
            {
                OnPropertyChanged(nameof(ExpandedContent));
                OnPropertyChanged(nameof(ToggleName));
            }
        }
    }

    /// <summary>Highlights this item when located from the member panel's current-activity entry.</summary>
    public bool IsHighlighted
    {
        get => isHighlighted;
        set => SetProperty(ref isHighlighted, value);
    }

    public string ToggleName => IsTextWithheld ? Loc.T("Work.0121")
        : IsThought ? (IsExpanded ? Loc.T("Work.0124") : Loc.T("Work.0125"))
        : IsExpanded ? Loc.F("Work.0126", KindLabel) : Loc.F("Work.0127", KindLabel);

    string HarnessHub.Client.Behaviors.IStableItem.StableKey => item.Id;

    /// <summary>A refresh of the same activity keeps any expanded node (command, tool, thought, edit, other) open.</summary>
    void HarnessHub.Client.Behaviors.IStableItem.CarryFrom(object previous)
    {
        if (previous is not WorkItemViewModel before) return;
        if (before.IsExpanded && CanExpand) IsExpanded = true;
        if (before.IsHighlighted) IsHighlighted = true;
        // Same files: keep the previous list instance so the file rows are not regenerated on every poll
        // (a fresh list re-created them and the timeline visibly jumped, 2026-11-08 user: “像是重新渲染了”).
        if (before.Paths.SequenceEqual(Paths, StringComparer.Ordinal)) Paths = before.Paths;
    }

    bool HarnessHub.Client.Behaviors.IStableItem.SameContent(object previous) =>
        !IsRunning
        && previous is WorkItemViewModel before
        && before.Id == Id
        && before.Kind == Kind
        && before.Status == Status
        && before.live == live
        && before.Title == Title
        && before.item.SystemLabel == item.SystemLabel
        && before.item.SystemDetail == item.SystemDetail
        && before.Command == Command
        && before.Text == Text
        && before.StartedAt == StartedAt
        && before.item.EndedAt == item.EndedAt
        && before.item.DurationMs == item.DurationMs
        && before.DurationText == DurationText
        && before.item.ExitCode == item.ExitCode
        && before.item.AddedLines == item.AddedLines
        && before.item.RemovedLines == item.RemovedLines
        && before.OffsetText == OffsetText
        && before.Paths.SequenceEqual(Paths, StringComparer.Ordinal);

    public string AccessibleName => $"{KindLabel}：{Title}，{StatusLabel}" + (HasExitCode ? "，" + ExitCodeText : string.Empty)
        + (DurationText == WorkText.Unknown ? string.Empty : Loc.T("Work.0128") + DurationText) + "，" + OffsetText;

    public void Tick(DateTimeOffset now)
    {
        if (IsRunning && item.EndedAt is null) DurationText = ComputeDuration(now);
    }

    private string ComputeDuration(DateTimeOffset now)
    {
        if (IsRunning && item.EndedAt is null)
            return WorkText.Duration(TimeSpan.FromMilliseconds(Math.Max(item.DurationMs ?? 0, (now - item.StartedAt).TotalMilliseconds)));
        if (item.DurationMs is { } ms) return WorkText.Duration(TimeSpan.FromMilliseconds(ms));
        if (item.EndedAt is { } ended) return WorkText.Duration(ended - item.StartedAt);
        return WorkText.Unknown;
    }

    private static string FirstLine(string text)
    {
        var line = text.TrimStart().Split('\n', 2)[0].TrimEnd('\r');
        return line.Length > 120 ? line[..120] + "…" : line;
    }
}

/// <summary>One entry of a friend's plan, with the activity the receiver attributed to it.</summary>
public sealed class WorkPlanEntryViewModel : HarnessHub.Client.Behaviors.IStableItem
{
    public WorkPlanEntryViewModel(WorkOwner owner, string sessionKey, ReceiverWorkPlanEntry entry, int index, int total,
        ReceiverWorkStep? step, DateTimeOffset now)
    {
        Owner = owner;
        SessionKey = sessionKey;
        Id = entry.Id;
        Text = entry.Text;
        Status = entry.Status;
        Index = index;
        Total = total;
        StartedAt = entry.StartedAt;
        CompletedAt = entry.CompletedAt;
        ItemsTruncated = step?.ItemsTruncated == true;
        var stepStart = entry.StartedAt ?? step?.Items.Select(item => (DateTimeOffset?)item.StartedAt).Min() ?? now;
        Items = OldestFirst(step?.Items ?? []).Select(item => new WorkItemViewModel(item, stepStart, owner.IsCurrent, now)).ToArray();
        CurrentActivity = Items.LastOrDefault(item => item.IsRunning);
        StepStart = Items.Count > 0 || entry.StartedAt is not null ? stepStart : null;
    }

    internal WorkPlanEntryViewModel(WorkOwner owner, string sessionKey, ReceiverWorkActivity activity, DateTimeOffset now)
    {
        Owner = owner;
        SessionKey = sessionKey;
        Id = string.Empty; // The contract requires real plan entry IDs to be nonempty.
        Text = Loc.T("Chat.0100");
        Status = string.Empty;
        ItemsTruncated = activity.ItemsTruncated;
        StepStart = activity.Items.Select(item => (DateTimeOffset?)item.StartedAt).Min();
        Items = OldestFirst(activity.Items).Select(item => new WorkItemViewModel(item, StepStart ?? now, owner.IsCurrent, now)).ToArray();
        CurrentActivity = Items.LastOrDefault(item => item.IsRunning);
    }

    /// <summary>
    /// Timelines read oldest to newest (2026-11-08 user: new activity appends at the bottom and must not
    /// push what is being read). Equal starts keep the receiver's original order as a stable tie-break.
    /// Truncation drops the oldest, so the “更早的活动已省略” note sits above the list.
    /// </summary>
    private static IEnumerable<ReceiverWorkItem> OldestFirst(IReadOnlyList<ReceiverWorkItem> items) =>
        items.Select((item, index) => (item, index)).OrderBy(pair => pair.item.StartedAt).ThenBy(pair => pair.index)
            .Select(pair => pair.item);

    public WorkOwner Owner { get; }
    public string SessionKey { get; }
    public string Id { get; }
    public string Text { get; }
    public string Status { get; }
    public int Index { get; }
    public int Total { get; }
    public DateTimeOffset? StartedAt { get; }
    public DateTimeOffset? CompletedAt { get; }
    public DateTimeOffset? StepStart { get; }
    public IReadOnlyList<WorkItemViewModel> Items { get; }
    public bool ItemsTruncated { get; }
    public bool IsCompleted => Status == ReceiverWorkPlanStatuses.Completed;
    public bool IsInProgress => Status == ReceiverWorkPlanStatuses.InProgress;
    public bool IsPending => !IsCompleted && !IsInProgress;
    /// <summary>The highlighted, animated entry: in progress on a live route.</summary>
    public bool IsActive => IsInProgress && Owner.IsCurrent;
    /// <summary>In progress when last seen, but the route is no longer current.</summary>
    public bool IsLastActive => IsInProgress && !Owner.IsCurrent;
    public bool IsPlanStep => Id.Length > 0;
    public string StatusLabel => !IsPlanStep ? (Owner.IsCurrent ? Loc.T("Work.0129") : Loc.T("Background.0025"))
        : IsLastActive ? Loc.T("Work.0130") : WorkText.PlanStatusLabel(Status);
    public string IndexText => Index.ToString(CultureInfo.InvariantCulture);
    public bool IsFirst => Index == 1;
    public bool IsLast => Index == Total;
    public string StepText => IsPlanStep ? $"Step {Index} of {Total}" : Loc.T("Work.0131");
    public string TimelineName => IsPlanStep ? Loc.F("Work.0132", StepText) : Text;
    public string EmptyActivityText => IsPlanStep ? Loc.T("Work.0133") : Loc.T("Work.0134");
    public bool HasActivity => Items.Count > 0;
    public string ActivityText => Items.Count == 0 ? string.Empty : Items.Count.ToString(CultureInfo.InvariantCulture) + (ItemsTruncated ? "+" : string.Empty);
    public int RunningCount => Items.Count(item => item.IsRunning);
    public WorkItemViewModel? CurrentActivity { get; }
    public bool HasRunningActivity => CurrentActivity is not null;
    public string RunningActivityState => CurrentActivity is { } activity
        ? $"{activity.KindLabel} · {activity.StatusLabel}" + (RunningCount > 1 ? Loc.F("Chat.0093", RunningCount - 1) : string.Empty)
        : string.Empty;

    string HarnessHub.Client.Behaviors.IStableItem.StableKey => Id;

    public string StartedText => StartedAt is { } at ? WorkText.FullTime(at) : WorkText.Unknown;
    public string CompletedText => CompletedAt is { } at ? WorkText.FullTime(at) : WorkText.Unknown;

    public string ElapsedText(DateTimeOffset now)
    {
        if (StartedAt is not { } started) return WorkText.Unknown;
        if (CompletedAt is { } completed) return WorkText.Duration(completed - started);
        return IsActive ? WorkText.Duration(now - started) : WorkText.Unknown;
    }

    public string AccessibleName => (IsPlanStep ? Loc.F("Work.0135", Index, Total, StatusLabel, Text) : Text)
        + (Items.Count > 0 ? Loc.F("Work.0136", Items.Count) : Loc.T("Work.0137")) + (Owner.IsCurrent ? string.Empty : Loc.T("Work.0120"));
}

/// <summary>A friend's latest plan: "Step N of M", progress and entries, under the session's current task and its history.</summary>
public sealed class WorkPlanViewModel : HarnessHub.Client.Behaviors.IStableItem
{
    public WorkPlanViewModel(WorkOwner owner, string sessionKey, ReceiverWorkSnapshot snapshot, bool showOwner, DateTimeOffset now,
        FriendTasks? tasks = null, Guid membershipId = default, Guid branchId = default)
    {
        Tasks = tasks ?? FriendTasks.None;
        Owner = owner;
        SessionKey = sessionKey;
        MembershipId = membershipId;
        BranchId = branchId;
        ShowOwner = showOwner;
        var steps = snapshot.Steps.GroupBy(step => step.PlanEntryId).ToDictionary(group => group.Key, group => group.First());
        var total = snapshot.Plan.Count;
        Entries = snapshot.Plan.Select((entry, index) => new WorkPlanEntryViewModel(owner, sessionKey, entry, index + 1, total,
            steps.GetValueOrDefault(entry.Id), now)).ToArray();
        if (snapshot.UnplannedActivity is { } activity && (activity.Items.Count > 0 || activity.ItemsTruncated))
            UnplannedActivity = new WorkPlanEntryViewModel(owner, sessionKey, activity, now);
        Total = total;
        CompletedCount = Entries.Count(entry => entry.IsCompleted);
        var current = Entries.FirstOrDefault(entry => entry.IsInProgress);
        StepNumber = current?.Index ?? Entries.LastOrDefault(entry => entry.IsCompleted)?.Index ?? 0;
        Current = current;
        PlanUpdatedAt = snapshot.PlanUpdatedAt;
        UpdatedAt = snapshot.PlanUpdatedAt ?? snapshot.UpdatedAt;
    }

    public WorkOwner Owner { get; }
    public string SessionKey { get; }
    public Guid MembershipId { get; }
    public Guid BranchId { get; }
    /// <summary>One card per friend: a refresh (or a new native session) updates that card in place.</summary>
    string HarnessHub.Client.Behaviors.IStableItem.StableKey => Owner.AgentId.ToString("N");
    public bool ShowOwner { get; }
    internal DateTimeOffset? PlanUpdatedAt { get; }
    public FriendTasks Tasks { get; }
    public SessionTaskViewModel? CurrentTask => Tasks.Current;
    public bool HasCurrentTask => Tasks.Current is not null;
    public IReadOnlyList<SessionTaskViewModel> History => Tasks.History;
    public bool HasHistory => Tasks.History.Count > 0;
    public string HistoryCountText => Tasks.History.Count.ToString(CultureInfo.InvariantCulture);
    public string HistoryButtonName => Loc.F("Work.0138", Tasks.History.Count);
    /// <summary>The harness published a plan; only plans have numbered steps and progress.</summary>
    public bool HasPlan => Total > 0;
    public IReadOnlyList<WorkPlanEntryViewModel> Entries { get; }
    public WorkPlanEntryViewModel? UnplannedActivity { get; }
    public bool HasUnplannedActivity => UnplannedActivity is not null;
    /// <summary>Something beyond the header to fold away: steps, an activity timeline or the history entry.</summary>
    public bool CanCollapse => HasPlan || HasUnplannedActivity || HasHistory;
    public int Total { get; }
    public int CompletedCount { get; }
    /// <summary>Index of the in-progress entry, otherwise the last completed entry in plan order.</summary>
    public int StepNumber { get; }
    public WorkPlanEntryViewModel? Current { get; }

    /// <summary>
    /// The timeline whose activity is newest: any plan step (finished ones included; with every step done there is no
    /// <see cref="Current"/>) or the unplanned timeline, which wins ties and is the fallback when nothing has activity.
    /// A receiver keeps recording into the last step after it is marked done, while the unplanned timeline can be hours
    /// old (2026-11-08 user: “实际上最近都没有活动更新”, “直接点击……显示的还是不对，需要进 task 里面看才行”).
    /// </summary>
    public WorkPlanEntryViewModel? LatestTimeline
    {
        get
        {
            var best = UnplannedActivity;
            var bestAt = Latest(best);
            foreach (var entry in Entries)
            {
                var at = Latest(entry);
                if (at > bestAt) { best = entry; bestAt = at; }
            }

            return best ?? Current;
        }
    }

    /// <summary>When the newest activity of an entry started; MinValue without activity.</summary>
    public static DateTimeOffset Latest(WorkPlanEntryViewModel? entry) =>
        entry is { Items.Count: > 0 } ? entry.Items.Max(item => item.StartedAt) : DateTimeOffset.MinValue;

    public DateTimeOffset UpdatedAt { get; }
    public bool IsLastKnown => !Owner.IsCurrent;
    public bool IsAllDone => Total > 0 && CompletedCount == Total;
    public double Progress => Total == 0 ? double.NaN : (double)CompletedCount / Total;
    public string TotalText => Total.ToString(CultureInfo.InvariantCulture);
    public string StepText => $"Step {StepNumber} of {Total}";
    public string ProgressText => $"{CompletedCount}/{Total}";
    public string Title => ShowOwner ? Owner.Name : Loc.T("Chat.0098");

    /// <summary>The currently-open step, or the unplanned timeline when there is no plan.</summary>
    private WorkPlanEntryViewModel? ActiveTimeline => HasPlan ? Current : UnplannedActivity;

    private static WorkItemViewModel? FailureIn(WorkPlanEntryViewModel? timeline) => timeline?.Items
        .Where(item => item.IsNonZeroExit || string.Equals(item.Status, "failed", StringComparison.OrdinalIgnoreCase))
        .OrderBy(item => item.StartedAt)
        .LastOrDefault();

    /// <summary>The running item on the live current step (or live unplanned timeline), if any.</summary>
    public WorkItemViewModel? CurrentOperation => Owner.IsCurrent && ActiveTimeline?.CurrentActivity is { IsRunning: true } activity
        ? activity
        : null;

    /// <summary>Only a live current step may claim a current failure; a saved snapshot must not become Danger again.</summary>
    public WorkItemViewModel? CurrentFailure => Owner.IsCurrent ? FailureIn(ActiveTimeline) : null;

    /// <summary>A failure from the last-known step; shown as "上次异常" with low emphasis, not a live error.</summary>
    public WorkItemViewModel? PreviousFailure => !Owner.IsCurrent ? FailureIn(ActiveTimeline) : null;

    /// <summary>Any failure retained in the step detail, used only to explain history on done/waiting cards.</summary>
    public WorkItemViewModel? HistoricalFailure => Entries.SelectMany(entry => entry.Items)
        .Concat(UnplannedActivity?.Items ?? [])
        .Where(item => item.IsNonZeroExit || string.Equals(item.Status, "failed", StringComparison.OrdinalIgnoreCase))
        .OrderBy(item => item.StartedAt)
        .LastOrDefault();

    public bool HasCurrentFailure => CurrentFailure is not null;
    public bool HasCurrentOperation => CurrentOperation is not null;
    public bool HasPreviousFailure => PreviousFailure is not null;
    public bool HasHistoricalFailure => HistoricalFailure is not null;
    public bool HasHistoricalWarning => !HasCurrentFailure && !HasCurrentOperation && HasHistoricalFailure;

    /// <summary>
    /// One state line: a live failure wins over a live operation, then a last-known failure/history.
    /// A done/waiting card never presents an old failure as a current exception, and never claims a clean success either.
    /// </summary>
    public string PriorityStateText => CurrentFailure is { } failure ? Loc.F("Work.StateFailure", failure.SummaryText)
        : CurrentOperation is { } operation ? Loc.F("Work.StateOperation", operation.KindLabel, operation.StatusLabel)
        : PreviousFailure is { } previous ? Loc.F("Work.StatePreviousFailure", previous.SummaryText)
        : IsLastKnown && HasHistoricalFailure ? Loc.T("Work.StateLastWithHistory")
        : IsAllDone && HasHistoricalFailure ? Loc.T("Work.StateDoneWithHistory")
        : Current is null && HasHistoricalFailure ? Loc.T("Work.StateWaitingWithHistory")
        : StateText;

    /// <summary>One-line state under "Step N of M"; never claims progress the plan does not show.</summary>
    public string StateText => !HasPlan ? Loc.T("Work.0139")
        : IsAllDone ? Loc.T("Work.0140")
        : Current is { } current ? (IsLastKnown ? Loc.T("Work.0141") : Loc.T("Work.0142")) + current.Text
        : CompletedCount == 0 ? Loc.T("Work.0143") : Loc.T("Work.0144");

    public string AccessibleName => Loc.F("Work.0146", (ShowOwner ? Owner.Name + Loc.T("Work.0145") : string.Empty))
        + (CurrentTask is { } task ? Loc.F("Work.0147", task.Title, task.OriginLabel) : string.Empty)
        + (HasPlan ? Loc.F("Work.0148", StepText, CompletedCount, PriorityStateText) : "，" + PriorityStateText)
        + (HasUnplannedActivity ? Loc.T("Work.0149") : string.Empty)
        + (HasHistory ? Loc.F("Work.0150", HistoryCountText) : string.Empty)
        + (IsLastKnown ? Loc.T("Work.0120") : string.Empty);
}
