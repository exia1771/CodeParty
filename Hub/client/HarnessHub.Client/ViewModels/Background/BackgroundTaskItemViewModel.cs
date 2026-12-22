using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Background;

public enum BackgroundTaskHistoryState
{
    None,
    Loading,
    Loaded,
    NotReported,
    Empty,
    Unsupported,
    NotFound,
    Failed
}

/// <summary>
/// One file entry attached to a subagent tool operation. When the parent operation is not confirmed completed,
/// <see cref="KindLabel"/> describes the file as an operation target ("目标 · …") rather than a completed change.
/// </summary>
public sealed class BackgroundTaskOperationFileItem
{
    public BackgroundTaskOperationFileItem(ReceiverBackgroundTaskOperationFile source, bool confirmedCompleted)
    {
        Path = source.Path;
        PreviousPath = source.PreviousPath;
        KindKey = BackgroundTaskText.OperationFileKindKey(source.Kind);
        IsConfirmedCompleted = confirmedCompleted;
        KindLabel = BackgroundTaskText.OperationFileKindLabel(KindKey, confirmedCompleted);
        DisplayPath = BackgroundTaskText.OperationFilePathText(Path, PreviousPath);
        AddedLines = source.AddedLines;
        RemovedLines = source.RemovedLines;
        AddedText = BackgroundTaskText.OperationAddedLines(source.AddedLines);
        RemovedText = BackgroundTaskText.OperationRemovedLines(source.RemovedLines);
    }

    public string Path { get; }
    public string? PreviousPath { get; }
    public string KindKey { get; }
    public bool IsConfirmedCompleted { get; }
    public string KindLabel { get; }
    public string DisplayPath { get; }
    public int? AddedLines { get; }
    public int? RemovedLines { get; }
    public string? AddedText { get; }
    public string? RemovedText { get; }
    public bool HasAdded => AddedText is not null;
    public bool HasRemoved => RemovedText is not null;
    public bool HasLines => HasAdded || HasRemoved;
    public string AccessibleName => string.Join(" ", new[] { KindLabel, DisplayPath, AddedText, RemovedText }.Where(part => !string.IsNullOrEmpty(part)));

    internal bool Matches(ReceiverBackgroundTaskOperationFile other) =>
        Path == other.Path
        && PreviousPath == other.PreviousPath
        && KindKey == BackgroundTaskText.OperationFileKindKey(other.Kind)
        && AddedLines == other.AddedLines
        && RemovedLines == other.RemovedLines;
}

/// <summary>
/// One tool call observed inside a subagent (tool name + local time, plus optional Summary / Status / DurationMs /
/// ExitCode / Files / MessageId when reported by the receiver; missing optional fields stay blank and are never invented).
/// </summary>
public sealed class BackgroundTaskOperationItem : ObservableObject
{
    private const int MaxDisplayFiles = 8;
    private string timeText;

    public BackgroundTaskOperationItem(ReceiverBackgroundTaskOperation source, DateTimeOffset now)
    {
        Id = source.Id;
        Tool = source.Tool;
        At = source.At;
        Summary = BackgroundTaskText.FirstLine(source.Summary);
        RawStatus = source.Status;
        StatusKey = BackgroundTaskText.OperationStatusKey(source.Status);
        StatusLabel = BackgroundTaskText.OperationStatusLabel(StatusKey);
        StatusIcon = BackgroundTaskText.OperationStatusIcon(StatusKey);
        DurationMs = source.DurationMs;
        DurationText = BackgroundTaskText.OperationDuration(source.DurationMs);
        ExitCode = source.ExitCode;
        ExitCodeText = BackgroundTaskText.OperationExitCode(source.ExitCode);
        CategoryLabel = BackgroundTaskText.OperationCategoryLabel(source.Tool);
        CategoryIcon = BackgroundTaskText.OperationCategoryIcon(source.Tool);
        FullTimeText = BackgroundTaskText.FullTime(source.At);
        timeText = BackgroundTaskText.OperationTime(source.At, now);

        var confirmedCompleted = StatusKey == ReceiverWorkItemStatuses.Completed;
        Files = source.Files is { Count: > 0 } rawFiles
            ? rawFiles.Where(file => !string.IsNullOrWhiteSpace(file.Path))
                .Take(MaxDisplayFiles)
                .Select(file => new BackgroundTaskOperationFileItem(file, confirmedCompleted))
                .ToArray()
            : [];
        MessageId = source.MessageId is { } id && id != Guid.Empty ? id : null;
    }

