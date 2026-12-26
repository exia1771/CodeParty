using System.Collections.ObjectModel;
using System.Globalization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Background;

public enum BackgroundTaskFilter
{
    All,
    Running,
    Finished
}

/// <summary>
/// A header button (one per chat view showing this conversation) that can show the flyout. <see cref="BackgroundTasksViewModel.Reveal"/>
/// picks the best shown viewer: the one in the active window, then one whose window owns the active window (a search
/// window), then the main window.
/// </summary>
public interface IBackgroundTasksViewer
{
    /// <summary>Loaded and visible; hidden viewers are skipped unless <see cref="CanReveal"/> allows a fallback anchor.</summary>
    bool IsShown { get; }

    /// <summary>True when this viewer can open the flyout for a search reveal (visible directly, or via its host window's visible fallback anchor while tiles are hidden).</summary>
    bool CanReveal => IsShown;

    /// <summary>Higher wins: 3 active window, 2 owner of the active window, 1 main window, 0 otherwise.</summary>
    int RevealPriority { get; }

    /// <summary>Open the flyout (if closed); the view model then focuses the revealed task once it is listed.</summary>
    void OpenForReveal();

    /// <summary>Scroll to, focus and briefly highlight the task (no highlight under reduced motion).</summary>
    void FocusTask(BackgroundTaskItemViewModel item);
}

/// <summary>
/// 后台任务 of the conversation branch being viewed (docs/contracts/receiver-background-tasks.md): sub-agents and
/// background commands the harnesses started on their own. Desktop display data only — no approval, no task,
/// nothing is sent anywhere. Follows the viewed branch; the connection's poller fills it off the Dispatcher.
///
/// Public surface agreed between the member tile (ActivityOverflowView) and the background panel / poller:
/// <see cref="IsAvailable"/>, <see cref="RunningCount"/>, <see cref="HasRunning"/>, <see cref="HasAny"/>,
/// <see cref="ButtonTip"/> and <see cref="Reveal"/>. The member card hosts the in-card <c>BackgroundTasksPanelView</c>
/// with this view model as its DataContext.
/// </summary>
public sealed class BackgroundTasksViewModel : ObservableObject
{
    private static readonly TimeSpan RevealTimeout = TimeSpan.FromSeconds(20);

    private readonly HashSet<object> openViewers = [];
    private readonly List<IBackgroundTasksViewer> viewers = [];
    private readonly Dictionary<BackgroundTaskKey, BackgroundTaskItemViewModel> byKey = [];
    private List<BackgroundTaskItemViewModel> ordered = [];
    private IReadOnlyList<BackgroundTaskView> source = [];
    private BackgroundTaskFilter filter;
    private string branchTitle = Loc.T("Background.0001");
    private bool isLoading = true;
    private bool loadFailed;
    private bool isStale;
    private bool hasData;
    private (BackgroundTaskKey Key, IBackgroundTasksViewer? Viewer, DateTime Until)? pendingReveal;
    private int scopeGeneration;
    private CancellationTokenSource scopeCts = new();
    private bool? supportsHistory;
    private Func<BackgroundTaskKey, CancellationToken, Task<BackgroundTaskHistoryView>>? historyLoader;
    private Action<Action>? historyUiMarshaller;

    public BackgroundTasksViewModel()
    {
        ObserveLanguage();
    }

    /// <summary>Cards of the current filter, in service order (live running first, then newest started).</summary>
    public ObservableCollection<BackgroundTaskItemViewModel> Visible { get; } = [];

    /// <summary>Every listed task of the viewed branch, in service order.</summary>
    public IReadOnlyList<BackgroundTaskItemViewModel> Items => ordered;

    internal bool Contains(BackgroundTaskItemViewModel item) =>
        byKey.TryGetValue(item.Key, out var current) && ReferenceEquals(current, item);

    /// <summary>Live running tasks in the viewed branch (the header badge); last-known "running" rows are not counted.</summary>
    public int RunningCount { get; private set; }

