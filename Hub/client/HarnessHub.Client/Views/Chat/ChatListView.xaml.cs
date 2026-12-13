using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Views.Chat;

internal sealed class EarlierTimelineRows;

/// <summary>
/// List presentation of the current branch. Messages/cards keep their original objects; phase and
/// background rows are composed from the existing SessionTask and BackgroundTask authorities. The list
/// does not create a second message database and does not invent activity that has no source.
/// Consecutive observations by one friend and earlier finished phases are folded into single lines
/// that expand in place; the folded rows are the same objects the unfolded list shows.
/// </summary>
public partial class ChatListView : UserControl, INotifyPropertyChanged
{
    public static readonly DependencyProperty GroupProperty = DependencyProperty.Register(
        nameof(Group), typeof(GroupViewModel), typeof(ChatListView), new PropertyMetadata(null, OnGroupChanged));

    public static readonly DependencyProperty RenderCountProperty = DependencyProperty.Register(
        nameof(RenderCount), typeof(int), typeof(ChatListView),
        new PropertyMetadata(SettingsViewModel.DefaultTimelineRenderCount, (owner, _) => ((ChatListView)owner).ResetWindow()),
        value => (int)value > 0);

    public int RenderCount
    {
        get => (int)GetValue(RenderCountProperty);
        set => SetValue(RenderCountProperty, value);
    }

    // Keep the filtered projection for navigation. Only the requested suffix goes to WPF.
    private List<object> composedRows = [];
    private EarlierTimelineRows earlier = new();
    private int additionalRows;

    private const double DetailBottomTolerance = 8d;

    private sealed class DetailScrollRecord
    {
        public bool FollowBottom { get; set; } = true;
        public double? SavedOffset { get; set; }
    }

    private sealed class DetailScrollTracker
    {
        public string? Key { get; set; }
        public object? BoundDataContext { get; set; }
        public DetailScrollRecord Record { get; set; } = new();
        public bool PendingAutoScrollToEnd { get; set; }
        public double TargetAutoOffset { get; set; }
        public bool CatchUpQueued { get; set; }
        public bool PendingRestore { get; set; }
    }

    // BackgroundTasksViewModel retains the item by BackgroundTaskKey, replacing only its Row on progress.
    private readonly ConditionalWeakTable<BackgroundTaskItemViewModel, ChatListBackgroundRowViewModel> backgroundRows = new();
    private readonly ConditionalWeakTable<ScrollViewer, DetailScrollTracker> scrollTrackers = new();
    private readonly ConditionalWeakTable<Button, DispatcherTimer> copyFeedbackTimers = new();
    private readonly Dictionary<string, DetailScrollRecord> expandedScrollStates = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, ChatListPhaseRowViewModel> phaseRows = [];
    private readonly Dictionary<Guid, ChatListCollapsedPhaseViewModel> collapsedPhaseRows = [];
    private readonly Dictionary<string, ChatListActivityGroupViewModel> activityGroups = [];
    private readonly Dictionary<string, ChatListThoughtRowViewModel> thoughtRows = [];
    private IReadOnlyList<MemberViewModel> watchedMembers = [];
    private readonly HashSet<Guid> expandedPhases = [];
    private readonly HashSet<Guid> autoOpenedCards = [];
    private readonly HashSet<MessageItemViewModel> observedRoots = [];
    private readonly HashSet<ThreadViewModel> observedThreads = [];
    private readonly ChatListAttributionStore attributions = new();
    private readonly HashSet<string> attributionRequested = [];
    private IChatListAttributionSource? attributionSource;
    private (Guid ProjectId, Guid BranchId)? attributionScope;
    private readonly ChatListQuoteTargetStore quoteTargets = new();
    private readonly HashSet<Guid> quoteRequested = [];
    private IChatListQuoteTargetSource? quoteSource;
    private (Guid ProjectId, Guid BranchId)? quoteScope;
    private int quoteGeneration;
    private ChatListPendingScan? pendingScan;
    private bool pendingRescanWanted;
    private int pendingGeneration;
    private int attributionGeneration;
    private bool attributionUnsupported;
    private long? attributionConnectionGeneration;
    private ChatListFilterViewModel? filter;
    private GroupViewModel? observedGroup;
    private ConversationBranchesViewModel? observedBranches;
    private bool scrollPending;
    private bool scrollIntoViewQueued;
    private bool scrollToEndForced;
    private bool dirty;
    private bool isEmpty;
    private bool rebuilding;
    private bool feedRefreshQueued;
    internal int RebuildCount { get; private set; }
    private HistoryEdgeViewModel? lastHistoryEdge;
    private IReadOnlyList<InteractionView> offPagePendingCards = [];
    private bool isOpeningOffPagePending;
    private string? offPagePendingError;
    private bool lastHasOffPagePending;
    private bool lastShowOffPagePendingBanner;
    private bool lastShowEmptyOffPagePending;
    private bool lastShowDefaultEmptyState;