    public string Id { get; }
    public string Tool { get; }
    public DateTimeOffset At { get; }
    public string? Summary { get; }
    public bool HasSummary => Summary is not null;
    public string CategoryLabel { get; }
    public string CategoryIcon { get; }
    /// <summary>Reported summary when available; otherwise the human-readable category label (never fabricated).</summary>
    public string Title => Summary ?? CategoryLabel;
    /// <summary>Small category prefix before a reported summary; empty when the title itself is the category label.</summary>
    public string CategoryPrefix => HasSummary ? CategoryLabel + "  " : string.Empty;
    public bool HasRawTool => !string.IsNullOrWhiteSpace(Tool);
    public string? RawStatus { get; }
    public string? StatusKey { get; }
    public string? StatusLabel { get; }
    public string? StatusIcon { get; }
    public bool HasStatus => StatusKey is not null;
    public bool IsRunning => StatusKey == ReceiverWorkItemStatuses.Running;
    public long? DurationMs { get; }
    public string? DurationText { get; }
    public bool HasDuration => DurationText is not null;
    public int? ExitCode { get; }
    public string? ExitCodeText { get; }
    public bool HasExitCode => ExitCode is not null;
    public bool IsNonZeroExit => ExitCode is { } code && code != 0;
    public bool HasMetadataRow => HasStatus || HasExitCode || HasDuration || HasRawTool;
    public IReadOnlyList<BackgroundTaskOperationFileItem> Files { get; }
    public bool HasFiles => Files.Count > 0;
    public Guid? MessageId { get; }
    public bool HasMessageId => MessageId.HasValue;
    public string FullTimeText { get; }
    public string TimeText { get => timeText; private set => SetProperty(ref timeText, value); }
    public string AccessibleName => string.Join("，", new[]
    {
        HasSummary ? $"{CategoryLabel}：{Summary}" : CategoryLabel,
        StatusLabel,
        ExitCodeText,
        HasDuration ? Loc.T("Background.0002") + DurationText : null,
        HasFiles ? Loc.F("Background.0003", Files.Count) : null,
        HasMessageId ? Loc.T("Background.0004") : null,
        HasRawTool ? Tool : null,
        FullTimeText
    }.Where(part => !string.IsNullOrEmpty(part)));

    internal bool Matches(ReceiverBackgroundTaskOperation source) =>
        Id == source.Id
        && Tool == source.Tool
        && At == source.At
        && Summary == BackgroundTaskText.FirstLine(source.Summary)
        && RawStatus == source.Status
        && DurationMs == source.DurationMs
        && ExitCode == source.ExitCode
        && MessageId == (source.MessageId is { } id && id != Guid.Empty ? id : null)
        && FilesMatch(source.Files);

    private bool FilesMatch(IReadOnlyList<ReceiverBackgroundTaskOperationFile>? other)
    {
        if (other is null || other.Count == 0) return Files.Count == 0;
        var filtered = other.Where(file => !string.IsNullOrWhiteSpace(file.Path)).Take(MaxDisplayFiles).ToArray();
        if (filtered.Length != Files.Count) return false;
        for (var i = 0; i < filtered.Length; i++)
        {
            if (!Files[i].Matches(filtered[i])) return false;
        }
        return true;
    }

    public void RefreshTime(DateTimeOffset now) => TimeText = BackgroundTaskText.OperationTime(At, now);
}