    public bool HasRunning => RunningCount > 0;

    /// <summary>Badge text: the exact number up to 9, then "9+".</summary>
    public string RunningBadgeText => RunningCount > 9 ? "9+" : RunningCount.ToString(CultureInfo.InvariantCulture);

    /// <summary>The viewed branch has at least one recorded task.</summary>
    public bool HasAny { get; private set; }

    /// <summary>The conversation has a live Hub connection (not demo data); the header button is hidden otherwise.</summary>
    public bool IsAvailable { get; private set; }

    public void SetAvailable(bool value)
    {
        if (IsAvailable == value) return;
        IsAvailable = value;
        OnPropertyChanged(nameof(IsAvailable));
    }

    /// <summary>Header button tooltip / automation name, e.g. "后台任务（2 个运行中）".</summary>
    public string ButtonTip => RunningCount > 0 ? Loc.F("Background.0061", RunningCount) : Loc.T("Background.0032");

    /// <summary>Some header flyout is open; the poller reads faster while it is.</summary>
    public bool IsOpen => openViewers.Count > 0;

    public event Action? OpenChanged;

    /// <summary>Raised when the branch scope resets or the poller detaches so standalone subagent / command windows can close.</summary>
    public event Action? ScopeReset;

    /// <summary>Raised by <see cref="Reveal"/> (after a viewer was asked to open).</summary>
    public event Action<BackgroundTaskKey>? RevealRequested;

    /// <summary>A newer snapshot no longer contains this task; standalone detail windows should not keep a detached VM.</summary>
    public event Action<BackgroundTaskKey>? TaskRemoved;

    /// <summary>A flyout or in-card background view (or standalone subagent history window) opened or closed.</summary>
    public void SetOpen(object viewer, bool open)
    {
        var before = IsOpen;
        if (open) openViewers.Add(viewer);
        else openViewers.Remove(viewer);
        if (before == IsOpen) return;
        OnPropertyChanged(nameof(IsOpen));
        OpenChanged?.Invoke();
        if (IsOpen) RefreshVisibleExpandedHistory();
    }

    /// <summary>
    /// Registers or unregisters an open standalone subagent activity-history window for <paramref name="item"/>.
    /// While watched, the poller reads at the open cadence and task updates refresh the subagent's history in place
    /// even if the main card switched back to 「全部成员」 or floating tiles are hidden.
    /// </summary>
    public void WatchHistory(BackgroundTaskItemViewModel item, object watcher, bool watching)
    {
        if (!item.IsSubagent) return;
        item.SetHistoryWatcher(watcher, watching);
        SetOpen(watcher, watching);
        if (watching) RequestHistory(item, force: false);
    }

    public void Attach(IBackgroundTasksViewer viewer)
    {
        if (!viewers.Contains(viewer)) viewers.Add(viewer);
        // A reveal that found no ready viewer waits for the next one.
        if (pendingReveal is { Viewer: null } pending && DateTime.UtcNow < pending.Until && viewer.CanReveal)
        {
            pendingReveal = pending with { Viewer = viewer };
            viewer.OpenForReveal();
            TryResolveReveal();
        }
    }

    public void Detach(IBackgroundTasksViewer viewer)
    {
        viewers.Remove(viewer);
        SetOpen(viewer, false);
        if (pendingReveal is { } pending && ReferenceEquals(pending.Viewer, viewer)) pendingReveal = pending with { Viewer = null };
    }

    /// <summary>Open the flyout on one task (from a search hit). The caller has already browsed to its branch.</summary>
    public void Reveal(BackgroundTaskKey key)
    {
        var viewer = viewers.Where(item => item.CanReveal)
            .OrderByDescending(item => item.RevealPriority)
            .ThenByDescending(item => item.IsShown)
            .FirstOrDefault();
        pendingReveal = (key, viewer, DateTime.UtcNow + RevealTimeout);
        viewer?.OpenForReveal();
        RevealRequested?.Invoke(key);
        TryResolveReveal();
    }

