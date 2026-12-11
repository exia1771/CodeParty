using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Overview.Work;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// List presentation of the current branch. Messages/cards keep their original objects; phase and
/// background rows are composed from the existing SessionTask and BackgroundTask authorities. The list
/// does not create a second message database and does not invent activity that has no source.
/// </summary>
public partial class ChatListView : UserControl, INotifyPropertyChanged
{
    public static readonly DependencyProperty GroupProperty = DependencyProperty.Register(
        nameof(Group), typeof(GroupViewModel), typeof(ChatListView), new PropertyMetadata(null, OnGroupChanged));

    private ChatListFilterViewModel? filter;
    private GroupViewModel? observedGroup;
    private ConversationBranchesViewModel? observedBranches;
    private TimelineActivitiesViewModel? activityFeed;
    private double rowWidth = 880;
    private bool scrollPending;
    private bool dirty;
    private bool isEmpty;
    private bool prependPending;

    public ChatListView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateRowWidth();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                activityFeed?.Stop();
                observedGroup?.Work.SetWatched(this, false);
                return;
            }
            observedGroup?.Work.SetWatched(this, true);
            activityFeed?.Start();
            if (dirty) RebuildVisibleRows();
            TryScrollToEnd();
        };
        Loaded += (_, _) =>
        {
            if (observedGroup is null) BindGroup(Group);
            else EnsureFilter();
        };
        Unloaded += (_, _) => ReleaseFilter();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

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
            if (filter is not null) filter.Changed -= OnFilterChanged;
            filter = value;
            if (filter is not null) filter.Changed += OnFilterChanged;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Filter)));
        }
    }

    /// <summary>The DTO-backed activity feed; tests can inject a page through <see cref="TimelineActivitiesViewModel.ApplyPage"/>.</summary>
    public TimelineActivitiesViewModel? Activities => activityFeed;

    public bool IsEmpty
    {
        get => isEmpty;
        private set
        {
            if (isEmpty == value) return;
            isEmpty = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEmpty)));
        }
    }

    /// <summary>Narrower than the reading column cap, so long rows stay readable on wide windows.</summary>
    public double RowWidth
    {
        get => rowWidth;
        private set
        {
            if (Math.Abs(rowWidth - value) < 0.5) return;
            rowWidth = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowWidth)));
        }
    }

    /// <summary>Entered or became visible: build if dirty and reveal the latest item when this is a new branch.</summary>
    public void Activate()
    {
        activityFeed?.Start();
        if (dirty) RebuildVisibleRows();
        TryScrollToEnd();
    }

    private static void OnGroupChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args) =>
        ((ChatListView)owner).BindGroup((GroupViewModel?)args.NewValue);

    private void BindGroup(GroupViewModel? group)
    {
        if (observedGroup is not null)
        {
            observedGroup.PropertyChanged -= OnGroupPropertyChanged;
            observedGroup.Work.Changed -= OnWorkChanged;
            observedGroup.Background.PropertyChanged -= OnActivityChanged;
            observedGroup.Background.Visible.CollectionChanged -= OnActivityCollectionChanged;
            observedGroup.TimelineItems.CollectionChanged -= OnTimelineCollectionChanged;
        }
        DetachBranches();
        observedGroup?.Work.SetWatched(this, false);
        activityFeed?.Dispose();
        activityFeed = null;

        observedGroup = group;
        if (observedGroup is not null)
        {
            observedGroup.PropertyChanged += OnGroupPropertyChanged;
            observedGroup.Work.Changed += OnWorkChanged;
            observedGroup.Background.PropertyChanged += OnActivityChanged;
            observedGroup.Background.Visible.CollectionChanged += OnActivityCollectionChanged;
            observedGroup.TimelineItems.CollectionChanged += OnTimelineCollectionChanged;
            AttachBranches(observedGroup.Branches);
            AttachActivityFeed(observedGroup);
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
        if (args.PropertyName == nameof(GroupViewModel.Branches))
        {
            AttachBranches(observedGroup?.Branches);
            if (observedGroup is not null) AttachActivityFeed(observedGroup);
            dirty = true;
            if (IsVisible) RebuildVisibleRows();
        }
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
        activityFeed?.Reset();
        scrollPending = true;
        dirty = true;
        if (IsVisible) RebuildVisibleRows();
    }

    private void OnHistoryCleared(Guid branchId)
    {
        // Hard reset: drop the DTO rows and both cursors, discard any in-flight page, then read the new first page.
        activityFeed?.Reset();
        scrollPending = true;
        dirty = true;
        if (IsVisible) RebuildVisibleRows();
    }

    private void OnWorkChanged(WorkChange change) => OnActivityChanged(null, EventArgs.Empty);

    private void OnActivityFeedChanged()
    {
        if (activityFeed?.LastChangePrepended == true) prependPending = true;
        OnActivityChanged(null, EventArgs.Empty);
    }

    private void OnActivityChanged(object? sender, EventArgs args)
    {
        dirty = true;
        if (IsVisible) RebuildVisibleRows();
    }

    private void OnActivityCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args) => OnActivityChanged(sender, EventArgs.Empty);

    private void OnTimelineCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        // Older pages insert next to the history edge; remember it so Rebuild can keep the reader's top row.
        if (args.Action == NotifyCollectionChangedAction.Add && args.NewStartingIndex <= 1) prependPending = true;
    }

    private void OnFilterChanged()
    {
        dirty = true;
        if (IsVisible) RebuildVisibleRows();
    }

    /// <summary>Synthetic checks supply the same DTO feed without a live server connection.</summary>
    internal void UseActivityFeed(TimelineActivitiesViewModel feed)
    {
        activityFeed?.Dispose();
        activityFeed = feed;
        feed.Changed += () => OnActivityChanged(null, EventArgs.Empty);
        if (IsVisible) feed.Start();
        dirty = true;
        if (IsVisible) RebuildVisibleRows();
    }

    private void AttachActivityFeed(GroupViewModel group)
    {
        activityFeed?.Dispose();
        activityFeed = null;
        if (group.ProjectId is not { } projectId || group.Branches is not { } branches) return;
        activityFeed = new TimelineActivitiesViewModel(branches.Gateway, projectId, () => group.Branches?.ViewedBranchId);
        if (!activityFeed.IsSupported) return;
        activityFeed.Changed += OnActivityFeedChanged;
        if (IsVisible) activityFeed.Start();
    }

    private void EnsureFilter()
    {
        if (filter is not null || Group is not { } group) return;
        Filter = new ChatListFilterViewModel(group);
        UpdateRowWidth();
        dirty = true;
        scrollPending = true;
    }

    private void ReleaseFilter()
    {
        if (observedGroup is not null)
        {
            observedGroup.PropertyChanged -= OnGroupPropertyChanged;
            observedGroup.Work.Changed -= OnWorkChanged;
            observedGroup.Background.PropertyChanged -= OnActivityChanged;
            observedGroup.Background.Visible.CollectionChanged -= OnActivityCollectionChanged;
            observedGroup.TimelineItems.CollectionChanged -= OnTimelineCollectionChanged;
        }
        DetachBranches();
        observedGroup?.Work.SetWatched(this, false);
        activityFeed?.Dispose();
        activityFeed = null;
        Filter?.Dispose();
        Filter = null;
        observedGroup = null;
    }

    private void RebuildVisibleRows()
    {
        if (filter is null || Group is not { } group)
        {
            VisibleRows.Clear();
            IsEmpty = true;
            dirty = false;
            return;
        }

        var viewer = FindViewer(Rows);
        var offset = viewer?.VerticalOffset ?? 0;
        var extent = viewer?.ExtentHeight ?? 0;
        var atEnd = ChatScroll.FollowsEnd(Rows);
        var timeline = filter.View.Cast<object>().ToList();
        var activities = CollectActivities(group);
        var merged = Merge(timeline, activities);
        var prepend = prependPending || (!atEnd && !ReferenceEquals(merged.FirstOrDefault(), VisibleRows.FirstOrDefault()));
        prependPending = false;

        SyncVisibleRows(merged);
        IsEmpty = !merged.Any(row => row is not DayDividerViewModel and not HistoryEdgeViewModel);
        dirty = false;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!IsVisible) return;
            if (scrollPending)
            {
                scrollPending = false;
                if (VisibleRows.Count > 0) Rows.ScrollIntoView(VisibleRows[^1]);
                return;
            }
            if (atEnd && VisibleRows.Count > 0)
            {
                Rows.ScrollIntoView(VisibleRows[^1]);
                return;
            }
            var current = FindViewer(Rows);
            if (current is null) return;
            var delta = prepend ? Math.Max(0, current.ExtentHeight - extent) : 0;
            current.ScrollToVerticalOffset(offset + delta);
        });
    }

    /// <summary>Diff by reference: no full clear while scrolling, so the attached chat scroll state is not reset.</summary>
    private void SyncVisibleRows(IReadOnlyList<object> desired)
    {
        for (var index = 0; index < desired.Count; index++)
        {
            if (index < VisibleRows.Count && ReferenceEquals(VisibleRows[index], desired[index])) continue;
            var existing = VisibleRows.IndexOf(desired[index]);
            if (existing >= 0) VisibleRows.Move(existing, index);
            else VisibleRows.Insert(index, desired[index]);
        }
        while (VisibleRows.Count > desired.Count) VisibleRows.RemoveAt(VisibleRows.Count - 1);
    }

    private List<ChatListPhaseRowViewModel> CollectPhases(GroupViewModel group)
    {
        if (!filter!.ShowPhases || filter.Aggregation != ChatListAggregation.Phase || filter.MentionsMe || filter.PendingOnly)
            return [];
        var tasks = group.Work.Plans
            .SelectMany(plan => plan.CurrentTask is { } current ? plan.History.Prepend(current) : plan.History)
            .DistinctBy(task => task.TaskId)
            .OrderBy(task => task.StartedAt);
        return tasks.Select(task => new ChatListPhaseRowViewModel(task)).ToList();
    }

    private List<ChatListBackgroundRowViewModel> CollectBackground(GroupViewModel group)
    {
        if (!filter!.ShowBackground || filter.MentionsMe || filter.PendingOnly) return [];
        return group.Background.Items
            .Where(item => filter.ShowSubagents || !item.IsSubagent)
            .OrderBy(item => item.Row.Source.Task.StartedAt)
            .Select(item => new ChatListBackgroundRowViewModel(item))
            .ToList();
    }

    private List<object> CollectActivities(GroupViewModel group)
    {
        var phases = CollectPhases(group);
        var background = CollectBackground(group);
        var observed = activityFeed?.Items.Where(MatchesActivity).Cast<object>() ?? Enumerable.Empty<object>();
        return phases.Cast<object>().Concat(background).Concat(observed).OrderBy(ActivityTime).ToList();
    }

    private bool MatchesActivity(ChatListActivityRowViewModel row) =>
        filter is not null && !filter.MentionsMe && !filter.PendingOnly
        && (row.IsPlan ? filter.ShowPlanChanges : row.IsSkill ? filter.ShowSkills : filter.ShowTools);

    private static DateTimeOffset ActivityTime(object row) => row switch
    {
        ChatListPhaseRowViewModel phase => phase.StartedAt,
        ChatListBackgroundRowViewModel background => background.StartedAt,
        ChatListActivityRowViewModel activity => activity.StartedAt,
        _ => DateTimeOffset.MinValue
    };

    private List<object> Merge(IReadOnlyList<object> timeline, IReadOnlyList<object> activities)
    {
        var rows = new List<object>(timeline.Count + activities.Count);
        var historyEdge = timeline.FirstOrDefault(item => item is HistoryEdgeViewModel);
        if (historyEdge is not null) rows.Add(historyEdge);

        var activityIndex = 0;
        foreach (var item in timeline)
        {
            if (item is HistoryEdgeViewModel) continue;
            if (item is DayDividerViewModel)
            {
                if (filter!.Aggregation == ChatListAggregation.Day && filter.ShowDayDividers) rows.Add(item);
                continue;
            }

            var at = ItemTime(item);
            while (activityIndex < activities.Count && at is { } time && ActivityTime(activities[activityIndex]) <= time)
                rows.Add(activities[activityIndex++]);
            rows.Add(item);
        }
        while (activityIndex < activities.Count) rows.Add(activities[activityIndex++]);
        return rows;
    }

    private static DateTimeOffset? ItemTime(object item) => item switch
    {
        MessageItemViewModel message => message.CreatedAt,
        InteractionCardViewModel card => card.CreatedAt,
        ApprovalRunViewModel run => run.Cards.Count > 0 ? run.Cards[0].CreatedAt : null,
        DecisionCardViewModel decision => decision.CreatedAt,
        TaskCardViewModel task => task.CreatedAt,
        SystemEventViewModel system => system.CreatedAt,
        _ => null
    };

    private void TryScrollToEnd()
    {
        if (!scrollPending || !IsVisible || VisibleRows.Count == 0) return;
        scrollPending = false;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (IsVisible && VisibleRows.Count > 0) Rows.ScrollIntoView(VisibleRows[^1]);
        });
    }

    private void UpdateRowWidth()
    {
        if (ActualWidth <= 0) return;
        RowWidth = Math.Min(920, Math.Max(240, ActualWidth - 56));
    }

    private void OnRowClick(object sender, RoutedEventArgs args)
    {
        switch ((sender as FrameworkElement)?.DataContext)
        {
            case ChatItemViewModel item:
                item.IsListExpanded = !item.IsListExpanded;
                break;
            case ChatListBackgroundRowViewModel background:
                background.Item.IsExpanded = !background.Item.IsExpanded;
                break;
        }
    }

    private void OnClearFilters(object sender, RoutedEventArgs args) => Filter?.Clear();

    private static ScrollViewer? FindViewer(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is ScrollViewer viewer) return viewer;
            if (FindViewer(child) is { } nested) return nested;
        }
        return null;
    }
}