/// <summary>
/// Immutable display data of one stored task, built off the Dispatcher by the poller. <see cref="Source"/> keeps the
/// service record so an unchanged task is recognised by value and not redrawn.
/// </summary>
public sealed record BackgroundTaskRow
{
    public required BackgroundTaskKey Key { get; init; }
    public required BackgroundTaskView Source { get; init; }
    public required WorkOwner Owner { get; init; }
    public required string KindKey { get; init; }
    public required string KindIcon { get; init; }
    public required string KindLabel { get; init; }
    public required string Title { get; init; }
    public required string OwnerLine { get; init; }
    public required string StatusKey { get; init; }
    public required string StatusText { get; init; }
    public required string StatusIcon { get; init; }
    public required string? ActivityText { get; init; }
    public required string DetailLabel { get; init; }
    public required string TimesText { get; init; }

    public static BackgroundTaskRow Create(BackgroundTaskView view, WorkOwner? owner, DateTimeOffset now)
    {
        var task = view.Task;
        var kind = BackgroundTaskText.KindKey(task.Kind);
        var status = BackgroundTaskText.StatusKey(task.Status, view.Live);
        var known = owner ?? new WorkOwner(view.AgentId, view.AgentName, view.AgentName.Length > 0 ? view.AgentName[..1] : "?",
            System.Windows.Media.Colors.CadetBlue, System.Windows.Media.Colors.SteelBlue, null, view.Live);
        var name = string.IsNullOrWhiteSpace(view.AgentName) ? known.Name : view.AgentName;
        return new BackgroundTaskRow
        {
            Key = new BackgroundTaskKey(view.MembershipId, view.BranchId, view.SessionKey, task.Id),
            Source = view,
            Owner = known with { Name = name },
            KindKey = kind,
            KindIcon = BackgroundTaskText.KindIcon(kind),
            KindLabel = BackgroundTaskText.KindLabel(kind),
            Title = BackgroundTaskText.Title(kind, task.Title, task.Detail, task.AgentLabel, task.TitleKey),
            OwnerLine = BackgroundTaskText.OwnerLine(kind, name),
            StatusKey = status,
            StatusText = BackgroundTaskText.StatusLabel(status),
            StatusIcon = BackgroundTaskText.StatusIcon(status),
            ActivityText = BackgroundTaskText.Activity(task.ActivityCount),
            DetailLabel = BackgroundTaskText.DetailLabel(kind),
            TimesText = BackgroundTaskText.Times(task.StartedAt, task.EndedAt, status)
        };
    }
}

/// <summary>One card of the 后台任务 flyout. Identity is the task key; refreshes update it in place (expansion survives).</summary>
public sealed class BackgroundTaskItemViewModel : ObservableObject
{
    private static readonly string[] RowProperties =
    [
        nameof(Row), nameof(Owner), nameof(KindKey), nameof(KindIcon), nameof(KindLabel), nameof(IsSubagent), nameof(IsCommand),
        nameof(SupportsInlineDetails), nameof(Title), nameof(OwnerLine),
        nameof(StatusKey), nameof(StatusText), nameof(StatusIcon), nameof(IsLive), nameof(IsLastKnown), nameof(IsLiveRunning),
        nameof(IsUnconfirmed), nameof(StatusNote), nameof(HasStatusNote), nameof(Model), nameof(HasModel), nameof(ActivityText),
        nameof(HasActivityCount), nameof(LatestActivity), nameof(HasLatestActivity), nameof(HasActivityLine), nameof(HasActivityEmpty), nameof(ActivityEmptyText), nameof(UpdatedText), nameof(Detail),
        nameof(InlineStatusLine), nameof(InlineStatusIsCode), nameof(InlineMetaText), nameof(HasInlineMeta),
        nameof(IsCompletedStatus), nameof(IsFailedStatus),
        nameof(HasDetail), nameof(DetailLabel), nameof(Result), nameof(HasResult), nameof(ResultTruncated), nameof(TimesText),
        nameof(ExitCodeText), nameof(HasExitCode), nameof(IsExitFailure), nameof(AgentLabel), nameof(HasAgentLabel),
        nameof(HasHistorySection), nameof(HasNoExtraDetails), nameof(AccessibleName), nameof(StartedText), nameof(WindowTitle)
    ];