    /// <summary>The revealed task is waiting for the first read of its branch.</summary>
    public bool HasPendingReveal => pendingReveal is { } pending && DateTime.UtcNow < pending.Until;

    /// <summary>Focuses the pending reveal's card once it is listed (also called by the viewer after it opened).</summary>
    public void TryResolveReveal()
    {
        if (pendingReveal is not { } pending) return;
        if (DateTime.UtcNow >= pending.Until) { pendingReveal = null; return; }
        if (pending.Viewer is null || !byKey.TryGetValue(pending.Key, out var item)) return;
        pendingReveal = null;
        if (!MatchesFilter(item, filter)) Filter = BackgroundTaskFilter.All;
        if (!item.IsSubagent) item.IsExpanded = true;
        pending.Viewer.FocusTask(item);
    }

    // ---- Header of the flyout ---------------------------------------------------------------------------

    public string BranchTitle => branchTitle;

    public string Subtitle => Loc.F("Background.0062", branchTitle);

    public BackgroundTaskFilter Filter
    {
        get => filter;
        set
        {
            if (!SetProperty(ref filter, value)) return;
            OnPropertyChanged(nameof(ShowsAll));
            OnPropertyChanged(nameof(ShowsRunning));
            OnPropertyChanged(nameof(ShowsFinished));
            SyncVisible();
            if (IsOpen) RefreshVisibleExpandedHistory();
        }
    }

    public bool ShowsAll { get => filter == BackgroundTaskFilter.All; set { if (value) Filter = BackgroundTaskFilter.All; } }
    public bool ShowsRunning { get => filter == BackgroundTaskFilter.Running; set { if (value) Filter = BackgroundTaskFilter.Running; } }
    public bool ShowsFinished { get => filter == BackgroundTaskFilter.Finished; set { if (value) Filter = BackgroundTaskFilter.Finished; } }

    public int TotalCount => ordered.Count;
    public int FinishedCount => ordered.Count - RunningCount;
    /// <summary>Last-known "running" and unknown statuses among the finished group: shown honestly in the summary.</summary>
    public int UnconfirmedCount => ordered.Count(item => item.StatusKey is BackgroundTaskText.Unconfirmed or ReceiverWorkItemStatuses.Unknown);

    public string AllSegmentText => Loc.F("Background.0063", TotalCount);
    public string RunningSegmentText => Loc.F("Background.0064", RunningCount);
    public string FinishedSegmentText => Loc.F("Background.0065", FinishedCount);

    public string SummaryText => !hasData ? (loadFailed ? Loc.T("Background.0066") : Loc.T("Common.Loading"))
        : ordered.Count == 0 ? Loc.T("Background.0067")
        : Loc.F("Background.0068", RunningCount, FinishedCount) + (UnconfirmedCount > 0 ? Loc.F("Background.0069", UnconfirmedCount) : string.Empty);

    // ---- States ---------------------------------------------------------------------------------------

    /// <summary>No read of this branch finished yet.</summary>
    public bool IsLoading => isLoading && !hasData;

    /// <summary>The first read failed: a small, calm note instead of an endless spinner.</summary>
    public bool LoadFailed => loadFailed && !hasData;

    /// <summary>The latest read failed but older data is shown.</summary>
    public bool IsStale => isStale && hasData;

    public string StaleText => Loc.T("Background.0070");

    public bool HasData => hasData;

    public bool IsEmpty => hasData && ordered.Count == 0;

    /// <summary>The branch has tasks but none matches the filter.</summary>
    public bool IsFilteredEmpty => hasData && ordered.Count > 0 && Visible.Count == 0;

    public string FilteredEmptyText => filter == BackgroundTaskFilter.Running ? Loc.T("Background.0071") : Loc.T("Background.0072");

    // ---- Poller entry points (UI thread) ----------------------------------------------------------------