    public ChatListView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                observedGroup?.Work.SetWatched(this, false);
                return;
            }
            observedGroup?.Work.SetWatched(this, true);
            if (dirty) RebuildVisibleRows();
            RefreshPendingScan();
            TryScrollToEnd();
        };
        Loaded += (_, _) =>
        {
            if (observedGroup is null) BindGroup(Group);
            else EnsureFilter();
        };
        Unloaded += (_, _) => ReleaseFilter();
        AppLocalization.Current.RegisterWeak(this, static target => ((ChatListView)target).RaiseOffPagePendingChanged());
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>A list row asks to be shown in bubble mode; the shell decides how to switch and scroll.</summary>
    public event Action<ChatListLocateRequest>? LocateInChatRequested;

    /// <summary>User requested opening a pending interaction that still lives outside loaded history pages.</summary>
    public event Action<ChatListLocateRequest>? OpenOffPagePendingRequested;

    public ObservableCollection<object> VisibleRows { get; } = [];

    public GroupViewModel? Group
    {
        get => (GroupViewModel?)GetValue(GroupProperty);
        set => SetValue(GroupProperty, value);
    }

    public ChatListFilterViewModel? Filter
    {
        get => filter;
        private set
        {
            if (ReferenceEquals(filter, value)) return;
            if (filter is not null)
            {
                filter.Changed -= OnFilterChanged;
                filter.PendingStateChanged -= OnPendingStateChanged;
            }

            filter = value;
            if (filter is not null)
            {
                filter.Changed += OnFilterChanged;
                filter.PendingStateChanged += OnPendingStateChanged;
                // 「涉及我」只认真实核实过的页外回复目标；未知的目标不算。
                filter.UseReplyTargetLookup(quoteTargets.IsMine);
            }

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Filter)));
        }
    }

    /// <summary>Optional test hook for verifying copy-all clicks without racing with the desktop clipboard.</summary>
    internal Func<string, bool>? CopyTextWriter { get; set; }

    /// <summary>The DTO-backed activity feed; tests can inject a page through <see cref="TimelineActivitiesViewModel.ApplyPage"/>.</summary>
    public TimelineActivitiesViewModel? Activities => observedGroup?.TimelineActivities;

    /// <summary>Confirmed attributions for this branch; the list consumes them and never derives its own.</summary>
    internal ChatListAttributionStore Attributions => attributions;

    /// <summary>Full pending scan for this branch; null when there is no project/branch context yet.</summary>
    internal ChatListPendingScan? Pending => pendingScan;

    /// <summary>已核实的页外回复目标；读不到的目标记为未知，列表不猜作者。</summary>
    internal ChatListQuoteTargetStore QuoteTargets => quoteTargets;

    /// <summary>
    /// Inject a read-only source over the shared message queries (synthetic checks use their own
    /// implementation of the same contract; production binds the gateway source in <see cref="BindGroup"/>).
    /// Null means there is no source: every out-of-page reply target stays unverified.
    /// </summary>
    internal void UseQuoteTargetSource(IChatListQuoteTargetSource? source, Guid? projectId = null, Guid? branchId = null)
    {
        quoteSource = source;
        quoteScope = projectId is { } project && branchId is { } branch ? (project, branch) : null;
        ResetQuoteTargets();
        dirty = true;
        if (IsVisible) RebuildVisibleRows();
    }

    private void ResetQuoteTargets()
    {
        quoteTargets.Reset();
        quoteRequested.Clear();
        quoteGeneration++;
    }

    /// <summary>Synthetic checks inject their own scan; production builds it from the group's gateway.</summary>
    internal void UsePendingScan(ChatListPendingScan scan) => pendingScan = scan;

    private void AttachPendingScan(GroupViewModel group)
    {
        pendingScan = null;
        if (group.ProjectId is not { } projectId || group.Branches is not { } branches) return;
        pendingScan = new ChatListPendingScan(branches.Gateway, projectId, () => group.Branches?.ViewedBranchId);
    }

    /// <summary>
    /// Re-read the pending set; independent of the reader's filter and of how much history is loaded.
    /// The panel's number is dropped first, so a number from another branch or from before a card was
    /// handled is never left on screen.
    /// </summary>
    private void RefreshPendingScan()
    {
        if (pendingScan is null || !IsVisible)
        {
            filter?.ClearPendingScanResult();
            RefreshOffPagePendingState();
            return;
        }

        pendingGeneration++;
        _ = RunPendingScanAsync();
    }

    /// <summary>
    /// Runs the full pending scan and hands its confirmed count and completeness to the filter panel.
    /// A request that arrives while a scan is running, or a scan that started before the branch or a card
    /// changed, is re-run against the latest scope instead of publishing a stale number.
    /// </summary>
    private async Task RunPendingScanAsync(int depth = 0)
    {
        if (pendingScan is null || depth > 3) return;
        if (pendingScan.IsRunning)
        {
            pendingRescanWanted = true;
            return;
        }

        pendingRescanWanted = false;
        filter?.ClearPendingScanResult();
        offPagePendingError = null;
        RefreshOffPagePendingState();
        var generation = pendingGeneration;
        await pendingScan.RunAsync();
        if (pendingRescanWanted || generation != pendingGeneration)
        {
            await RunPendingScanAsync(depth + 1);
            return;
        }

        filter?.SetPendingScanResult(pendingScan.ConfirmedCount, pendingScan.UnverifiedCount, pendingScan.IsComplete);
        RefreshOffPagePendingState();
    }

    private void OnPendingStateChanged() => RefreshPendingScan();

    /// <summary>
    /// Inject a read-only attribution source over the shared contract (synthetic checks use their own
    /// implementation of the same contract; production binds the gateway source in <see cref="BindGroup"/>).
    /// Null means there is no source: every row stays unattributed at its own time position.
    /// The optional scope is only for a synthetic window that has no live group; production reads the
    /// group's own project and viewed branch.
    /// </summary>
    internal void UseAttributionSource(IChatListAttributionSource? source, Guid? projectId = null, Guid? branchId = null)
    {
        attributionSource = source;
        attributionScope = projectId is { } project && branchId is { } branch ? (project, branch) : null;
        ResetAttributions();
        dirty = true;
        if (IsVisible) RebuildVisibleRows();
    }

    private void ResetAttributions()
    {
        attributions.Reset();
        attributionRequested.Clear();
        attributionUnsupported = false;
        attributionConnectionGeneration = null;
        attributionGeneration++;
    }

    public bool IsEmpty
    {
        get => isEmpty;
        private set
        {
            if (isEmpty == value) return;
            isEmpty = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEmpty)));
            RaiseOffPagePendingChanged();
        }
    }

    /// <summary>Confirmed pending cards in the current branch that are not yet loaded into the timeline.</summary>
    public IReadOnlyList<InteractionView> OffPagePendingCards => offPagePendingCards;

    /// <summary>True when at least one pending card exists outside loaded pages (confirmed or unverified while older history exists).</summary>
    public bool HasOffPagePending =>
        offPagePendingCards.Count > 0
        || (filter is { HasPendingScan: true, IsPendingScanComplete: false, PendingCount: 0 } && CanLoadMore());

    public bool ShowOffPagePendingBanner => HasOffPagePending && !IsEmpty;

    public bool ShowEmptyOffPagePending => HasOffPagePending && IsEmpty;

    public bool ShowDefaultEmptyState => IsEmpty && !HasOffPagePending;

    public bool IsOpeningOffPagePending => isOpeningOffPagePending;

    public string? OffPagePendingError => offPagePendingError;

    public string OffPagePendingTitle =>
        offPagePendingCards.Count > 0
            ? Loc.F("Chat.List.OffPagePendingCount", offPagePendingCards.Count)
            : Loc.T("Chat.List.OffPagePendingMayExist");

    public string OffPagePendingButtonText =>
        isOpeningOffPagePending
            ? Loc.T("Chat.List.OpeningOffPagePending")
            : offPagePendingCards.Count > 0
                ? Loc.T("Chat.List.OpenOffPagePending")
                : Loc.T("Chat.List.LoadOlderForPending");

    public void SetOffPagePendingOpening(bool opening, string? error = null)
    {
        isOpeningOffPagePending = opening;
        offPagePendingError = error;
        RaiseOffPagePendingChanged();
    }

    private void RefreshOffPagePendingState()
    {
        var previousCards = offPagePendingCards;
        var previousError = offPagePendingError;
        IReadOnlyList<InteractionView> nextCards;
        if (pendingScan is null || observedGroup is null || filter is null || !filter.HasPendingScan)
        {
            nextCards = [];
        }
        else
        {
            var loadedPendingIds = new HashSet<Guid>();
            foreach (var item in observedGroup.TimelineItems)
            {
                if (item is InteractionCardViewModel { IsPending: true } card)
                    loadedPendingIds.Add(card.InteractionId);
                else if (item is ApprovalRunViewModel { IsPending: true } run)
                    foreach (var cardInRun in run.Cards)
                        if (cardInRun.IsPending) loadedPendingIds.Add(cardInRun.InteractionId);
            }

            nextCards = pendingScan.ConfirmedCards
                .Where(card => !loadedPendingIds.Contains(card.InteractionId))
                .ToList();
        }

        var sameCards = SamePendingCards(previousCards, nextCards);
        if (!sameCards) offPagePendingCards = nextCards;

        var nextHasOffPage = HasOffPagePending;
        if (!nextHasOffPage) offPagePendingError = null;
        if (sameCards
            && lastHasOffPagePending == nextHasOffPage
            && lastShowOffPagePendingBanner == ShowOffPagePendingBanner
            && lastShowEmptyOffPagePending == ShowEmptyOffPagePending
            && lastShowDefaultEmptyState == ShowDefaultEmptyState
            && string.Equals(previousError, offPagePendingError, StringComparison.Ordinal))
        {
            return;
        }

        RaiseOffPagePendingChanged();
    }

    private static bool SamePendingCards(IReadOnlyList<InteractionView> left, IReadOnlyList<InteractionView> right)
    {
        if (left.Count != right.Count) return false;
        for (var index = 0; index < left.Count; index++)
            if (left[index].InteractionId != right[index].InteractionId) return false;
        return true;
    }

    private void RaiseOffPagePendingChanged()
    {
        lastHasOffPagePending = HasOffPagePending;
        lastShowOffPagePendingBanner = ShowOffPagePendingBanner;
        lastShowEmptyOffPagePending = ShowEmptyOffPagePending;
        lastShowDefaultEmptyState = ShowDefaultEmptyState;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OffPagePendingCards)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasOffPagePending)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowOffPagePendingBanner)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowEmptyOffPagePending)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowDefaultEmptyState)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOpeningOffPagePending)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OffPagePendingError)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OffPagePendingTitle)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OffPagePendingButtonText)));
    }

    /// <summary>Entered or became visible: build if dirty and reveal the latest item when this is a new branch.</summary>
    public void Activate()
    {
        if (dirty) RebuildVisibleRows();
        RefreshPendingScan();
        TryScrollToEnd();
    }

    /// <summary>
    /// Cross-tab locating: unfold whatever hides the row, then scroll it into view. Returns false when the
    /// row is not part of this branch's list at all.
    /// </summary>
    public bool RevealRow(object? row)
    {
        if (row is null || filter is null) return false;
        if (dirty) RebuildVisibleRows();
        if (Unfold(row))
        {
            dirty = true;
            RebuildVisibleRows();
        }
        // 行可能在聚合行里：这时滚动到承载它的那一行。
        var target = composedRows.Contains(row)
            ? row
            : composedRows.OfType<ChatListActivityGroupViewModel>().FirstOrDefault(group => group.Items.Contains(row));
        if (target is null) return false;
        if (!VisibleRows.Contains(target))
        {
            additionalRows = composedRows.Count - composedRows.IndexOf(target) - RenderCount;
            SyncWindow();
        }
        if (target is ChatListActivityGroupViewModel group) group.IsExpanded = true;
        if (row is ChatListActivityRowViewModel activity) SetActivityExpanded(activity, true);
        if (row is ChatItemViewModel item && !item.IsListExpanded) item.IsListExpanded = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!IsVisible) return;
            var current = VisibleRows.Contains(row) ? row
                : VisibleRows.OfType<ChatListActivityGroupViewModel>().FirstOrDefault(run => run.Items.Contains(row));
            if (current is null) return;
            Rows.ScrollIntoView(current);
            if (current is not ChatListActivityGroupViewModel) return;
            Rows.UpdateLayout();
            if (Rows.ItemContainerGenerator.ContainerFromItem(current) is not DependencyObject container
                || FindGroupDetails(container) is not { } details) return;
            var index = details.Items.IndexOf(row);
            if (index < 0) return;
            if (FindDescendant<ScrollViewer>(details) is { } groupScroll)
            {
                var tracker = EnsureDetailTracker(groupScroll);
                tracker.PendingAutoScrollToEnd = false;
                tracker.PendingRestore = false;
                tracker.Record.FollowBottom = false;
            }
            FindDescendant<VirtualizingStackPanel>(details)?.BringIndexIntoViewPublic(index);
            details.UpdateLayout();
            (details.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement)?.BringIntoView();
        });
        return true;
    }

    /// <summary>Reveal a stored message by its service id; the id is the stable identity shared with bubble mode.</summary>
    public bool RevealMessage(Guid messageId) =>
        RevealRow(observedGroup?.TimelineItems.OfType<MessageItemViewModel>().FirstOrDefault(message => message.MessageId == messageId)
            ?? filter?.LoadedReplies().FirstOrDefault(reply => reply.MessageId == messageId));

    /// <summary>
    /// Cross-tab locating by the shared identity: resolves the row in this branch and reveals it, or
    /// reports why nothing was shown. Nothing is matched by time or position.
    /// </summary>
    /// <param name="clearFiltersWhenHidden">
    /// Opt-in only: when the record exists but the current filter hides it, clear the filter and retry.
    /// The reader's filter is never changed silently.
    /// </param>
    public ChatListLocateResult NavigateTo(ChatListLocateRequest request, bool clearFiltersWhenHidden = false)
    {
        if (request.IsEmpty || observedGroup is null || filter is null) return ChatListLocateResult.NotFound;
        var row = ResolveRow(request);
        if (row is null) return CanLoadMore() ? ChatListLocateResult.NotLoaded : ChatListLocateResult.NotFound;
        if (RevealRow(row)) return ChatListLocateResult.Revealed;
        if (!IsHiddenByFilter(row)) return ChatListLocateResult.NotFound;
        if (!clearFiltersWhenHidden) return ChatListLocateResult.HiddenByFilter;

        filter.Clear();
        dirty = true;
        RebuildVisibleRows();
        row = ResolveRow(request);
        return row is not null && RevealRow(row) ? ChatListLocateResult.Revealed : ChatListLocateResult.NotFound;
    }

    /// <summary>Resolves the request against this branch's real data; null when nothing loaded holds it.</summary>
    private object? ResolveRow(ChatListLocateRequest request)
    {
        if (observedGroup is null) return null;
        object? row = null;
        if (request.MessageId is { } messageId)
        {
            row = observedGroup.TimelineItems.OfType<MessageItemViewModel>().FirstOrDefault(message => message.MessageId == messageId);
            row ??= observedGroup.TimelineItems.OfType<InteractionCardViewModel>().FirstOrDefault(card => card.MessageId == messageId);
            row ??= observedGroup.TimelineItems.OfType<ApprovalRunViewModel>().FirstOrDefault(run => run.Cards.Any(card => card.MessageId == messageId));
            row ??= observedGroup.TimelineItems.OfType<DecisionCardViewModel>().FirstOrDefault(decision => decision.MessageId == messageId);
            // 已加载的回复各自成行：按真实 MessageId 找到它自己的那一行。
            row ??= filter?.LoadedReplies().FirstOrDefault(reply => reply.MessageId == messageId);
        }
        if (row is null && request.InteractionId is { } interactionId)
        {
            row = observedGroup.TimelineItems.OfType<InteractionCardViewModel>().FirstOrDefault(card => card.InteractionId == interactionId);
            row ??= observedGroup.TimelineItems.OfType<ApprovalRunViewModel>().FirstOrDefault(run => run.Cards.Any(card => card.InteractionId == interactionId));
        }
        if (row is null && request.ActivityId is { } activityId)
            row = Activities?.Items.FirstOrDefault(item => item.View.ActivityId == activityId);
        if (row is null && request.SessionTaskId is { } taskId)
        {
            // 目标阶段可能正折叠着：先展开它，再定位到它的阶段头。
            if (composedRows.OfType<ChatListCollapsedPhaseViewModel>().Any(folded => folded.Phase.TaskId == taskId))
            {
                expandedPhases.Add(taskId);
                dirty = true;
                RebuildVisibleRows();
            }
            row = composedRows.OfType<ChatListPhaseRowViewModel>().FirstOrDefault(phase => phase.TaskId == taskId);
        }
        return row;
    }

    /// <summary>The branch holds the row, but the current filter keeps it off the list.</summary>
    private bool IsHiddenByFilter(object row) => row switch
    {
        ChatItemViewModel item => !filter!.Matches(item),
        ChatListActivityRowViewModel activity => !MatchesActivity(activity),
        ChatListPhaseRowViewModel => true,
        _ => false
    };

    public HistoryEdgeViewModel? HistoryEdge => observedGroup?.TimelineItems.OfType<HistoryEdgeViewModel>().FirstOrDefault();

    private bool CanLoadMore() =>
        HistoryEdge?.HasMore == true
        || Activities?.HasMoreHistory == true;

    /// <summary>
    /// Ask the shell to show this row in bubble mode, carrying the shared identity. A row without a real chat
    /// anchor (an unmapped activity or background row) raises nothing: it is never attached to a wrong root.
    /// </summary>
    public void RequestLocateInChat(object row)
    {
        if (row is ChatListActivityRowViewModel activity && activity.UserAnchorMessageId is null) return;
        var request = ChatListLocateRequest.FromRow(row);
        if (!request.IsEmpty) LocateInChatRequested?.Invoke(request);
    }

    private static void OnGroupChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args) =>
        ((ChatListView)owner).BindGroup((GroupViewModel?)args.NewValue);

    private void BindGroup(GroupViewModel? group)
    {
        if (observedGroup is not null)
        {
            observedGroup.PropertyChanged -= OnGroupPropertyChanged;
            observedGroup.Work.Changed -= OnWorkChanged;
            observedGroup.Background.PropertyChanged -= OnBackgroundPropertyChanged;
            observedGroup.TimelineActivitiesChanged -= OnActivityFeedChanged;
        }
        DetachBranches();
        observedGroup?.Work.SetWatched(this, false);
        Filter?.Dispose();
        Filter = null;
        LocateFailure.Visibility = Visibility.Collapsed;
        phaseRows.Clear();
        collapsedPhaseRows.Clear();
        activityGroups.Clear();
        composedRows = [];
        additionalRows = 0;
        expandedScrollStates.Clear();
        ClearThoughtRows();
        expandedPhases.Clear();
        autoOpenedCards.Clear();
        ResetAttributions();
        ResetQuoteTargets();
        ResetThreadObservation();

        observedGroup = group;
        WatchThoughtPreferences(group?.Members ?? []);
        if (observedGroup is not null)
        {
            observedGroup.PropertyChanged += OnGroupPropertyChanged;
            observedGroup.Work.Changed += OnWorkChanged;
            observedGroup.Background.PropertyChanged += OnBackgroundPropertyChanged;
            observedGroup.TimelineActivitiesChanged += OnActivityFeedChanged;
            AttachBranches(observedGroup.Branches);
            AttachPendingScan(observedGroup);
            AttachAttributionSource(observedGroup);
            AttachQuoteTargetSource(observedGroup);
            if (IsVisible) observedGroup.Work.SetWatched(this, true);
        }

        EnsureFilter();
        scrollPending = true;
        dirty = true;
        if (IsVisible) RebuildVisibleRows();
        TryScrollToEnd();
    }

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(GroupViewModel.UserCallName) or null or "")
        {
            filter?.Refresh();
            return;
        }
        if (args.PropertyName == nameof(GroupViewModel.Members))
        {
            WatchThoughtPreferences(observedGroup?.Members ?? []);
            OnThoughtPreferenceChanged(sender, args);
        }
        if (args.PropertyName == nameof(GroupViewModel.Branches))
        {
            AttachBranches(observedGroup?.Branches);
            if (observedGroup is not null)
            {
                AttachPendingScan(observedGroup);
                AttachAttributionSource(observedGroup);
                AttachQuoteTargetSource(observedGroup);
            }
            dirty = true;
            if (IsVisible) RebuildVisibleRows();
        }
    }

    /// <summary>
    /// 生产来源：桌面网关上的真实只读归属查询。合成检查用 <see cref="UseAttributionSource"/> 覆盖它；
    /// 没有分支/网关时保持无来源，所有行按未归属展示。
    /// </summary>
    private void AttachAttributionSource(GroupViewModel group)
    {
        if (attributionSource is not null || group.Branches is not { } branches) return;
        attributionSource = new ChatListGatewayAttributionSource(branches.Gateway);
    }

    /// <summary>
    /// 生产来源：桌面网关上的真实只读消息查询。合成检查用 <see cref="UseQuoteTargetSource"/> 覆盖它；
    /// 没有分支/网关时保持无来源，页外回复目标一律未核实。
    /// </summary>
    private void AttachQuoteTargetSource(GroupViewModel group)
    {
        if (quoteSource is not null || group.Branches is not { } branches) return;
        quoteSource = new ChatListGatewayQuoteTargetSource(branches.Gateway);
    }

    private void AttachBranches(ConversationBranchesViewModel? branches)
    {
        if (ReferenceEquals(observedBranches, branches)) return;
        DetachBranches();
        observedBranches = branches;
        if (branches is null) return;
        branches.ViewedBranchChanged += OnBranchChanged;
        branches.HistoryCleared += OnHistoryCleared;
    }

    private void DetachBranches()
    {
        if (observedBranches is null) return;
        observedBranches.ViewedBranchChanged -= OnBranchChanged;
        observedBranches.HistoryCleared -= OnHistoryCleared;
        observedBranches = null;
    }

    private void OnBranchChanged()
    {
        // A branch switch replaces the group's timeline and its authoritative tasks/background rows.
        LocateFailure.Visibility = Visibility.Collapsed;
        phaseRows.Clear();
        collapsedPhaseRows.Clear();
        activityGroups.Clear();
        composedRows = [];
        additionalRows = 0;
        expandedScrollStates.Clear();
        ClearThoughtRows();
        expandedPhases.Clear();
        autoOpenedCards.Clear();
        ResetAttributions();
        ResetQuoteTargets();
        ResetThreadObservation();
        RefreshPendingScan();
        scrollPending = true;
        dirty = true;
        if (IsVisible) RebuildVisibleRows();
    }

    private void OnHistoryCleared(Guid branchId)
    {
        // Hard reset: drop the DTO rows and both cursors, discard any in-flight page, then read the new first page.
        LocateFailure.Visibility = Visibility.Collapsed;
        phaseRows.Clear();
        collapsedPhaseRows.Clear();
        activityGroups.Clear();
        composedRows = [];
        additionalRows = 0;
        expandedScrollStates.Clear();
        ClearThoughtRows();
        expandedPhases.Clear();
        autoOpenedCards.Clear();
        ResetAttributions();
        ResetQuoteTargets();
        ResetThreadObservation();
        offPagePendingError = null;
        RefreshPendingScan();
        scrollPending = true;
        dirty = true;
        if (IsVisible) RebuildVisibleRows();
    }

    private void WatchThoughtPreferences(IReadOnlyList<MemberViewModel> members)
    {
        foreach (var member in watchedMembers)
            PropertyChangedEventManager.RemoveHandler(member, OnThoughtPreferenceChanged, nameof(MemberViewModel.CanDisplayThoughts));
        watchedMembers = members;
        foreach (var member in watchedMembers)
            PropertyChangedEventManager.AddHandler(member, OnThoughtPreferenceChanged, nameof(MemberViewModel.CanDisplayThoughts));
    }

    private void ClearThoughtRows()
    {
        foreach (var row in thoughtRows.Values) row.Update(null);
        thoughtRows.Clear();
    }

    private void OnThoughtPreferenceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!IsVisible) ClearThoughtRows();
        OnActivityChanged(sender, args);
    }

    private void OnWorkChanged(WorkChange change)
    {
        if (change.Cleared || !IsVisible) ClearThoughtRows();
        OnActivityChanged(null, EventArgs.Empty);
    }

    private void OnActivityFeedChanged()
    {
        // Several friends can revise the same rows before the next render. Project the latest
        // feed once. A filter change or explicit navigation can consume the pending work first.
        dirty = true;
        if (!IsVisible || feedRefreshQueued) return;
        feedRefreshQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
        {
            feedRefreshQueued = false;
            if (dirty && IsVisible) RebuildVisibleRows();
        });
    }

    private void OnBackgroundPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        // CollectBackground reads Background.Items (not the flyout's Visible projection).
        // Apply/Begin/UpdateFriendList each notify Items once after finishing their batch.
        if (args.PropertyName is nameof(BackgroundTasksViewModel.Items) or null or "")
            OnActivityChanged(sender, args);
    }

    private void OnActivityChanged(object? sender, EventArgs args)
    {
        dirty = true;
        if (IsVisible) RebuildVisibleRows();
    }

    private void OnFilterChanged()
    {
        LocateFailure.Visibility = Visibility.Collapsed;
        dirty = true;
        if (IsVisible) RebuildVisibleRows();
    }

    private void EnsureFilter()
    {
        if (filter is not null || Group is not { } group) return;
        Filter = new ChatListFilterViewModel(group);
        dirty = true;
        scrollPending = true;
    }

    private void ReleaseFilter()
    {
        if (observedGroup is not null)
        {
            observedGroup.PropertyChanged -= OnGroupPropertyChanged;
            observedGroup.Work.Changed -= OnWorkChanged;
            observedGroup.Background.PropertyChanged -= OnBackgroundPropertyChanged;
            observedGroup.TimelineActivitiesChanged -= OnActivityFeedChanged;
        }
        DetachBranches();
        observedGroup?.Work.SetWatched(this, false);
        Filter?.Dispose();
        Filter = null;
        WatchThoughtPreferences([]);
        observedGroup = null;
        attributionSource = null;
        attributionScope = null;
        quoteSource = null;
        quoteScope = null;
        ResetQuoteTargets();
        LocateFailure.Visibility = Visibility.Collapsed;
        phaseRows.Clear();
        collapsedPhaseRows.Clear();
        activityGroups.Clear();
        composedRows = [];
        additionalRows = 0;
        expandedScrollStates.Clear();
        ClearThoughtRows();
        expandedPhases.Clear();
        autoOpenedCards.Clear();
        ResetThreadObservation();
    }

    private void RebuildVisibleRows()
    {
        if (filter is null || Group is not { } group)
        {
            if (VisibleRows.Count > 0) VisibleRows.Clear();
            if (lastHistoryEdge is not null)
            {
                lastHistoryEdge = null;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HistoryEdge)));
            }
            IsEmpty = true;
            RefreshOffPagePendingState();
            dirty = false;
            return;
        }

        RebuildCount++;
        var atEnd = ChatScroll.FollowsEnd(Rows);
        rebuilding = true;
        var timeline = group.TimelineItems.Cast<object>().ToList();
        var replies = CollectReplyRows(timeline);
        var activities = CollectActivities(group);
        AttachAttributions();
        var merged = Merge(timeline, activities, replies);
        composedRows = Compose(merged);
        // A live append must not evict the row being read at the top of the window.
        if (!atEnd && !scrollPending && VisibleRows.Count > 1 && VisibleRows[0] is EarlierTimelineRows)
        {
            var first = composedRows.IndexOf(VisibleRows[1]);
            if (first >= 0)
                additionalRows = Math.Max(additionalRows, composedRows.Count - first - RenderCount);
        }

        var rowsChanged = SyncWindow();
        var currentHistoryEdge = HistoryEdge;
        if (!ReferenceEquals(lastHistoryEdge, currentHistoryEdge))
        {
            lastHistoryEdge = currentHistoryEdge;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HistoryEdge)));
        }
        IsEmpty = !composedRows.Any(row => row is not DayDividerViewModel and not HistoryEdgeViewModel);
        RefreshOffPagePendingState();
        dirty = false;
        EnsureAttributions(group);
        EnsureQuoteTargets(group);
        rebuilding = false;

        // A reader in history keeps the anchor captured in SyncVisibleRows.
        if (scrollPending || (rowsChanged && atEnd))
            QueueScrollToEnd(force: scrollPending);
    }

    private static (Guid Agent, Guid Membership) FriendOf(object row) => row switch
    {
        ChatListActivityRowViewModel { IsPlan: false } tool => tool.View.AgentId != Guid.Empty
            ? (tool.View.AgentId, Guid.Empty) : (Guid.Empty, tool.View.MembershipId),
        ChatListBackgroundRowViewModel background => (background.Item.Row.Source.AgentId, Guid.Empty),
        ChatListThoughtRowViewModel thought => (thought.Owner.AgentId!.Value, Guid.Empty),
        MessageItemViewModel { Author.AgentId: Guid id } => (id, Guid.Empty),
        _ => default
    };

    private static string RunKey(object row) => row switch
    {
        ChatListActivityRowViewModel tool => tool.View.ActivityId,
        ChatListThoughtRowViewModel thought => thought.Key,
        ChatListBackgroundRowViewModel background => $"background:{background.Item.Key}",
        MessageItemViewModel message => $"message:{message.MessageId ?? message.ClientMessageId}",
        _ => throw new ArgumentException(nameof(row))
    };

    private List<object> Compose(List<object> merged)
    {
        // Mark runs before filtering. Even a hidden friend or plan change is a real break.
        var visible = new List<object>(merged.Count);
        var boundaries = new Dictionary<object, string>();
        (Guid Agent, Guid Membership) previous = default;
        string? start = null;
        foreach (var row in merged)
        {
            var friend = FriendOf(row);
            if (friend != default)
            {
                var key = RunKey(row);
                if (friend != previous) start = key;
                // An older page can extend a run ahead of its original (possibly filtered) first item.
                else if (activityGroups.Remove(key, out var saved))
                {
                    activityGroups.TryAdd(start!, saved);
                    if (expandedScrollStates.Remove($"group:{key}", out var scrollState))
                        expandedScrollStates.TryAdd($"group:{start!}", scrollState);
                }
                boundaries[row] = start!;
            }
            previous = friend;
            if (row switch
            {
                ChatListActivityRowViewModel activity => MatchesActivity(activity),
                ChatListThoughtRowViewModel => filter!.ShowThoughts && !filter.MentionsMe && !filter.PendingOnly,
                ChatListBackgroundRowViewModel background => !filter!.MentionsMe && !filter.PendingOnly
                    && (background.IsSubagent ? filter.ShowSubagents : filter.ShowBackgroundTasks),
                ChatListPhaseRowViewModel => true,
                _ => filter!.Matches(row)
            }) visible.Add(row);
        }

        if (filter!.Granularity == ChatListGranularity.Expanded)
        {
            collapsedPhaseRows.Clear();
            return visible;
        }
        var rows = CollapsePhases(visible);
        var result = new List<object>(rows.Count);
        for (int index = 0; index < rows.Count;)
        {
            var first = index++;
            if (!boundaries.TryGetValue(rows[first], out var key))
            {
                result.Add(rows[first]);
                continue;
            }
            while (index < rows.Count && boundaries.GetValueOrDefault(rows[index]) == key) index++;
            if (index == first + 1)
            {
                result.Add(rows[first]);
                continue;
            }
            var run = rows.GetRange(first, index - first);
            activityGroups.TryGetValue(key, out var group);
            if (group is null)
                group = activityGroups[key] = new ChatListActivityGroupViewModel(key, run);
            else
                group.UpdateItems(key, run);
            result.Add(group);
        }
        return result;
    }

    /// <summary>
    /// Fold the earlier finished phases. Only rows that are really bound to a phase (a non-null SessionTaskId
    /// on the observation) are summarised under that phase's line; an observation without a reliable phase
    /// binding keeps its own place, and so does every row of another friend. Nothing is moved: the rows that
    /// are not folded stay in the global time order they already had.
    /// </summary>
    private List<object> CollapsePhases(List<object> rows)
    {
        var phases = rows.OfType<ChatListPhaseRowViewModel>().ToList();
        if (phases.Count < 2)
        {
            collapsedPhaseRows.Clear();
            return rows;
        }

        var latest = phases[^1];
        var foldable = phases
            .Where(phase => !phase.IsActive && phase.TaskId != latest.TaskId && !expandedPhases.Contains(phase.TaskId))
            .ToList();
        if (foldable.Count == 0)
        {
            collapsedPhaseRows.Clear();
            return rows;
        }

        var bound = new Dictionary<Guid, List<object>>();
        foreach (var row in rows)
        {
            if (BoundPhaseTaskId(row) is not { } taskId) continue;
            if (IsPendingRow(row) || !foldable.Any(phase => phase.TaskId == taskId)) continue;
            if (!bound.TryGetValue(taskId, out var list)) bound[taskId] = list = [];
            list.Add(row);
        }

        if (bound.Count == 0)
        {
            collapsedPhaseRows.Clear();
            return rows;
        }

        var result = new List<object>(rows.Count);
        foreach (var row in rows)
        {
            switch (row)
            {
                case ChatListPhaseRowViewModel phase when bound.TryGetValue(phase.TaskId, out var foldedRows):
                    if (!collapsedPhaseRows.TryGetValue(phase.TaskId, out var collapsed))
                        collapsedPhaseRows[phase.TaskId] = collapsed = new ChatListCollapsedPhaseViewModel(phase, foldedRows);
                    else
                        collapsed.Update(phase, foldedRows);
                    result.Add(collapsed);
                    break;
                case ChatListPhaseRowViewModel:
                    result.Add(row);
                    break;
                default:
                    // 已折进阶段摘要的行不再单独出现；其余行原位保留。
                    if (BoundPhaseTaskId(row) is { } taskId && bound.ContainsKey(taskId) && !IsPendingRow(row)) break;
                    result.Add(row);
                    break;
            }
        }

        if (collapsedPhaseRows.Count != bound.Count)
        {
            foreach (var stale in collapsedPhaseRows.Keys.Where(id => !bound.ContainsKey(id)).ToArray())
                collapsedPhaseRows.Remove(stale);
        }

        return result;
    }

    /// <summary>The phase an observation is really bound to; null means there is no reliable phase attribution.</summary>
    private static Guid? BoundPhaseTaskId(object row) => row switch
    {
        ChatListActivityRowViewModel activity => activity.View.SessionTaskId,
        _ => null
    };

    private static bool IsPendingRow(object row) => row switch
    {
        InteractionCardViewModel card => card.IsPending,
        ApprovalRunViewModel run => run.IsPending,
        DecisionCardViewModel decision => decision.IsPending,
        _ => false
    };

    /// <summary>
    /// A card that is waiting on the user opens itself the first time the list shows it, so the real
    /// approval controls are reachable without an extra click. It is opened once: a later manual
    /// collapse stays collapsed.
    /// </summary>
    private void AutoOpenPendingCards(IReadOnlyList<object> rows)
    {
        foreach (var row in rows)
        {
            var id = row switch
            {
                InteractionCardViewModel card when card.IsPending => card.InteractionId,
                ApprovalRunViewModel run when run.IsPending && run.Cards.Count > 0 => run.Cards[0].InteractionId,
                _ => Guid.Empty
            };
            if (id == Guid.Empty || !autoOpenedCards.Add(id)) continue;
            if (row is ChatItemViewModel item && !item.IsListExpanded) item.IsListExpanded = true;
        }
    }

    /// <summary>Unfold whatever currently hides the row; returns true when a rebuild is required.</summary>
    private bool Unfold(object row) =>
        composedRows.OfType<ChatListCollapsedPhaseViewModel>().FirstOrDefault(phase => phase.Rows.Contains(row)) is { } collapsed
        && expandedPhases.Add(collapsed.Phase.TaskId);

    private void ResetWindow()
    {
        additionalRows = 0;
        scrollPending = true;
        if (!IsVisible || dirty)
        {
            dirty = true;
            return;
        }
        SyncWindow();
        TryScrollToEnd();
    }

    private void OnShowEarlier(object sender, RoutedEventArgs args)
    {
        // Replace the button so the scroll anchor is the first retained content row.
        earlier = new();
        additionalRows += RenderCount;
        SyncWindow(prepending: true);
    }

    private void OnLoadHistory(object sender, RoutedEventArgs args)
    {
        // The real history command can prepend a whole service page in one update.
        additionalRows = composedRows.Count(row => row is not HistoryEdgeViewModel and not DayDividerViewModel);
    }

    private bool SyncWindow(bool prepending = false)
    {
        var remaining = RenderCount + additionalRows;
        var start = composedRows.Count;
        while (start > 0)
        {
            if (composedRows[start - 1] is not HistoryEdgeViewModel and not DayDividerViewModel && --remaining < 0)
                break;
            start--;
        }

        var window = composedRows;
        if (start > 0)
        {
            window = composedRows.GetRange(start, composedRows.Count - start);
            window.Insert(0, earlier);
        }
        AutoOpenPendingCards(window);
        return SyncVisibleRows(window, prepending);
    }

    /// <summary>Diff by reference: no full clear while scrolling, so the attached chat scroll state is not reset.</summary>
    private bool SyncVisibleRows(IReadOnlyList<object> desired, bool prepending)
    {
        if (VisibleRows.Count == desired.Count)
        {
            var identical = true;
            for (var index = 0; index < desired.Count; index++)
            {
                if (!ReferenceEquals(VisibleRows[index], desired[index]))
                {
                    identical = false;
                    break;
                }
            }
            if (identical) return false;
        }

        // Local paging relies on ChatScroll's prepend handler to estimate the new extent
        // before aligning the first retained row. Live changes can land on either side.
        if (!scrollPending && !prepending) ChatScroll.HoldPosition(Rows);

        // Drop stale snapshots before inserting replacements. Moving every following row
        // around a stale phase header makes WPF unload even an unchanged, focused group.
        var changed = false;
        var retained = desired.ToHashSet(ReferenceEqualityComparer.Instance);
        for (var index = VisibleRows.Count - 1; index >= 0; index--)
        {
            if (!retained.Contains(VisibleRows[index]))
            {
                VisibleRows.RemoveAt(index);
                changed = true;
            }
        }

        for (var index = 0; index < desired.Count; index++)
        {
            if (index < VisibleRows.Count && ReferenceEquals(VisibleRows[index], desired[index])) continue;
            var existing = VisibleRows.Count > index ? IndexOfReference(VisibleRows, desired[index], index + 1) : -1;
            if (existing >= 0) VisibleRows.Move(existing, index);
            else VisibleRows.Insert(index, desired[index]);
            changed = true;
        }

        return changed;
    }

    private static int IndexOfReference(ObservableCollection<object> rows, object target, int start)
    {
        for (var index = start; index < rows.Count; index++)
            if (ReferenceEquals(rows[index], target)) return index;
        return -1;
    }

    private List<ChatListPhaseRowViewModel> CollectPhases(GroupViewModel group)
    {
        if (!filter!.ShowPhases || filter.Aggregation == ChatListAggregation.None || filter.MentionsMe || filter.PendingOnly)
        {
            phaseRows.Clear();
            return [];
        }
        var tasks = group.Work.Plans
            .SelectMany(plan => plan.CurrentTask is { } current ? plan.History.Prepend(current) : plan.History)
            .DistinctBy(task => task.TaskId)
            .OrderBy(task => task.StartedAt);
        var rows = new List<ChatListPhaseRowViewModel>();
        var seen = new HashSet<Guid>();
        foreach (var task in tasks)
        {
            seen.Add(task.TaskId);
            if (!phaseRows.TryGetValue(task.TaskId, out var row))
                phaseRows[task.TaskId] = row = new ChatListPhaseRowViewModel(task);
            else
                row.Update(task);
            rows.Add(row);
        }
        if (phaseRows.Count != seen.Count)
        {
            foreach (var stale in phaseRows.Keys.Where(id => !seen.Contains(id)).ToArray())
                phaseRows.Remove(stale);
        }
        return rows;
    }

    private List<ChatListBackgroundRowViewModel> CollectBackground(GroupViewModel group)
    {
        var rows = group.Background.Items
            .OrderBy(item => item.Row.Source.Task.StartedAt)
            .Select(item => backgroundRows.GetValue(item, static task => new ChatListBackgroundRowViewModel(task)))
            .ToList();
        foreach (var row in rows) row.AttachAttribution(attributions.ForBackground(row.Reference));
        return rows;
    }

    /// <summary>Give every loaded observation the mapping the query confirmed; unmapped rows stay unattributed.</summary>
    private void AttachAttributions()
    {
        if (Activities is not { Items.Count: > 0 } feed || Group is not { } group) return;
        var owners = group.Members.Concat(group.TimelineItems.OfType<MessageItemViewModel>()
            .Select(message => message.Author).OfType<MemberViewModel>())
            .Where(member => member.AgentId.HasValue).DistinctBy(member => member.AgentId)
            .ToDictionary(member => member.AgentId!.Value);
        foreach (var row in feed.Items)
        {
            row.AttachAttribution(attributions.ForActivity(row.View.ActivityId));
            row.Owner = row.View.AgentId != Guid.Empty
                ? owners.GetValueOrDefault(row.View.AgentId)
                : group.Members.FirstOrDefault(member => row.View.MembershipId != Guid.Empty && member.MembershipId == row.View.MembershipId);
        }
        HydrateActivityDescriptions(group, feed);
    }

    /// <summary>
    /// Hydrates plan steps and same-branch confirmed live work summaries for activity rows without
    /// mutating server contracts or pulling any text from thought entries. Builds per-refresh
    /// lookup indices once so hydration stays O(M + N) instead of rescanning work items per row.
    /// </summary>
    private static void HydrateActivityDescriptions(GroupViewModel group, TimelineActivitiesViewModel feed)
    {
        var items = feed.Items;
        if (items.Count == 0) return;

        var plans = group.Work.Plans;
        var currentBranchId = group.Branches?.ViewedBranchId ?? Guid.Empty;
        IReadOnlyList<ChatActivitySnapshotView>? snapshots = null;
        Dictionary<(Guid MembershipId, string ActivityId), IReadOnlyList<ReceiverWorkPlanEntry>>? snapshotPlanIndex = null;
        WorkSummaryIndex? workIndex = null;

        for (var i = 0; i < items.Count; i++)
        {
            var row = items[i];
            if (row.IsPlan)
            {
                if (snapshots is null)
                {
                    snapshots = group.TurnAnchorResolver.GetSnapshots(group);
                    if (snapshots.Count > 0)
                    {
                        snapshotPlanIndex = new Dictionary<(Guid, string), IReadOnlyList<ReceiverWorkPlanEntry>>(snapshots.Count);
                        for (var s = 0; s < snapshots.Count; s++)
                        {
                            var snap = snapshots[s];
                            if (snap.Plan is { ActivityId: { Length: > 0 } planActId, Entries: { Count: > 0 } entries })
                                snapshotPlanIndex.TryAdd((snap.Attribution.MembershipId, planActId), entries);
                        }
                    }
                }
                RefreshPlanSteps(row, feed, snapshotPlanIndex, plans, currentBranchId);
            }
            else if (row.HasOwnSummary)
            {
                row.AttachSnapshotSummary(null, null);
            }
            else if (plans.Count == 0)
            {
                row.AttachSnapshotSummary(null, null);
            }
            else
            {
                workIndex ??= WorkSummaryIndex.Create(group, plans, items, currentBranchId);
                var (summary, detail) = workIndex.Resolve(row, currentBranchId);
                row.AttachSnapshotSummary(summary, detail);
            }
            row.PublishRevision();
        }
    }

    private static bool MatchesWorkScope(TimelineActivityView view, WorkPlanViewModel plan, Guid currentBranchId)
    {
        if (currentBranchId != Guid.Empty)
        {
            if (view.BranchId != Guid.Empty && view.BranchId != currentBranchId) return false;
            if (plan.BranchId != Guid.Empty && plan.BranchId != currentBranchId) return false;
        }
        if (plan.BranchId != view.BranchId) return false;
        if (string.IsNullOrEmpty(view.SessionKey) || !string.Equals(plan.SessionKey, view.SessionKey, StringComparison.Ordinal))
            return false;
        if (plan.MembershipId != Guid.Empty && view.MembershipId != Guid.Empty)
            return plan.MembershipId == view.MembershipId;
        return view.AgentId != Guid.Empty && plan.Owner.AgentId == view.AgentId;
    }

    private static byte KindBucketForWorkKind(string workKind) =>
        string.Equals(workKind, ReceiverWorkItemKinds.Command, StringComparison.OrdinalIgnoreCase) ? (byte)0
        : string.Equals(workKind, ReceiverWorkItemKinds.Edit, StringComparison.OrdinalIgnoreCase) ? (byte)1
        : (byte)2;

    private static byte KindBucketForSubtype(string activitySubtype) =>
        string.Equals(activitySubtype, "command", StringComparison.OrdinalIgnoreCase) ? (byte)0
        : string.Equals(activitySubtype, "edit", StringComparison.OrdinalIgnoreCase) ? (byte)1
        : (byte)2;

    private readonly record struct Hash256(ulong A, ulong B, ulong C, ulong D)
    {
        public static Hash256 FromBytes(ReadOnlySpan<byte> bytes) => new(
            MemoryMarshal.Read<ulong>(bytes),
            MemoryMarshal.Read<ulong>(bytes[8..]),
            MemoryMarshal.Read<ulong>(bytes[16..]),
            MemoryMarshal.Read<ulong>(bytes[24..]));

        public static bool TryParseHex(string? hex, out Hash256 result)
        {
            if (hex is not { Length: 64 })
            {
                result = default;
                return false;
            }
            Span<byte> bytes = stackalloc byte[32];
            for (var i = 0; i < 32; i++)
            {
                var hi = HexNibble(hex[i * 2]);
                var lo = HexNibble(hex[i * 2 + 1]);
                if ((hi | lo) < 0)
                {
                    result = default;
                    return false;
                }
                bytes[i] = (byte)((hi << 4) | lo);
            }
            result = FromBytes(bytes);
            return true;
        }

        private static int HexNibble(char c) => c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'a' and <= 'f' => c - 'a' + 10,
            >= 'A' and <= 'F' => c - 'A' + 10,
            _ => -1
        };
    }

    private static Hash256 ComputeToolActivityHash(ReadOnlySpan<byte> prefixUtf8, string itemId)
    {
        var itemLen = Encoding.UTF8.GetByteCount(itemId);
        var total = prefixUtf8.Length + itemLen;
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        if (total <= 512)
        {
            Span<byte> buffer = stackalloc byte[total];
            prefixUtf8.CopyTo(buffer);
            Encoding.UTF8.GetBytes(itemId, buffer[prefixUtf8.Length..]);
            SHA256.HashData(buffer, hash);
        }
        else
        {
            var rented = new byte[total];
            prefixUtf8.CopyTo(rented);
            Encoding.UTF8.GetBytes(itemId, 0, itemId.Length, rented, prefixUtf8.Length);
            SHA256.HashData(rented, hash);
        }
        return Hash256.FromBytes(hash);
    }

    private sealed class WorkSummaryIndex
    {
        private readonly record struct IndexedHashedItem(WorkPlanViewModel Plan, WorkItemViewModel Item, Guid MembershipId, Guid ConnectorId);
        private readonly record struct FallbackKey(Guid BranchId, Guid ScopeId, string SessionKey, byte KindBucket, DateTimeOffset StartedAt);

        private struct ItemBucket
        {
            public WorkItemViewModel? First;
            public List<WorkItemViewModel>? Overflow;

            public void Add(WorkItemViewModel item)
            {
                if (First is null) First = item;
                else (Overflow ??= []).Add(item);
            }
        }

        private readonly Dictionary<Hash256, IndexedHashedItem>? byActivityId;
        private readonly Dictionary<FallbackKey, ItemBucket>? byPlanMembership;
        private readonly Dictionary<FallbackKey, ItemBucket>? byPlanAgentWithMembership;
        private readonly Dictionary<FallbackKey, ItemBucket>? byPlanAgentWithoutMembership;

        private WorkSummaryIndex(
            Dictionary<Hash256, IndexedHashedItem>? byActivityId,
            Dictionary<FallbackKey, ItemBucket>? byPlanMembership,
            Dictionary<FallbackKey, ItemBucket>? byPlanAgentWithMembership,
            Dictionary<FallbackKey, ItemBucket>? byPlanAgentWithoutMembership)
        {
            this.byActivityId = byActivityId;
            this.byPlanMembership = byPlanMembership;
            this.byPlanAgentWithMembership = byPlanAgentWithMembership;
            this.byPlanAgentWithoutMembership = byPlanAgentWithoutMembership;
        }

        public static WorkSummaryIndex Create(GroupViewModel group, IReadOnlyList<WorkPlanViewModel> plans,
            IReadOnlyList<ChatListActivityRowViewModel> rows, Guid currentBranchId)
        {
            var projectId = group.ProjectId ?? Guid.Empty;
            var membersByAgent = new Dictionary<Guid, MemberViewModel>(group.Members.Count);
            var membersByMembership = new Dictionary<Guid, MemberViewModel>(group.Members.Count);
            for (var i = 0; i < group.Members.Count; i++)
            {
                var member = group.Members[i];
                if (member.AgentId is { } aid && aid != Guid.Empty) membersByAgent.TryAdd(aid, member);
                if (member.MembershipId is { } mid && mid != Guid.Empty) membersByMembership.TryAdd(mid, member);
            }

            var needHash = false;
            var needAgentWithMembership = false;
            for (var r = 0; r < rows.Count; r++)
            {
                var row = rows[r];
                if (row.IsPlan || row.HasOwnSummary) continue;
                var view = row.View;
                if (string.IsNullOrEmpty(view.SessionKey)) continue;
                if (currentBranchId != Guid.Empty && view.BranchId != Guid.Empty && view.BranchId != currentBranchId) continue;

                if (row.Owner is { } owner)
                {
                    if (owner.AgentId is { } aid && aid != Guid.Empty) membersByAgent.TryAdd(aid, owner);
                    if (owner.MembershipId is { } mid && mid != Guid.Empty) membersByMembership.TryAdd(mid, owner);
                }

                if (!needHash && projectId != Guid.Empty
                    && view.MembershipId != Guid.Empty && view.BranchId != Guid.Empty
                    && view.ActivityId is { Length: 64 }
                    && (row.Owner?.ParticipationConnectorId ?? Guid.Empty) != Guid.Empty)
                {
                    needHash = true;
                }
                if (!needAgentWithMembership && view.MembershipId == Guid.Empty && view.AgentId != Guid.Empty)
                    needAgentWithMembership = true;
            }

            var estimatedItems = 0;
            for (var p = 0; p < plans.Count; p++)
            {
                var plan = plans[p];
                if (string.IsNullOrEmpty(plan.SessionKey)) continue;
                if (currentBranchId != Guid.Empty && plan.BranchId != Guid.Empty && plan.BranchId != currentBranchId) continue;
                var entries = plan.Entries;
                for (var e = 0; e < entries.Count; e++) estimatedItems += entries[e].Items.Count;
                if (plan.UnplannedActivity is { } extra) estimatedItems += extra.Items.Count;
            }

            Dictionary<Hash256, IndexedHashedItem>? byActivityId = null;
            Dictionary<FallbackKey, ItemBucket>? byPlanMembership = null;
            Dictionary<FallbackKey, ItemBucket>? byPlanAgentWithMembership = null;
            Dictionary<FallbackKey, ItemBucket>? byPlanAgentWithoutMembership = null;

            void AddTo(ref Dictionary<FallbackKey, ItemBucket>? map, FallbackKey key, WorkItemViewModel item)
            {
                map ??= new Dictionary<FallbackKey, ItemBucket>(estimatedItems);
                if (map.TryGetValue(key, out var bucket))
                {
                    bucket.Add(item);
                    map[key] = bucket;
                }
                else
                {
                    map[key] = new ItemBucket { First = item };
                }
            }

            void IndexEntry(WorkPlanViewModel plan, WorkPlanEntryViewModel entry, byte[]? hashPrefixBytes, Guid effectiveMembershipId, Guid connectorId)
            {
                var entryItems = entry.Items;
                for (var idx = 0; idx < entryItems.Count; idx++)
                {
                    var item = entryItems[idx];
                    if (item.IsThought) continue;

                    if (hashPrefixBytes is not null && !string.IsNullOrEmpty(item.Id))
                    {
                        byActivityId ??= new Dictionary<Hash256, IndexedHashedItem>(estimatedItems);
                        byActivityId.TryAdd(ComputeToolActivityHash(hashPrefixBytes, item.Id),
                            new IndexedHashedItem(plan, item, effectiveMembershipId, connectorId));
                    }

                    var kindBucket = KindBucketForWorkKind(item.Kind);
                    if (plan.MembershipId != Guid.Empty)
                    {
                        AddTo(ref byPlanMembership, new FallbackKey(plan.BranchId, plan.MembershipId, plan.SessionKey, kindBucket, item.StartedAt), item);
                        if (needAgentWithMembership && plan.Owner.AgentId != Guid.Empty)
                            AddTo(ref byPlanAgentWithMembership, new FallbackKey(plan.BranchId, plan.Owner.AgentId, plan.SessionKey, kindBucket, item.StartedAt), item);
                    }
                    else if (plan.Owner.AgentId != Guid.Empty)
                    {
                        AddTo(ref byPlanAgentWithoutMembership, new FallbackKey(plan.BranchId, plan.Owner.AgentId, plan.SessionKey, kindBucket, item.StartedAt), item);
                    }
                }
            }

            for (var p = 0; p < plans.Count; p++)
            {
                var plan = plans[p];
                if (string.IsNullOrEmpty(plan.SessionKey)) continue;
                if (currentBranchId != Guid.Empty && plan.BranchId != Guid.Empty && plan.BranchId != currentBranchId) continue;

                MemberViewModel? ownerMember = null;
                if (plan.MembershipId != Guid.Empty) membersByMembership.TryGetValue(plan.MembershipId, out ownerMember);
                if (ownerMember is null && plan.Owner.AgentId != Guid.Empty) membersByAgent.TryGetValue(plan.Owner.AgentId, out ownerMember);

                var effectiveMembershipId = plan.MembershipId != Guid.Empty ? plan.MembershipId : (ownerMember?.MembershipId ?? Guid.Empty);
                var connectorId = ownerMember?.ParticipationConnectorId ?? Guid.Empty;
                var hashPrefixBytes = needHash && effectiveMembershipId != Guid.Empty && plan.BranchId != Guid.Empty && connectorId != Guid.Empty
                    ? Encoding.UTF8.GetBytes($"{projectId:N}\0{effectiveMembershipId:N}\0{plan.BranchId:N}\0{connectorId:N}\0{plan.SessionKey}\0tool\0")
                    : null;

                var entries = plan.Entries;
                for (var e = 0; e < entries.Count; e++)
                    IndexEntry(plan, entries[e], hashPrefixBytes, effectiveMembershipId, connectorId);
                if (plan.UnplannedActivity is { } extra)
                    IndexEntry(plan, extra, hashPrefixBytes, effectiveMembershipId, connectorId);
            }

            return new WorkSummaryIndex(byActivityId, byPlanMembership, byPlanAgentWithMembership, byPlanAgentWithoutMembership);
        }

        public (string? Summary, string? Detail) Resolve(ChatListActivityRowViewModel row, Guid currentBranchId)
        {
            var view = row.View;
            if (string.IsNullOrEmpty(view.SessionKey)) return default;
            if (currentBranchId != Guid.Empty && view.BranchId != Guid.Empty && view.BranchId != currentBranchId) return default;

            if (byActivityId is not null
                && view.MembershipId != Guid.Empty
                && Hash256.TryParseHex(view.ActivityId, out var activityHash)
                && byActivityId.TryGetValue(activityHash, out var hashed)
                && hashed.MembershipId == view.MembershipId
                && (row.Owner?.ParticipationConnectorId ?? Guid.Empty) == hashed.ConnectorId
                && MatchesWorkScope(view, hashed.Plan, currentBranchId))
            {
                return SelectWorkContent(hashed.Item, row);
            }

            var kindBucket = KindBucketForSubtype(view.Subtype);
            WorkItemViewModel? unique = null;
            var count = 0;

            void Scan(Dictionary<FallbackKey, ItemBucket>? map, FallbackKey key)
            {
                if (map is null || count > 1 || !map.TryGetValue(key, out var bucket)) return;
                CheckCandidate(bucket.First);
                if (bucket.Overflow is { } list && count <= 1)
                {
                    for (var i = 0; i < list.Count && count <= 1; i++)
                        CheckCandidate(list[i]);
                }
            }

            void CheckCandidate(WorkItemViewModel? candidate)
            {
                if (candidate is null) return;
                if (view.EndedAt is { } endedAt && candidate.Source.EndedAt is { } itemEnded && itemEnded != endedAt) return;
                if (view.DurationMs is { } durationMs && candidate.Source.DurationMs is { } itemDuration && itemDuration != durationMs) return;
                unique = candidate;
                count++;
            }

            if (view.MembershipId != Guid.Empty)
            {
                Scan(byPlanMembership, new FallbackKey(view.BranchId, view.MembershipId, view.SessionKey, kindBucket, view.StartedAt));
                if (count <= 1 && view.AgentId != Guid.Empty)
                    Scan(byPlanAgentWithoutMembership, new FallbackKey(view.BranchId, view.AgentId, view.SessionKey, kindBucket, view.StartedAt));
            }
            else if (view.AgentId != Guid.Empty)
            {
                Scan(byPlanAgentWithMembership, new FallbackKey(view.BranchId, view.AgentId, view.SessionKey, kindBucket, view.StartedAt));
                if (count <= 1)
                    Scan(byPlanAgentWithoutMembership, new FallbackKey(view.BranchId, view.AgentId, view.SessionKey, kindBucket, view.StartedAt));
            }

            return count == 1 && unique is not null ? SelectWorkContent(unique, row) : default;
        }
    }

    private static (string? Summary, string? Detail) SelectWorkContent(WorkItemViewModel item, ChatListActivityRowViewModel row)
    {
        if (item.IsThought) return default;
        var summary = item.SummaryText?.Trim();
        if (string.IsNullOrWhiteSpace(summary) || IsRedundantWorkLabel(summary, item, row))
            summary = null;

        var detail = BuildWorkDetail(item, row);
        if (summary is null && detail is null) return default;
        return (summary ?? detail, detail ?? summary);
    }

    private static bool IsRedundantWorkLabel(string text, WorkItemViewModel item, ChatListActivityRowViewModel row) =>
        string.Equals(text, row.KindLabel, StringComparison.OrdinalIgnoreCase)
        || string.Equals(text, item.KindLabel, StringComparison.OrdinalIgnoreCase)
        || (!string.IsNullOrWhiteSpace(row.View.Subtype) && string.Equals(text, row.View.Subtype, StringComparison.OrdinalIgnoreCase));

    private static string? BuildWorkDetail(WorkItemViewModel item, ChatListActivityRowViewModel row)
    {
        var resolvedTitle = WorkItemViewModel.ResolveSystemOrLiveTitle(item.Source)?.Trim();
        if (string.IsNullOrWhiteSpace(resolvedTitle) || IsRedundantWorkLabel(resolvedTitle, item, row))
            resolvedTitle = null;

        var command = string.IsNullOrWhiteSpace(item.Command) ? null : item.Command!.TrimEnd('\r', '\n');
        var text = string.IsNullOrWhiteSpace(item.Text) ? null : item.Text!.TrimEnd('\r', '\n');

        string? primary;
        if (command is not null)
        {
            primary = resolvedTitle is not null && !IsPrefixOf(resolvedTitle, command)
                ? $"{resolvedTitle}\n{command}"
                : command;
            if (text is not null && !primary.Contains(text, StringComparison.Ordinal))
                primary = $"{primary}\n{text}";
        }
        else if (text is not null)
        {
            primary = resolvedTitle is not null && !IsPrefixOf(resolvedTitle, text)
                ? $"{resolvedTitle}\n{text}"
                : text;
        }
        else
        {
            primary = resolvedTitle;
        }

        if (item.HasPaths)
        {
            if (primary is null)
                return item.Paths.Count == 1 ? item.Paths[0] : string.Join("\n", item.Paths);

            List<string>? extraPaths = null;
            for (var index = 0; index < item.Paths.Count; index++)
            {
                var path = item.Paths[index];
                if (string.IsNullOrWhiteSpace(path) || primary.Contains(path, StringComparison.Ordinal)) continue;
                (extraPaths ??= []).Add(path);
            }
            if (extraPaths is not null)
                primary = $"{primary}\n{string.Join("\n", extraPaths)}";
        }

        return primary;
    }

    private static bool IsPrefixOf(string candidate, string full)
    {
        var probe = candidate.EndsWith('…') ? candidate[..^1].TrimEnd()
            : candidate.EndsWith("...", StringComparison.Ordinal) ? candidate[..^3].TrimEnd()
            : candidate;
        return probe.Length > 0 && full.TrimStart().StartsWith(probe, StringComparison.Ordinal);
    }

    /// <summary>
    /// Ask for the mappings this branch is still missing, using only the real ids that are already loaded and
    /// the shared contract's own query shape. Every loaded reference is asked for in this pass: the pending
    /// set is de-duplicated first and then read in batches of at most the contract's per-kind cap, so nothing
    /// starves behind the first window and no rebuild is needed to catch up. Nothing is asked twice for the
    /// same real row version; a failed or cancelled read keeps the confirmed mappings, leaves the rest unknown
    /// and puts the failed and not yet sent batches back into the pending set. A row whose real version
    /// changed, or a reconnect, may be asked again — evidence can arrive late. Nothing is polled: a query
    /// only happens on a rebuild caused by real data.
    /// </summary>
    private void EnsureAttributions(GroupViewModel group)
    {
        if (attributionSource is null) return;
        var gateway = group.Branches?.Gateway;

        // 先按实际服务代际重置：旧 Hub 置过的「能力缺失」不能挡住切到新 Hub 之后的重查，
        // 已确认的映射不动，迟到的旧代结果按代际丢弃。
        var connectionGeneration = gateway?.Generation;
        if (connectionGeneration != attributionConnectionGeneration)
        {
            attributionConnectionGeneration = connectionGeneration;
            attributionUnsupported = false;
            attributionRequested.Clear();
            attributionGeneration++;
        }

        if (attributionUnsupported) return;
        if (gateway is not null && !gateway.SupportsActivityAttributions)
        {
            // 这一代 Hub 没有这个查询：不发调用，按未归属展示；服务代际变化后重新判断。
            attributionUnsupported = true;
            return;
        }

        var scope = attributionScope
            ?? (group.ProjectId is { } groupProject && group.Branches?.ViewedBranchId is { } groupBranch
                ? (groupProject, groupBranch)
                : ((Guid, Guid)?)null);
        if (scope is not { } resolved) return;
        var (projectId, branchId) = resolved;

        var activities = Activities?.Items
            .Select(row => (Id: row.View.ActivityId, Version: row.View.Sequence))
            .Distinct()
            .Where(entry => !attributionRequested.Contains(ActivityKey(entry.Id, entry.Version)))
            .ToList() ?? [];
        var background = group.Background.Items
            .Select(item => (
                Reference: new ActivityBackgroundRef(item.Row.Source.MembershipId, item.Row.Source.SessionKey, item.Row.Source.Task.Id),
                Version: item.Row.Source.Task.UpdatedAt.UtcTicks))
            .Distinct()
            .Where(entry => !attributionRequested.Contains(BackgroundKey(entry.Reference, entry.Version)))
            .ToList();
        if (activities.Count == 0 && background.Count == 0) return;

        // 先登记再发：重建期间不会把同一批再问一遍；失败时按批放回。
        foreach (var entry in activities) attributionRequested.Add(ActivityKey(entry.Id, entry.Version));
        foreach (var entry in background) attributionRequested.Add(BackgroundKey(entry.Reference, entry.Version));

        _ = LoadAttributionBatchesAsync(projectId, branchId, activities, background, attributionGeneration);
    }

    /// <summary>
    /// Reads every pending reference in batches of at most <see cref="ActivityAttributionQuery.MaxReferencesPerKind"/>
    /// per kind. A page from another scope is still dropped whole, a late page of a previous generation is
    /// discarded, and a failure stops the pass without losing what is already confirmed.
    /// </summary>
    private async Task LoadAttributionBatchesAsync(Guid projectId, Guid branchId,
        IReadOnlyList<(string Id, long Version)> activities,
        IReadOnlyList<(ActivityBackgroundRef Reference, long Version)> background, int version)
    {
        var activityIndex = 0;
        var backgroundIndex = 0;
        while (activityIndex < activities.Count || backgroundIndex < background.Count)
        {
            var activityBatch = activities.Skip(activityIndex).Take(ActivityAttributionQuery.MaxReferencesPerKind).ToList();
            activityIndex += activityBatch.Count;
            var backgroundBatch = background.Skip(backgroundIndex).Take(ActivityAttributionQuery.MaxReferencesPerKind).ToList();
            backgroundIndex += backgroundBatch.Count;
            var query = new ActivityAttributionQuery
            {
                ActivityIds = activityBatch.Select(entry => entry.Id).Distinct(StringComparer.Ordinal).ToList(),
                BackgroundTasks = backgroundBatch.Select(entry => entry.Reference).Distinct().ToList()
            };

            try
            {
                var page = await attributionSource!.GetAsync(projectId, branchId, query, CancellationToken.None);
                // 分支切换、历史清空或重连之后迟到的结果直接丢弃：已确认的旧轮归属不会被新轮覆盖。
                if (version != attributionGeneration) return;
                attributions.ApplyScoped(page, projectId, branchId);
            }
            catch (NotSupportedException)
            {
                // 旧 Hub 没有这个查询（共享接口的默认实现即抛此异常）：按未归属展示，不再重试。
                if (version == attributionGeneration) attributionUnsupported = true;
                break;
            }
            catch (Exception)
            {
                // 读取失败或被取消：已确认的映射保持，未查到的保持未知。
                // 失败的这批和还没发的批次放回待问集合，下次重建重试。
                foreach (var entry in activities.Skip(activityIndex - activityBatch.Count))
                    attributionRequested.Remove(ActivityKey(entry.Id, entry.Version));
                foreach (var entry in background.Skip(backgroundIndex - backgroundBatch.Count))
                    attributionRequested.Remove(BackgroundKey(entry.Reference, entry.Version));
                break;
            }
        }

        dirty = true;
        if (IsVisible) RebuildVisibleRows();
    }

    /// <summary>服务端每次批量查询最多取这么多 ID；超过就分批读完，不让后面的目标被截成未知。</summary>
    private const int QuoteBatchSize = 50;

    /// <summary>
    /// Verify the authors of out-of-page reply targets: only real <c>ReplyToMessageId</c> values whose target
    /// is not loaded are asked for, once each. The result is checked against the current project, branch and
    /// what is actually visible; anything else stays unknown and is never guessed.
    /// </summary>
    private void EnsureQuoteTargets(GroupViewModel group)
    {
        if (quoteSource is null) return;
        var scope = quoteScope
            ?? (group.ProjectId is { } groupProject && group.Branches?.ViewedBranchId is { } groupBranch
                ? (groupProject, groupBranch)
                : ((Guid, Guid)?)null);
        if (scope is not { } resolved) return;
        var (projectId, branchId) = resolved;

        var loaded = LoadedMessageIds();
        var pending = group.TimelineItems.OfType<MessageItemViewModel>()
            .Concat(filter?.LoadedReplies() ?? [])
            .Where(message => message.ReplyToMessageId is not null)
            .Select(message => message.ReplyToMessageId!.Value)
            .Distinct()
            .Where(id => !loaded.Contains(id) && !quoteRequested.Contains(id))
            .ToList();
        if (pending.Count == 0) return;

        // 先登记再发：重建期间不会把同一个目标再问一遍；失败时按批放回。
        foreach (var id in pending) quoteRequested.Add(id);
        _ = LoadQuoteTargetsAsync(projectId, branchId, pending, quoteGeneration);
    }

    private async Task LoadQuoteTargetsAsync(Guid projectId, Guid branchId, IReadOnlyList<Guid> ids, int version)
    {
        for (var index = 0; index < ids.Count; index += QuoteBatchSize)
        {
            var batch = ids.Skip(index).Take(QuoteBatchSize).ToList();
            IReadOnlyList<MessageView> page;
            try
            {
                page = await quoteSource!.GetAsync(projectId, batch, CancellationToken.None);
            }
            catch (Exception)
            {
                // 读取失败：这一批和还没发的批次放回待问集合，下次重建重试；已确认的结果不动。
                foreach (var id in ids.Skip(index)) quoteRequested.Remove(id);
                return;
            }

            // 逐批代际检查：分支切换、历史清空或换组之后迟到的结果直接丢弃，也不再继续发后面的批次。
            if (version != quoteGeneration) return;

            var returned = new HashSet<Guid>();
            foreach (var message in page)
            {
                returned.Add(message.MessageId);
                var inScope = message.ProjectId == projectId && message.BranchId == branchId;
                quoteTargets.Confirm(inScope
                    ? new ChatListQuoteTarget(message.MessageId, true, IsMine(message), AuthorNameOf(message), message.Body)
                    : new ChatListQuoteTarget(message.MessageId, false, false, null, null));
            }

            // 问过但没回来的目标（不可见或已不存在）：未知，不猜作者。
            foreach (var id in batch.Where(id => !returned.Contains(id)))
                quoteTargets.Confirm(new ChatListQuoteTarget(id, false, false, null, null));
        }

        ApplyQuoteTexts();
        // 「涉及我」与胶囊都只认真实核实过的作者：刷新筛选，让新结果生效。
        filter?.Refresh();
    }

    /// <summary>
    /// 优先采用服务端明确的作者类型：user 是我，friend 与 system 都不是。
    /// 旧服务没有这个字段时沿用已有的兼容口径（没有 AgentId 即本地用户）。
    /// </summary>
    private static bool IsMine(MessageView message) => message.AuthorKind is { } kind
        ? string.Equals(kind, "user", StringComparison.OrdinalIgnoreCase)
        : message.AuthorAgentId is null;

    /// <summary>Writes the verified author into the quote capsule of an out-of-page target; unknown says so.</summary>
    private void ApplyQuoteTexts()
    {
        if (observedGroup is null) return;
        var loaded = LoadedMessageIds();
        foreach (var message in observedGroup.TimelineItems.OfType<MessageItemViewModel>()
                     .Concat(filter?.LoadedReplies() ?? []))
        {
            if (message.ReplyToMessageId is not { } targetId || loaded.Contains(targetId)) continue;
            if (quoteTargets.For(targetId) is not { } target) continue;
            var text = target.IsKnown
                ? Loc.F("Shell.0045", target.AuthorName ?? Loc.T("Shell.0003"), Shorten(target.Body))
                : Loc.T("Chat.List.QuoteUnknown");
            if (!string.Equals(message.ReplyToText, text, StringComparison.Ordinal)) message.ReplyToText = text;
        }
    }

    private HashSet<Guid> LoadedMessageIds()
    {
        var ids = new HashSet<Guid>();
        if (observedGroup is null) return ids;
        foreach (var message in observedGroup.TimelineItems.OfType<MessageItemViewModel>())
            if (message.MessageId is { } id) ids.Add(id);
        foreach (var reply in filter?.LoadedReplies() ?? [])
            if (reply.MessageId is { } id) ids.Add(id);
        return ids;
    }

    private static string AuthorNameOf(MessageView message) =>
        !string.IsNullOrWhiteSpace(message.AuthorName)
            ? message.AuthorName!
            : message.AuthorAgentId is null ? Loc.T("Shell.0003") : Loc.T("Ui.0045");

    private static string Shorten(string? body) => body is { Length: > 40 } text ? text[..40] + "…" : body ?? string.Empty;

    private static string ActivityKey(string activityId, long version) => $"a:{activityId}|{version}";
    private static string BackgroundKey(ActivityBackgroundRef reference, long version) =>
        $"b:{reference.MembershipId:N}|{reference.SessionKey}|{reference.TaskId}|{version}";

    private List<ChatListThoughtRowViewModel> CollectThoughts(GroupViewModel group)
    {
        // The activity flyout already projects the current branch's work. Stored timeline
        // pages deliberately have no thought text and are never used to reconstruct it.
        var rows = new List<ChatListThoughtRowViewModel>();
        var seen = new HashSet<string>();
        foreach (var plan in group.Work.Plans)
        {
            var member = group.Members.FirstOrDefault(m => m.AgentId == plan.Owner.AgentId);
            if (member is not { CanDisplayThoughts: true }) continue;
            var entries = plan.UnplannedActivity is { } extra ? plan.Entries.Append(extra) : plan.Entries;
            foreach (var item in entries.SelectMany(entry => entry.Items))
            {
                if (!item.IsThought || string.IsNullOrWhiteSpace(item.Text)) continue;
                var key = $"thought:{plan.Owner.AgentId:N}:{plan.SessionKey.Length}:{plan.SessionKey}:{item.Id}";
                if (!seen.Add(key)) continue;
                if (!thoughtRows.TryGetValue(key, out var row) || row.Owner != member)
                {
                    row?.Update(null);
                    thoughtRows[key] = row = new ChatListThoughtRowViewModel(member, key);
                }
                row.Update(item, plan.IsLastKnown);
                rows.Add(row);
            }
        }
        foreach (var key in thoughtRows.Keys.Where(key => !seen.Contains(key)).ToArray())
        {
            thoughtRows[key].Update(null);
            thoughtRows.Remove(key);
        }
        return rows;
    }

    private List<object> CollectActivities(GroupViewModel group)
    {
        var phases = CollectPhases(group);
        var background = CollectBackground(group);
        var observed = Activities?.Items.Cast<object>() ?? Enumerable.Empty<object>();
        return phases.Cast<object>().Concat(background).Concat(observed).Concat(CollectThoughts(group)).ToList();
    }

    private bool MatchesActivity(ChatListActivityRowViewModel row) =>
        filter is not null && !filter.MentionsMe && !filter.PendingOnly
        && (row.IsPlan ? filter.ShowPlanChanges : row.IsSkill ? filter.ShowSkills : filter.ShowTools);

    /// <summary>
    /// Loaded replies become rows of their own at their own time, so a root no longer carries them inline
    /// and the global time order stays what the records say. A stored reply that already appears as a
    /// timeline row is shown once, matched by its real MessageId; a not yet confirmed local reply is
    /// matched by its object. The reader's filter still applies to these rows.
    /// </summary>
    private List<object> CollectReplyRows(IReadOnlyList<object> timeline)
    {
        if (filter is null || observedGroup is not { } group) return [];
        ObserveThreads(group);
        var shown = timeline.OfType<MessageItemViewModel>().Select(m => m.MessageId ?? m.ClientMessageId).ToHashSet();

        var rows = new List<object>();
        foreach (var reply in filter.LoadedReplies())
        {
            if (shown.Contains(reply.MessageId ?? reply.ClientMessageId)) continue;
            rows.Add(reply);
        }

        return rows;
    }

    /// <summary>Watch the open threads so replies that arrive or load later show up as rows without a manual refresh.</summary>
    private void ObserveThreads(GroupViewModel group)
    {
        foreach (var item in group.TimelineItems)
        {
            if (item is MessageItemViewModel message && observedRoots.Add(message)) message.PropertyChanged += OnRootThreadChanged;
            if (item is not ChatItemViewModel card || card.CardThreadRoots is not { } roots) continue;
            foreach (var root in roots)
                if (observedRoots.Add(root)) root.PropertyChanged += OnRootThreadChanged;
        }

        if (filter is null) return;
        foreach (var thread in filter.LoadedThreads())
        {
            if (!observedThreads.Add(thread)) continue;
            thread.Replies.CollectionChanged += OnThreadRepliesChanged;
            thread.PropertyChanged += OnThreadChanged;
        }
    }

    private void ResetThreadObservation()
    {
        foreach (var root in observedRoots) root.PropertyChanged -= OnRootThreadChanged;
        observedRoots.Clear();
        foreach (var thread in observedThreads)
        {
            thread.Replies.CollectionChanged -= OnThreadRepliesChanged;
            thread.PropertyChanged -= OnThreadChanged;
        }

        observedThreads.Clear();
    }

    private void OnRootThreadChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(MessageItemViewModel.InlineThread) or null or "")) return;
        MarkThreadDirty();
    }

    private void OnThreadRepliesChanged(object? sender, NotifyCollectionChangedEventArgs args) => MarkThreadDirty();

    private void OnThreadChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(ThreadViewModel.IsLoading) or null or "")) return;
        MarkThreadDirty();
    }

    private void MarkThreadDirty()
    {
        if (rebuilding) return;
        dirty = true;
        if (IsVisible) RebuildVisibleRows();
    }

    private List<object> Merge(IReadOnlyList<object> timeline, IReadOnlyList<object> activities, IReadOnlyList<object> replies)
    {
        // TimelineItems nests expanded replies under their roots. Sort all sources
        // together before grouping, keeping source order for equal timestamps.
        var headers = timeline.OfType<HistoryEdgeViewModel>().Take(1).Cast<object>();
        if (filter!.ShowDayDividers) headers = headers.Concat(timeline.OfType<DayDividerViewModel>());
        return headers.Concat(activities)
            .Concat(timeline.Where(item => item is not HistoryEdgeViewModel and not DayDividerViewModel))
            .Concat(replies).OrderBy(ItemTime).ToList();
    }

    private static DateTimeOffset ItemTime(object item) => item switch
    {
        HistoryEdgeViewModel => DateTimeOffset.MinValue,
        DayDividerViewModel day => new DateTimeOffset(day.Date),
        ChatListPhaseRowViewModel phase => phase.StartedAt,
        ChatListBackgroundRowViewModel background => background.StartedAt,
        ChatListThoughtRowViewModel thought => thought.StartedAt,
        ChatListActivityRowViewModel activity => activity.StartedAt,
        MessageItemViewModel message => message.CreatedAt,
        InteractionCardViewModel card => card.CreatedAt,
        ApprovalRunViewModel { Cards.Count: > 0 } run => run.Cards[0].CreatedAt,
        DecisionCardViewModel decision => decision.CreatedAt,
        TaskCardViewModel task => task.CreatedAt,
        SystemEventViewModel system => system.CreatedAt,
        _ => DateTimeOffset.MaxValue
    };

    private void TryScrollToEnd()
    {
        if (!scrollPending || !IsVisible || VisibleRows.Count == 0) return;
        QueueScrollToEnd(force: true);
    }

    private void QueueScrollToEnd(bool force)
    {
        if (!IsVisible || VisibleRows.Count == 0) return;
        scrollPending = false;
        scrollToEndForced |= force;
        if (scrollIntoViewQueued) return;
        scrollIntoViewQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var forced = scrollToEndForced;
            scrollIntoViewQueued = false;
            scrollToEndForced = false;
            if (IsVisible && VisibleRows.Count > 0 && (forced || ChatScroll.FollowsEnd(Rows)))
                Rows.ScrollIntoView(VisibleRows[^1]);
        });
    }

    private void OnActivityDetailVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is true && sender is FrameworkElement { IsLoaded: true } detail)
            Motion.Enter(detail, offsetY: -4, duration: Motion.Feedback);
    }

    /// <summary>
    /// Oversized expanded details keep the wheel inside the innermost overflowing detail container,
    /// including at its scroll boundaries, while short details forward the wheel to the outer list.
    /// </summary>
    private void OnDetailPreviewMouseWheel(object sender, MouseWheelEventArgs args)
    {
        if (args.Handled || args.Delta == 0 || sender is not ScrollViewer viewer) return;
        var source = args.OriginalSource as DependencyObject;
        if (Keyboard.Modifiers == ModifierKeys.Shift && HasScrollableHorizontalDescendant(source, viewer)) return;
        if (HasScrollableVerticalDescendant(source, viewer)) return;

        if (viewer.ScrollableHeight > 0.5)
        {
            var step = SystemParameters.WheelScrollLines == -1
                ? Math.Max(1d, viewer.ViewportHeight)
                : Math.Max(1, SystemParameters.WheelScrollLines) * 16d;
            var delta = args.Delta / (double)Mouse.MouseWheelDeltaForOneLine * step;
            var nextOffset = Math.Clamp(viewer.VerticalOffset - delta, 0, viewer.ScrollableHeight);
            var tracker = EnsureDetailTracker(viewer);
            tracker.PendingAutoScrollToEnd = false;
            tracker.PendingRestore = false;
            tracker.Record.FollowBottom = viewer.ScrollableHeight - nextOffset <= DetailBottomTolerance;
            tracker.Record.SavedOffset = nextOffset;
            viewer.ScrollToVerticalOffset(nextOffset);
            args.Handled = true;
            return;
        }

        if (FindDescendant<ScrollViewer>(Rows) is not { } outer || ReferenceEquals(outer, viewer)) return;
        args.Handled = true;
        outer.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta)
        {
            RoutedEvent = MouseWheelEvent,
            Source = outer
        });
    }

    private void OnDetailScrollLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not ScrollViewer viewer || !viewer.IsVisible) return;
        var tracker = EnsureDetailTracker(viewer);
        ApplyDetailScrollPosition(viewer, tracker);
    }

    private void OnDetailScrollUnloaded(object sender, RoutedEventArgs args)
    {
        if (sender is ScrollViewer viewer) HandleDetailScrollDetached(viewer);
    }

    private void OnDetailScrollVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not ScrollViewer viewer) return;
        if (args.NewValue is true)
        {
            var tracker = EnsureDetailTracker(viewer);
            ApplyDetailScrollPosition(viewer, tracker);
            return;
        }

        if (args.NewValue is false)
            HandleDetailScrollDetached(viewer);
    }

    private void OnDetailScrollDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not ScrollViewer viewer) return;
        if (args.NewValue is null)
        {
            HandleDetailScrollDetached(viewer);
            return;
        }
        var tracker = EnsureDetailTracker(viewer);
        if (viewer.IsVisible) ApplyDetailScrollPosition(viewer, tracker);
    }

    private void OnDetailScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (sender is not ScrollViewer viewer || !ReferenceEquals(args.OriginalSource, viewer) || !viewer.IsVisible) return;
        if (args.ExtentHeightChange == 0 && args.VerticalChange == 0 && args.ViewportHeightChange == 0) return;
        var tracker = EnsureDetailTracker(viewer);
        var reachedBottom = IsAtDetailBottom(viewer);

        if (args.ExtentHeightChange != 0 || args.ViewportHeightChange != 0)
        {
            // Layout changes can arrive with WPF un-clamping a prior offset upward (VerticalChange > 0)
            // or clamping downward as extent shrinks. Only an explicit upward move away from the bottom
            // breaks follow-bottom during a combined layout pass.
            if (tracker.Record.FollowBottom)
            {
                if (args.VerticalChange < 0 && !reachedBottom)
                {
                    tracker.PendingAutoScrollToEnd = false;
                    tracker.PendingRestore = false;
                    tracker.Record.FollowBottom = false;
                    tracker.Record.SavedOffset = viewer.VerticalOffset;
                    return;
                }

                if (viewer.ScrollableHeight - viewer.VerticalOffset > 0.5)
                    ScrollDetailToEnd(viewer, tracker);
                else
                {
                    tracker.PendingAutoScrollToEnd = false;
                    tracker.Record.SavedOffset = viewer.VerticalOffset;
                }
                return;
            }

            if (tracker.PendingRestore)
            {
                if (Math.Abs(viewer.VerticalOffset - tracker.TargetAutoOffset) <= 1.0)
                {
                    tracker.PendingRestore = false;
                    tracker.Record.SavedOffset = viewer.VerticalOffset;
                }
                else if (tracker.Record.SavedOffset is { } saved && viewer.ScrollableHeight > 0.5)
                {
                    var clamped = Math.Clamp(saved, 0, viewer.ScrollableHeight);
                    tracker.TargetAutoOffset = clamped;
                    viewer.ScrollToVerticalOffset(clamped);
                }
                return;
            }

            if (args.VerticalChange > 0 && reachedBottom)
                tracker.Record.FollowBottom = true;
            if (args.VerticalChange != 0)
                tracker.Record.SavedOffset = viewer.VerticalOffset;
            return;
        }

        if (tracker.PendingAutoScrollToEnd)
        {
            if (args.VerticalChange < 0 && !reachedBottom)
            {
                tracker.PendingAutoScrollToEnd = false;
                tracker.Record.FollowBottom = false;
                tracker.Record.SavedOffset = viewer.VerticalOffset;
                return;
            }

            var matchedTarget = Math.Abs(viewer.VerticalOffset - tracker.TargetAutoOffset) <= 1.0
                || (args.VerticalChange > 0 && reachedBottom);
            tracker.PendingAutoScrollToEnd = false;
            if (matchedTarget && tracker.Record.FollowBottom)
            {
                if (viewer.ScrollableHeight - viewer.VerticalOffset > 0.5)
                    ScrollDetailToEnd(viewer, tracker);
                else
                    tracker.Record.SavedOffset = viewer.VerticalOffset;
                return;
            }
        }

        if (tracker.PendingRestore)
        {
            var matchedRestore = Math.Abs(viewer.VerticalOffset - tracker.TargetAutoOffset) <= 1.0;
            tracker.PendingRestore = false;
            if (matchedRestore)
            {
                tracker.Record.SavedOffset = viewer.VerticalOffset;
                return;
            }
        }

        tracker.PendingRestore = false;
        tracker.Record.FollowBottom = reachedBottom;
        tracker.Record.SavedOffset = viewer.VerticalOffset;
    }

    private DetailScrollTracker EnsureDetailTracker(ScrollViewer viewer)
    {
        var tracker = scrollTrackers.GetOrCreateValue(viewer);
        var dataContext = viewer.DataContext;
        var key = DetailScrollKey(dataContext);
        if (!string.Equals(tracker.Key, key, StringComparison.Ordinal))
        {
            if (tracker.Key is not null && !IsRowExpanded(tracker.BoundDataContext))
                expandedScrollStates.Remove(tracker.Key);

            tracker.Key = key;
            tracker.BoundDataContext = dataContext;
            tracker.PendingAutoScrollToEnd = false;
            tracker.PendingRestore = false;

            if (key is not null)
            {
                if (!expandedScrollStates.TryGetValue(key, out var record))
                    expandedScrollStates[key] = record = new DetailScrollRecord();
                tracker.Record = record;
            }
            else
            {
                tracker.Record = new DetailScrollRecord();
            }
        }
        else
        {
            tracker.BoundDataContext = dataContext;
        }

        return tracker;
    }

    private void HandleDetailScrollDetached(ScrollViewer viewer)
    {
        if (!scrollTrackers.TryGetValue(viewer, out var tracker)) return;
        if (tracker.Key is not null && !IsRowExpanded(tracker.BoundDataContext))
        {
            expandedScrollStates.Remove(tracker.Key);
            tracker.Record = new DetailScrollRecord();
            tracker.Key = null;
        }
        tracker.PendingAutoScrollToEnd = false;
        tracker.PendingRestore = false;
    }

    private void ApplyDetailScrollPosition(ScrollViewer viewer, DetailScrollTracker tracker)
    {
        if (!viewer.IsVisible) return;
        if (tracker.Record.FollowBottom)
        {
            ScrollDetailToEnd(viewer, tracker);
        }
        else if (tracker.Record.SavedOffset is { } saved)
        {
            tracker.PendingAutoScrollToEnd = false;
            tracker.PendingRestore = true;
            var target = Math.Clamp(saved, 0, viewer.ScrollableHeight);
            tracker.TargetAutoOffset = target;
            viewer.ScrollToVerticalOffset(target);
            QueueDetailScrollCatchUp(viewer, tracker);
        }
    }

    private void ScrollDetailToEnd(ScrollViewer viewer, DetailScrollTracker tracker)
    {
        if (!viewer.IsVisible || !tracker.Record.FollowBottom) return;
        var target = viewer.ScrollableHeight;
        tracker.PendingRestore = false;
        if (target - viewer.VerticalOffset > 0.5)
        {
            tracker.PendingAutoScrollToEnd = true;
            tracker.TargetAutoOffset = target;
            viewer.ScrollToVerticalOffset(target);
        }
        tracker.Record.SavedOffset = target;
        QueueDetailScrollCatchUp(viewer, tracker);
    }

    private void QueueDetailScrollCatchUp(ScrollViewer viewer, DetailScrollTracker tracker)
    {
        if (tracker.CatchUpQueued) return;
        tracker.CatchUpQueued = true;
        // Render runs before Loaded so RevealRow's Loaded BringIntoView wins when locating an older child.
        viewer.Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            tracker.CatchUpQueued = false;
            if (!viewer.IsLoaded || !viewer.IsVisible) return;
            if (tracker.Record.FollowBottom)
            {
                if (viewer.ScrollableHeight - viewer.VerticalOffset > 0.5)
                {
                    tracker.PendingAutoScrollToEnd = true;
                    tracker.TargetAutoOffset = viewer.ScrollableHeight;
                    viewer.ScrollToVerticalOffset(viewer.ScrollableHeight);
                }
                tracker.Record.SavedOffset = viewer.ScrollableHeight;
            }
            else if (tracker.PendingRestore && tracker.Record.SavedOffset is { } saved)
            {
                var clamped = Math.Clamp(saved, 0, viewer.ScrollableHeight);
                if (Math.Abs(viewer.VerticalOffset - clamped) > 0.5)
                {
                    tracker.TargetAutoOffset = clamped;
                    viewer.ScrollToVerticalOffset(clamped);
                }
                else
                {
                    tracker.PendingRestore = false;
                }
            }
        });
    }

    private static bool IsAtDetailBottom(ScrollViewer viewer) =>
        viewer.ScrollableHeight <= 0.5 || viewer.ScrollableHeight - viewer.VerticalOffset <= DetailBottomTolerance;

    private static string? DetailScrollKey(object? row) => row switch
    {
        ChatListActivityGroupViewModel group => $"group:{group.Key}",
        ChatListActivityRowViewModel activity => $"activity:{activity.View.ActivityId}",
        ChatListThoughtRowViewModel thought => $"thought:{thought.Key}",
        ChatListBackgroundRowViewModel background => $"background:{background.Item.Key.MembershipId:N}:{background.Item.Key.BranchId:N}:{background.Item.Key.SessionKey}:{background.Item.Key.TaskId}",
        MessageItemViewModel message => $"message:{message.MessageId ?? message.ClientMessageId}",
        InteractionCardViewModel interaction => $"interaction:{interaction.InteractionId:N}",
        ApprovalRunViewModel { Cards.Count: > 0 } run => $"approval-run:{run.Cards[0].InteractionId:N}",
        TaskCardViewModel task => $"task:{task.TaskId:N}",
        DecisionCardViewModel decision => $"decision:{decision.MessageId:N}",
        _ => null
    };

    private static bool IsRowExpanded(object? row) => row switch
    {
        ChatListActivityGroupViewModel group => group.IsExpanded,
        ChatListActivityRowViewModel activity => activity.IsExpanded,
        ChatListThoughtRowViewModel thought => thought.IsExpanded,
        ChatListBackgroundRowViewModel background => background.Item.IsExpanded,
        ChatItemViewModel item => item.IsListExpanded,
        _ => false
    };

    internal static string? ResolveCopyText(object? row) => row switch
    {
        ChatListActivityRowViewModel activity => activity.CopyText,
        ChatListThoughtRowViewModel thought => thought.CopyText,
        ChatListBackgroundRowViewModel background => background.CopyText,
        MessageItemViewModel message => ResolveMessageCopyText(message),
        TaskCardViewModel task => JoinNonEmpty(task.GoalSummary, task.ResultSummary, task.NextStep),
        ProposalCardViewModel proposal => JoinNonEmpty(proposal.Title, proposal.Description, proposal.StatusText),
        ExecutionApprovalCardViewModel approval => JoinNonEmpty(approval.TaskTitle, approval.RequestNote, approval.StatusText),
        DecisionCardViewModel decision => decision.FallbackTitle,
        _ => null
    };

    private static string? ResolveMessageCopyText(MessageItemViewModel message)
    {
        if (message.HasBody && message.HasCode) return $"{message.Body}\n\n{message.CodeBlock}";
        if (message.HasBody) return message.Body;
        if (message.HasCode) return message.CodeBlock;
        return null;
    }

    private static string? JoinNonEmpty(params string?[] parts)
    {
        List<string>? nonEmpty = null;
        foreach (var part in parts)
        {
            if (string.IsNullOrWhiteSpace(part)) continue;
            (nonEmpty ??= []).Add(part);
        }
        return nonEmpty is null ? null : string.Join("\n", nonEmpty);
    }

    private void OnCopyDetailClick(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (sender is not Button button) return;
        var text = ResolveCopyText(button.DataContext);
        if (string.IsNullOrEmpty(text)) return;

        var copied = (CopyTextWriter ?? Presentation.ClipboardText.TrySet)(text);
        button.Tag = copied ? "Copied" : null;
        button.ToolTip = copied ? Loc.T("Chat.0026") : Loc.T("Chat.0027");
        System.Windows.Automation.AutomationProperties.SetHelpText(button,
            copied ? Loc.T("Chat.0028") : Presentation.ClipboardText.BusyMessage);

        if (copyFeedbackTimers.TryGetValue(button, out var existing))
            existing.Stop();

        var timer = new DispatcherTimer(TimeSpan.FromSeconds(1.6), DispatcherPriority.Background, (_, _) =>
        {
            if (copyFeedbackTimers.TryGetValue(button, out var active)) active.Stop();
            button.Tag = null;
            button.ToolTip = Loc.T("Chat.0064");
            System.Windows.Automation.AutomationProperties.SetHelpText(button, Loc.T("Chat.0024"));
        }, button.Dispatcher);
        copyFeedbackTimers.AddOrUpdate(button, timer);
        button.Unloaded -= OnCopyDetailButtonUnloaded;
        button.Unloaded += OnCopyDetailButtonUnloaded;
        timer.Start();
    }

    private void OnCopyDetailButtonUnloaded(object sender, RoutedEventArgs args)
    {
        if (sender is Button button && copyFeedbackTimers.TryGetValue(button, out var timer))
            timer.Stop();
    }

    private static DependencyObject? ParentOf(DependencyObject element) =>
        element is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(element)
            : LogicalTreeHelper.GetParent(element) ?? (element is ContentElement content ? ContentOperations.GetParent(content) : null);

    private static bool HasScrollableVerticalDescendant(DependencyObject? source, ScrollViewer current)
    {
        for (var node = source; node is not null && !ReferenceEquals(node, current); node = ParentOf(node))
        {
            if (node is ScrollViewer nested
                && nested.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled
                && nested.ScrollableHeight > 0.5)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasScrollableHorizontalDescendant(DependencyObject? source, ScrollViewer current)
    {
        for (var node = source; node is not null && !ReferenceEquals(node, current); node = ParentOf(node))
        {
            if (node is ScrollViewer nested
                && nested.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled
                && nested.ScrollableWidth > 0.5)
            {
                return true;
            }
        }
        return false;
    }

    private static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private void SetActivityExpanded(ChatListActivityRowViewModel row, bool expanded)
    {
        if (row.IsPlan && expanded) RefreshPlanSteps(row);
        row.IsExpanded = expanded;
    }

    private void RefreshPlanSteps(ChatListActivityRowViewModel row)
    {
        if (Group is not { } group || Activities is not { } feed) return;
        var snapshots = group.TurnAnchorResolver.GetSnapshots(group);
        Dictionary<(Guid MembershipId, string ActivityId), IReadOnlyList<ReceiverWorkPlanEntry>>? index = null;
        if (snapshots.Count > 0)
        {
            index = new Dictionary<(Guid, string), IReadOnlyList<ReceiverWorkPlanEntry>>(snapshots.Count);
            for (var s = 0; s < snapshots.Count; s++)
            {
                var snap = snapshots[s];
                if (snap.Plan is { ActivityId: { Length: > 0 } planActId, Entries: { Count: > 0 } entries })
                    index.TryAdd((snap.Attribution.MembershipId, planActId), entries);
            }
        }
        RefreshPlanSteps(row, feed, index, group.Work.Plans, group.Branches?.ViewedBranchId ?? Guid.Empty);
    }

    private static void RefreshPlanSteps(ChatListActivityRowViewModel row, TimelineActivitiesViewModel feed,
        Dictionary<(Guid MembershipId, string ActivityId), IReadOnlyList<ReceiverWorkPlanEntry>>? snapshotPlanIndex,
        IReadOnlyList<WorkPlanViewModel> plans, Guid currentBranchId)
    {
        if (snapshotPlanIndex is not null
            && snapshotPlanIndex.TryGetValue((row.View.MembershipId, row.View.ActivityId), out var entries))
        {
            row.RefreshPlanSteps(entries, feed.Items);
            return;
        }
        if (row.View.PlanUpdatedAt is not { } updatedAt) return;
        for (var p = 0; p < plans.Count; p++)
        {
            var candidate = plans[p];
            if (candidate.Entries.Count > 0
                && candidate.PlanUpdatedAt == updatedAt
                && MatchesWorkScope(row.View, candidate, currentBranchId))
            {
                var workEntries = new ReceiverWorkPlanEntry[candidate.Entries.Count];
                for (var e = 0; e < candidate.Entries.Count; e++)
                {
                    var entry = candidate.Entries[e];
                    workEntries[e] = new ReceiverWorkPlanEntry { Id = entry.Id, Text = entry.Text, Status = entry.Status };
                }
                row.RefreshPlanSteps(workEntries, feed.Items);
                return;
            }
        }
    }

    private void OnRowClick(object sender, RoutedEventArgs args)
    {
        switch ((sender as FrameworkElement)?.DataContext)
        {
            case ChatItemViewModel item:
                item.IsListExpanded = !item.IsListExpanded;
                break;
            case ChatListActivityRowViewModel activity:
                SetActivityExpanded(activity, !activity.IsExpanded);
                break;
            case ChatListThoughtRowViewModel thought:
                thought.IsExpanded = !thought.IsExpanded;
                break;
            case ChatListBackgroundRowViewModel background:
                background.Item.IsExpanded = !background.Item.IsExpanded;
                break;
            case ChatListActivityGroupViewModel group:
                group.IsExpanded = !group.IsExpanded;
                break;
            case ChatListCollapsedPhaseViewModel collapsed:
                expandedPhases.Add(collapsed.Phase.TaskId);
                dirty = true;
                RebuildVisibleRows();
                break;
        }
    }

    /// <summary>Phase header: an earlier finished phase can be folded back into its summary line.</summary>
    private void OnPhaseRowClick(object sender, RoutedEventArgs args)
    {
        if ((sender as FrameworkElement)?.DataContext is not ChatListPhaseRowViewModel phase || phase.IsActive) return;
        if (!expandedPhases.Remove(phase.TaskId)) expandedPhases.Add(phase.TaskId);
        dirty = true;
        RebuildVisibleRows();
    }

    /// <summary>
    /// 回复数量胶囊：定位到这条主楼已加载的第一条真实回复（回复各自成行，不再在主楼里内嵌展开）。
    /// 一条都还没加载时，用共享命令把线程读出来；读到的回复随后按自己的时间成行。
    /// </summary>
    private void OnReplyCapsuleClick(object sender, RoutedEventArgs args)
    {
        // 胶囊在整行按钮里：这一下只定位回复，不再顺带展开主楼。
        args.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not MessageItemViewModel message) return;
        var first = message.InlineThread?.Replies.OfType<MessageItemViewModel>().OrderBy(reply => reply.CreatedAt).FirstOrDefault()
            ?? filter?.LoadedReplies()
                .Where(reply => message.MessageId is { } rootId && reply.ParentMessageId == rootId)
                .OrderBy(reply => reply.CreatedAt)
                .FirstOrDefault();
        if (first is not null)
        {
            if (first.MessageId is { } id) _ = NavigateOrLoadAsync(new ChatListLocateRequest(MessageId: id));
            else RevealRow(first);
            return;
        }

        if (observedGroup?.ToggleThreadCommand is not { } toggle || message.MessageId is null) return;
        toggle.Execute(message);
        dirty = true;
        if (IsVisible) RebuildVisibleRows();
    }

    /// <summary>
    /// 引用胶囊：按真实的 ReplyToMessageId 定位被回复的那条消息。没有真实回复目标就不定位，
    /// 也不会用扁平 thread root 代替。
    /// </summary>
    private void OnReplyQuoteClick(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not MessageItemViewModel { ReplyToMessageId: { } targetId }) return;
        _ = NavigateOrLoadAsync(new ChatListLocateRequest(MessageId: targetId));
    }

    internal async Task NavigateOrLoadAsync(ChatListLocateRequest request)
    {
        LocateFailure.Visibility = Visibility.Collapsed;
        if (NavigateTo(request, clearFiltersWhenHidden: true) == ChatListLocateResult.Revealed) return;

        var group = observedGroup;
        var branch = group?.Branches?.ViewedBranchId;
        if (request.MessageId is { } id && DataContext is IChatHost owner && group is not null)
        {
            try
            {
                await owner.NavigateToMessageAsync(id, CancellationToken.None);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception) { /* The list shows a fixed, localized failure below. */ }
            if (!IsVisible || observedGroup != group || group.Branches?.ViewedBranchId != branch) return;
            if (NavigateTo(request, clearFiltersWhenHidden: true) == ChatListLocateResult.Revealed) return;
        }
        LocateFailure.Visibility = Visibility.Visible;
    }

    private void OnLocateInChatClick(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is { } row) RequestLocateInChat(row);
    }

    private void OnClearFilters(object sender, RoutedEventArgs args) => Filter?.Clear();

    private void OnOpenOffPagePendingClick(object sender, RoutedEventArgs args)
    {
        if (isOpeningOffPagePending) return;
        offPagePendingError = null;
        var card = offPagePendingCards.FirstOrDefault();
        var request = card is not null
            ? new ChatListLocateRequest(MessageId: card.MessageId, InteractionId: card.InteractionId)
            : new ChatListLocateRequest();
        if (OpenOffPagePendingRequested is { } handler)
        {
            handler.Invoke(request);
            return;
        }

        var edge = observedGroup?.TimelineItems.OfType<HistoryEdgeViewModel>().FirstOrDefault(item => item.HasMore);
        if (edge?.LoadCommand.CanExecute(null) == true) edge.LoadCommand.Execute(null);
    }

    private static ItemsControl? FindGroupDetails(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is ItemsControl { Name: "Details" } details) return details;
            if (FindGroupDetails(child) is { } nested) return nested;
        }
        return null;
    }
}

internal sealed class HasDetailCopyTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        !string.IsNullOrEmpty(ChatListView.ResolveCopyText(value));

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