    private static readonly string[] HistoryProperties =
    [
        nameof(HasHistorySection), nameof(HistoryState), nameof(IsHistoryLoading), nameof(HasOperations),
        nameof(HistoryHeading), nameof(HistoryMessage), nameof(HasHistoryMessage), nameof(IsHistoryStale),
        nameof(CanRetryHistory), nameof(HasNoExtraDetails)
    ];

    private readonly Action<BackgroundTaskItemViewModel, bool>? onHistoryRequest;
    private readonly HashSet<object> historyWatchers = [];
    private BackgroundTaskRow row;
    private bool isExpanded;
    private bool isHighlighted;
    private string? elapsedText;
    private DateTimeOffset lastTick = DateTimeOffset.UtcNow;
    private bool historyProviderAttached;
    private BackgroundTaskHistoryState historyState;
    private bool historyLoaded;
    private bool historyDirty;
    private bool historyStale;
    private int historyRevision;

    public BackgroundTaskItemViewModel(BackgroundTaskRow row, Action<BackgroundTaskItemViewModel, bool>? onHistoryRequest = null)
    {
        this.row = row;
        this.onHistoryRequest = onHistoryRequest;
        ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        CopyDetailCommand = new RelayCommand(() => { if (Detail is { } text) ClipboardText.TrySet(text); }, () => HasDetail);
        CopyResultCommand = new RelayCommand(() => { if (Result is { } text) ClipboardText.TrySet(text); }, () => HasResult);
        RetryHistoryCommand = new RelayCommand(() => { if (IsSubagent && CanRetryHistory) this.onHistoryRequest?.Invoke(this, true); });
        Tick(DateTimeOffset.UtcNow);
        ObserveLanguage<BackgroundTaskItemViewModel>(static self =>
        {
            self.Tick(self.lastTick, forceFinishedElapsed: true);
            self.OnPropertyChanged(string.Empty);
        });
    }

    public BackgroundTaskRow Row => row;
    public BackgroundTaskKey Key => row.Key;
    private ReceiverBackgroundTask Task => row.Source.Task;

    public WorkOwner Owner => row.Owner;
    public string KindKey => row.KindKey;
    public string KindIcon => row.KindIcon;
    public string KindLabel => BackgroundTaskText.KindLabel(KindKey);
    public bool IsSubagent => KindKey == ReceiverBackgroundTaskKinds.Subagent;
    public bool IsCommand => KindKey == ReceiverBackgroundTaskKinds.Command;
    /// <summary>Only unknown/other task kinds still expand their details inline; commands use their own window.</summary>
    public bool SupportsInlineDetails => !IsSubagent && !IsCommand;
    public string Title => BackgroundTaskText.Title(KindKey, Task.Title, Task.Detail, Task.AgentLabel, Task.TitleKey);
    public string WindowTitle => $"{Title} · {StatusText}";
    public string OwnerLine => BackgroundTaskText.OwnerLine(KindKey, Owner.Name);
    public string StatusKey => row.StatusKey;
    public string StatusText => BackgroundTaskText.StatusLabel(StatusKey);
    public string StatusIcon => row.StatusIcon;

    public bool IsLive => row.Source.Live;
    /// <summary>"上次": the record is no longer the route's live receiver / session; nothing about it is confirmed now.</summary>
    public bool IsLastKnown => !IsLive;
    public bool IsLiveRunning => StatusKey == ReceiverWorkItemStatuses.Running;
    public bool IsCompletedStatus => StatusKey == ReceiverWorkItemStatuses.Completed;
    public bool IsFailedStatus => StatusKey == ReceiverWorkItemStatuses.Failed;
    public bool IsUnconfirmed => StatusKey == BackgroundTaskText.Unconfirmed;
    public string InlineStatusLine => IsLiveRunning && HasLatestActivity ? LatestActivity! : StatusText;
    public bool InlineStatusIsCode => IsLiveRunning && HasLatestActivity;
    public string InlineMetaText => string.Join(" · ", new[] { ActivityText, ElapsedText }.Where(part => !string.IsNullOrWhiteSpace(part)));
    public bool HasInlineMeta => InlineMetaText.Length > 0;
    public string? StatusNote => IsUnconfirmed ? Loc.T("Background.0007") : null;
    public bool HasStatusNote => StatusNote is not null;