    /// <summary>Configures lazy operation-history loading for expanded or window-watched subagent cards.</summary>
    public void ConfigureHistory(bool supported, Func<BackgroundTaskKey, CancellationToken, Task<BackgroundTaskHistoryView>>? loader, Action<Action>? runOnUi = null)
    {
        var nextLoader = supported ? loader : null;
        var changed = supportsHistory != supported || !Equals(historyLoader, nextLoader);
        supportsHistory = supported;
        historyLoader = nextLoader;
        historyUiMarshaller = runOnUi;
        if (!changed) return;
        foreach (var item in ordered)
        {
            item.SetHistoryProviderAttached(true);
            if (!item.IsSubagent || (!item.IsHistoryWatched && !item.IsExpanded)) continue;
            if (!supported) item.ApplyHistoryUnsupported();
            else if (item.IsHistoryWatched || (IsOpen && Visible.Contains(item))) RequestHistory(item, force: false);
        }
    }

    /// <summary>Detaches the history loader and cancels any in-flight history loads (e.g. poller dispose).</summary>
    public void ClearHistoryProvider()
    {
        ResetScope();
        supportsHistory = null;
        historyLoader = null;
        historyUiMarshaller = null;
        ScopeReset?.Invoke();
    }

    private void ResetScope()
    {
        scopeGeneration++;
        var previous = scopeCts;
        scopeCts = new CancellationTokenSource();
        previous.Cancel();
        previous.Dispose();
    }

    /// <summary>The viewed branch changed (or the connection restarted): forget the old branch's cards.</summary>
    public void Begin(string title)
    {
        ResetScope();
        foreach (var item in ordered) item.ClearHistoryWatchers();
        SetTitle(title);
        source = [];
        byKey.Clear();
        ordered = [];
        hasData = false;
        isLoading = true;
        loadFailed = false;
        isStale = false;
        Visible.Clear();
        SetCounts(0, false);
        RaiseState();
        ScopeReset?.Invoke();
    }

    public void SetTitle(string title)
    {
        title = string.IsNullOrWhiteSpace(title) ? Loc.T("Background.0001") : title;
        if (branchTitle == title) return;
        branchTitle = title;
        OnPropertyChanged(nameof(BranchTitle));
        OnPropertyChanged(nameof(Subtitle));
    }

    /// <summary>True when <paramref name="items"/> equals what is shown (by value): nothing to rebuild.</summary>
    public bool IsUnchanged(IReadOnlyList<BackgroundTaskView> items) => hasData && items.SequenceEqual(source);

    // The panel shares live task objects with the conversation, but owns its filter, totals and visible rows.
    internal void UpdateFriendList(BackgroundTasksViewModel conversation, Guid agentId)
    {
        ordered = conversation.Items.Where(item => item.Owner.AgentId == agentId).ToList();
        hasData = conversation.HasData;
        isLoading = conversation.IsLoading;
        isStale = conversation.IsStale;
        loadFailed = conversation.LoadFailed;
        var friend = ordered.FirstOrDefault()?.Owner.Name;
        if (friend is not null) SetTitle($"{friend} · {conversation.BranchTitle}");
        SetCounts(ordered.Count(item => item.IsLiveRunning), ordered.Count > 0);
        SyncVisible();
        RaiseState();
    }

    public void NoteFresh()
    {
        if (!isStale) return;
        isStale = false;
        RaiseState();
    }

    public void NoteFailure()
    {
        isLoading = false;
        if (hasData) isStale = true;
        else loadFailed = true;
        RaiseState();
    }