    public string? Model => string.IsNullOrWhiteSpace(Task.Model) ? null : Task.Model;
    public bool HasModel => Model is not null;
    public string? ActivityText => BackgroundTaskText.Activity(Task.ActivityCount);
    public bool HasActivityCount => ActivityText is not null;
    public string? LatestActivity => BackgroundTaskText.LatestActivity(Task.LatestActivity, Task.LatestActivityKey);
    public bool HasLatestActivity => LatestActivity is not null;
    /// <summary>An activity row is optional for commands and explicit for helpers.</summary>
    public bool HasActivityLine => KindKey != ReceiverBackgroundTaskKinds.Command || HasActivityCount || HasLatestActivity;
    public bool HasActivityEmpty => HasActivityLine && !HasActivityCount && !HasLatestActivity;
    public string ActivityEmptyText => Loc.T("Background.0008");
    /// <summary>Task update time (any field), deliberately not labelled as an activity occurrence.</summary>
    public string UpdatedText => Loc.T("Background.0009") + BackgroundTaskText.ShortTime(Task.UpdatedAt, lastTick);

    public string DetailLabel => BackgroundTaskText.DetailLabel(KindKey);
    public string? Detail => string.IsNullOrEmpty(Task.Detail) ? null : Task.Detail;
    public bool HasDetail => Detail is not null;
    public string? Result => BackgroundTaskText.Result(Task.Result, Task.ResultKey);
    public bool HasResult => Result is not null;
    public bool ResultTruncated => HasResult && Task.ResultTruncated;
    public string TimesText => BackgroundTaskText.Times(Task.StartedAt, Task.EndedAt, StatusKey);
    public string StartedText => Loc.T("Background.0010") + BackgroundTaskText.ShortTime(Task.StartedAt, lastTick);
    public int? ExitCode => row.KindKey == ReceiverBackgroundTaskKinds.Command ? Task.ExitCode : null;
    public string? ExitCodeText => ExitCode is { } code ? Loc.F("Background.0011", code) : null;
    public bool HasExitCode => ExitCode is not null;
    public bool IsExitFailure => ExitCode is { } code && code != 0;
    public string? AgentLabel => string.IsNullOrWhiteSpace(Task.AgentLabel) ? null : Task.AgentLabel;
    public bool HasAgentLabel => AgentLabel is not null;

    /// <summary>"已运行 3:12" for a live running task (ticks each second while shown), "用时 3:12" once finished.</summary>
    public string? ElapsedText
    {
        get => elapsedText;
        private set { if (SetProperty(ref elapsedText, value)) OnPropertyChanged(nameof(HasElapsed)); }
    }