    public void Apply(IReadOnlyList<BackgroundTaskView> items, IReadOnlyList<BackgroundTaskRow> rows)
    {
        source = items;
        var next = new List<BackgroundTaskItemViewModel>(rows.Count);
        var seen = new HashSet<BackgroundTaskKey>();
        List<BackgroundTaskItemViewModel>? toRefresh = null;
        foreach (var row in rows)
        {
            if (!seen.Add(row.Key)) continue;
            if (byKey.TryGetValue(row.Key, out var item))
            {
                if (item.Update(row, out var historyChanged) && historyChanged)
                {
                    item.MarkHistoryDirty();
                    if (item.IsSubagent && (item.IsHistoryWatched || (IsOpen && item.IsExpanded)))
                    {
                        toRefresh ??= [];
                        toRefresh.Add(item);
                    }
                }
            }
            else
            {
                item = new BackgroundTaskItemViewModel(row, OnItemHistoryRequested);
                if (supportsHistory.HasValue) item.SetHistoryProviderAttached(true);
                byKey[row.Key] = item;
            }
            next.Add(item);
        }
        foreach (var gone in byKey.Keys.Where(key => !seen.Contains(key)).ToArray())
        {
            byKey.Remove(gone);
            TaskRemoved?.Invoke(gone);
        }
        ordered = next;
        hasData = true;
        isLoading = false;
        loadFailed = false;
        isStale = false;
        SetCounts(ordered.Count(item => item.IsLiveRunning), ordered.Count > 0);
        SyncVisible();
        RaiseState();
        TryResolveReveal();
        if (toRefresh is not null)
        {
            foreach (var item in toRefresh)
            {
                if (item.IsHistoryWatched || (IsOpen && item.IsExpanded && Visible.Contains(item)))
                    RequestHistory(item, force: true);
            }
        }
    }

    private void RefreshVisibleExpandedHistory()
    {
        foreach (var item in Visible)
        {
            if (item.IsExpanded && item.IsSubagent) RequestHistory(item, force: false);
        }
    }

    private void OnItemHistoryRequested(BackgroundTaskItemViewModel item, bool force) => RequestHistory(item, force);

    private void RequestHistory(BackgroundTaskItemViewModel item, bool force)
    {
        if (!item.IsSubagent || supportsHistory is null) return;
        if (supportsHistory == false)
        {
            item.ApplyHistoryUnsupported();
            return;
        }
        if (historyLoader is null) return;
        if (!force && item.HasHistoryCache && !item.IsHistoryDirty
            && item.HistoryState is not (BackgroundTaskHistoryState.Failed or BackgroundTaskHistoryState.NotFound))
        {
            return;
        }
        if (item.IsHistoryInFlight)
        {
            item.IsHistoryRefreshQueued = true;
            return;
        }
        _ = LoadHistoryCoreAsync(item, scopeGeneration, scopeCts.Token);
    }

    private async Task LoadHistoryCoreAsync(BackgroundTaskItemViewModel item, int generation, CancellationToken token)
    {
        var loader = historyLoader;
        var marshal = historyUiMarshaller;
        if (loader is null || generation != scopeGeneration || token.IsCancellationRequested) return;
        var startedRevision = item.HistoryRevision;
        item.IsHistoryInFlight = true;
        item.BeginHistoryLoad();

        BackgroundTaskHistoryView? result = null;
        var outcome = HistoryLoadOutcome.Cancelled;
        try
        {
            result = await loader(item.Key, token);
            outcome = HistoryLoadOutcome.Loaded;
        }
        catch (OperationCanceledException)
        {
            outcome = HistoryLoadOutcome.Cancelled;
        }
        catch (HarnessHubBusinessException exception) when (exception.Code is BusinessErrorCodes.UnsupportedCapability or BusinessErrorCodes.UnsupportedContractVersion)
        {
            outcome = HistoryLoadOutcome.Unsupported;
        }
        catch (Exception exception) when (exception is NotSupportedException or NotImplementedException)
        {
            outcome = HistoryLoadOutcome.Unsupported;
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.NotFound)
        {
            outcome = HistoryLoadOutcome.NotFound;
        }
        catch (Exception)
        {
            outcome = HistoryLoadOutcome.Failed;
        }

        void FinishOnUi()
        {
            bool IsCurrent() => generation == scopeGeneration && !token.IsCancellationRequested
                // A turn's menu can still open a subagent omitted from the latest page.
                && (Contains(item) || item.IsHistoryWatched);
            try
            {
                if (IsCurrent())
                {
                    switch (outcome)
                    {
                        case HistoryLoadOutcome.Loaded when result is not null:
                            item.ApplyHistory(result.Operations, DateTimeOffset.UtcNow, startedRevision);
                            break;
                        case HistoryLoadOutcome.Unsupported:
                            item.ApplyHistoryUnsupported();
                            break;
                        case HistoryLoadOutcome.NotFound:
                            item.ApplyHistoryFailure(notFound: true);
                            break;
                        case HistoryLoadOutcome.Failed:
                            item.ApplyHistoryFailure(notFound: false);
                            break;
                    }
                }
            }
            finally
            {
                item.IsHistoryInFlight = false;
                if (item.IsHistoryRefreshQueued)
                {
                    item.IsHistoryRefreshQueued = false;
                    if (IsCurrent() && (item.IsHistoryWatched || (IsOpen && item.IsExpanded && Visible.Contains(item))))
                        _ = LoadHistoryCoreAsync(item, generation, token);
                }
            }
        }

        if (marshal is not null) marshal(FinishOnUi);
        else FinishOnUi();
    }

    private enum HistoryLoadOutcome
    {
        Cancelled,
        Loaded,
        Unsupported,
        NotFound,
        Failed
    }

    /// <summary>Elapsed texts of live running cards; the open flyout calls this every second.</summary>
    public void Tick(DateTimeOffset now)
    {
        foreach (var item in ordered) item.Tick(now);
    }

    /// <summary>For the implementation: update the header-facing counters.</summary>
    public void SetCounts(int running, bool any)
    {
        if (RunningCount != running)
        {
            RunningCount = running;
            OnPropertyChanged(nameof(RunningCount));
            OnPropertyChanged(nameof(HasRunning));
            OnPropertyChanged(nameof(RunningBadgeText));
            OnPropertyChanged(nameof(ButtonTip));
        }
        if (HasAny != any)
        {
            HasAny = any;
            OnPropertyChanged(nameof(HasAny));
        }
    }

    private static bool MatchesFilter(BackgroundTaskItemViewModel item, BackgroundTaskFilter filter) => filter switch
    {
        BackgroundTaskFilter.Running => item.IsLiveRunning,
        BackgroundTaskFilter.Finished => !item.IsLiveRunning,
        _ => true
    };

    /// <summary>Moves / inserts / removes in place so the virtualized list keeps its scroll position and focus.</summary>
    private void SyncVisible()
    {
        var wanted = ordered.Where(item => MatchesFilter(item, filter)).ToList();
        var keep = wanted.ToHashSet();
        for (var index = Visible.Count - 1; index >= 0; index--)
        {
            if (!keep.Contains(Visible[index])) Visible.RemoveAt(index);
        }
        var existing = Visible.ToHashSet();
        for (var index = 0; index < wanted.Count; index++)
        {
            var target = wanted[index];
            if (index < Visible.Count && ReferenceEquals(Visible[index], target)) continue;
            if (existing.Contains(target))
            {
                var at = Visible.IndexOf(target);
                if (at >= 0) Visible.Move(at, index);
            }
            else
            {
                Visible.Insert(index, target);
                existing.Add(target);
            }
        }
        OnPropertyChanged(nameof(IsFilteredEmpty));
        OnPropertyChanged(nameof(FilteredEmptyText));
    }

    private void RaiseState()
    {
        foreach (var name in new[]
        {
            nameof(IsLoading), nameof(LoadFailed), nameof(IsStale), nameof(HasData), nameof(IsEmpty), nameof(IsFilteredEmpty), nameof(FilteredEmptyText),
            nameof(TotalCount), nameof(FinishedCount), nameof(UnconfirmedCount), nameof(AllSegmentText), nameof(RunningSegmentText),
            nameof(FinishedSegmentText), nameof(SummaryText), nameof(Items)
        }) OnPropertyChanged(name);
    }
}

/// <summary>Identity of one stored background task row.</summary>
public readonly record struct BackgroundTaskKey(Guid MembershipId, Guid BranchId, string SessionKey, string TaskId);