    public bool HasElapsed => ElapsedText is not null;

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (!SetProperty(ref isExpanded, value)) return;
            OnPropertyChanged(nameof(ToggleName));
            if (value && IsSubagent) onHistoryRequest?.Invoke(this, false);
        }
    }

    public string ToggleName => IsSubagent
        ? Loc.T("Background.0012") + AccessibleName
        : IsCommand
            ? Loc.T("Background.0013") + AccessibleName
            : (IsExpanded ? Loc.T("Background.0014") : Loc.T("Background.0015")) + AccessibleName;

    /// <summary>Brief highlight after a search hit revealed this card (the view skips it under reduced motion).</summary>
    public bool IsHighlighted { get => isHighlighted; set => SetProperty(ref isHighlighted, value); }

    /// <summary>Retained native tool operations for a subagent (oldest to newest; kept outside <see cref="Row"/> so list refreshes never wipe it).</summary>
    public ObservableCollection<BackgroundTaskOperationItem> Operations { get; } = [];

    public bool HasHistorySection => IsSubagent && (historyProviderAttached || historyState != BackgroundTaskHistoryState.None);
    public BackgroundTaskHistoryState HistoryState => historyState;
    public bool IsHistoryLoading => historyState == BackgroundTaskHistoryState.Loading && Operations.Count == 0;
    public bool HasOperations => Operations.Count > 0;
    public string HistoryHeading => HasOperations ? Loc.F("Background.0016", Operations.Count) : Loc.T("Background.0017");
    public bool IsHistoryStale => historyStale && HasOperations;
    public string HistoryStaleText => Loc.T("Background.0018");
    public bool CanRetryHistory => historyState is BackgroundTaskHistoryState.Failed or BackgroundTaskHistoryState.NotFound || IsHistoryStale;
    public string? HistoryMessage => historyState switch
    {
        BackgroundTaskHistoryState.Loading when !HasOperations => Loc.T("Background.0019"),
        BackgroundTaskHistoryState.Unsupported => Loc.T("Background.0020"),
        BackgroundTaskHistoryState.NotReported => Loc.T("Background.0021"),
        BackgroundTaskHistoryState.Empty => Loc.T("Background.0022"),
        BackgroundTaskHistoryState.NotFound when !HasOperations => Loc.T("Background.0023"),
        BackgroundTaskHistoryState.Failed when !HasOperations => Loc.T("Background.0024"),
        _ => null
    };
    public bool HasHistoryMessage => HistoryMessage is not null;
    public bool HasNoExtraDetails => !HasDetail && !HasResult && !HasHistorySection;

    internal bool HasHistoryCache => historyLoaded;
    internal bool IsHistoryDirty => historyDirty;
    internal int HistoryRevision => historyRevision;
    internal bool IsHistoryInFlight { get; set; }
    internal bool IsHistoryRefreshQueued { get; set; }
    internal bool IsHistoryWatched => historyWatchers.Count > 0;

    internal bool SetHistoryWatcher(object watcher, bool watching) =>
        watching ? historyWatchers.Add(watcher) : historyWatchers.Remove(watcher);

    internal void ClearHistoryWatchers() => historyWatchers.Clear();

    public ICommand ToggleCommand { get; }
    public ICommand CopyDetailCommand { get; }
    public ICommand CopyResultCommand { get; }
    public ICommand RetryHistoryCommand { get; }

    internal void SetHistoryProviderAttached(bool attached)
    {
        if (historyProviderAttached == attached) return;
        historyProviderAttached = attached;
        RaiseHistoryChanged();
    }

    internal void BeginHistoryLoad()
    {
        historyStale = false;
        if (!HasOperations) historyState = BackgroundTaskHistoryState.Loading;
        RaiseHistoryChanged();
    }

    internal void ApplyHistory(IReadOnlyList<ReceiverBackgroundTaskOperation>? operations, DateTimeOffset now, int startedRevision)
    {
        historyLoaded = true;
        // Only clear dirty if no newer task update arrived while this history fetch was in flight.
        historyDirty = historyRevision != startedRevision;
        historyStale = false;
        if (operations is null)
        {
            Operations.Clear();
            historyState = BackgroundTaskHistoryState.NotReported;
            RaiseHistoryChanged();
            return;
        }

        if (operations.Count == 0)
        {
            Operations.Clear();
            historyState = BackgroundTaskHistoryState.Empty;
            RaiseHistoryChanged();
            return;
        }

        var unique = new List<ReceiverBackgroundTaskOperation>(operations.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var op in operations)
        {
            if (seen.Add(op.Id)) unique.Add(op);
        }

        // Preserve unchanged items in place and replace same-ID updated items in place (status/duration/exit/summary)
        // so live updates never flicker, reset scroll, or rebuild unchanged sibling items.
        var overlap = Math.Min(Operations.Count, unique.Count);
        var sameIds = true;
        for (var i = 0; i < overlap; i++)
        {
            if (Operations[i].Id != unique[i].Id)
            {
                sameIds = false;
                break;
            }
        }

        if (sameIds)
        {
            for (var i = 0; i < overlap; i++)
            {
                if (!Operations[i].Matches(unique[i]))
                    Operations[i] = new BackgroundTaskOperationItem(unique[i], now);
            }
            for (var i = Operations.Count - 1; i >= unique.Count; i--) Operations.RemoveAt(i);
            for (var i = overlap; i < unique.Count; i++) Operations.Add(new BackgroundTaskOperationItem(unique[i], now));
        }
        else
        {
            var common = 0;
            while (common < Operations.Count && common < unique.Count && Operations[common].Matches(unique[common]))
            {
                common++;
            }

            for (var i = Operations.Count - 1; i >= common; i--) Operations.RemoveAt(i);
            for (var i = common; i < unique.Count; i++) Operations.Add(new BackgroundTaskOperationItem(unique[i], now));
        }
        historyState = BackgroundTaskHistoryState.Loaded;
        RaiseHistoryChanged();
    }

    internal void ApplyHistoryUnsupported()
    {
        historyLoaded = true;
        historyDirty = false;
        historyStale = false;
        Operations.Clear();
        historyState = BackgroundTaskHistoryState.Unsupported;
        RaiseHistoryChanged();
    }

    internal void ApplyHistoryFailure(bool notFound)
    {
        historyDirty = true;
        if (HasOperations)
        {
            historyStale = true;
        }
        else
        {
            historyStale = false;
            historyState = notFound ? BackgroundTaskHistoryState.NotFound : BackgroundTaskHistoryState.Failed;
        }
        RaiseHistoryChanged();
    }

    internal void MarkHistoryDirty()
    {
        historyDirty = true;
        historyRevision++;
    }

    private void RaiseHistoryChanged()
    {
        foreach (var name in HistoryProperties) OnPropertyChanged(name);
    }

    public string AccessibleName => string.Join("，", new[]
    {
        Title, OwnerLine, HasStatusNote ? StatusNote : StatusText, StartedText, ActivityText,
        HasActivityEmpty ? ActivityEmptyText : null, UpdatedText, IsLastKnown && !IsUnconfirmed ? Loc.T("Background.0025") : null
    }.Where(part => !string.IsNullOrEmpty(part)));

    /// <summary>Replaces the data of the same task; returns false (and raises nothing) when nothing changed.</summary>
    public bool Update(BackgroundTaskRow next) => Update(next, out _);

    internal bool Update(BackgroundTaskRow next, out bool historyChanged)
    {
        historyChanged = false;
        if (next.Key != row.Key || next.Source == row.Source && next.Owner == row.Owner) return false;
        var prevTask = Task;
        var prevLive = row.Source.Live;
        var wasRunning = IsLiveRunning;
        row = next;
        var nextTask = Task;
        if (IsSubagent)
        {
            var fieldsChanged = prevTask.UpdatedAt != nextTask.UpdatedAt
                || !string.Equals(prevTask.LatestActivity, nextTask.LatestActivity, StringComparison.Ordinal)
                || prevTask.ActivityCount != nextTask.ActivityCount
                || !string.Equals(prevTask.Status, nextTask.Status, StringComparison.Ordinal)
                || prevLive != row.Source.Live;
            var finishedTransition = wasRunning && !IsLiveRunning;
            historyChanged = fieldsChanged || finishedTransition;
        }
        foreach (var name in RowProperties) OnPropertyChanged(name);
        OnPropertyChanged(nameof(ToggleName));
        Tick(lastTick, forceFinishedElapsed: true);
        return true;
    }

    public void Tick(DateTimeOffset now) => Tick(now, forceFinishedElapsed: false);

    private void Tick(DateTimeOffset now, bool forceFinishedElapsed)
    {
        var day = lastTick.ToLocalTime().Date != now.ToLocalTime().Date;
        lastTick = now;
        if (IsLiveRunning)
        {
            ElapsedText = Loc.T("Background.0026") + BackgroundTaskText.Clock(now - Task.StartedAt);
        }
        else if (forceFinishedElapsed || ElapsedText is null)
        {
            ElapsedText = Task.DurationMs is { } ms ? Loc.T("Background.0002") + BackgroundTaskText.Clock(TimeSpan.FromMilliseconds(ms))
                : Task.EndedAt is { } ended ? Loc.T("Background.0002") + BackgroundTaskText.Clock(ended - Task.StartedAt)
                : null;
        }
        if (!day) return;
        foreach (var op in Operations) op.RefreshTime(now);
        OnPropertyChanged(nameof(StartedText));
        OnPropertyChanged(nameof(AccessibleName));
        OnPropertyChanged(nameof(ToggleName));
    }
}
