using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Controls;

/// <summary>
/// Keeps a small number of native history trees alive without rebinding their documents to
/// another conversation. Only the active history is visible; cached histories stay loaded and
/// laid out so returning does not rebuild their native text documents or force a fresh measure.
/// </summary>
public sealed class ChatHistoryHost : Decorator
{
    public const int CacheCapacity = 3;

    public static readonly DependencyProperty SelectedGroupProperty = DependencyProperty.Register(
        nameof(SelectedGroup), typeof(GroupViewModel), typeof(ChatHistoryHost), new PropertyMetadata(null, OnHistoryChanged));

    public static readonly DependencyProperty HistoryTemplateProperty = DependencyProperty.Register(
        nameof(HistoryTemplate), typeof(DataTemplate), typeof(ChatHistoryHost), new PropertyMetadata(null, OnTemplateChanged));

    public static readonly DependencyProperty PopOutCommandProperty = DependencyProperty.Register(
        nameof(PopOutCommand), typeof(ICommand), typeof(ChatHistoryHost), new PropertyMetadata(null, OnCommandsChanged));

    public static readonly DependencyProperty AvailableGroupsProperty = DependencyProperty.Register(
        nameof(AvailableGroups), typeof(IEnumerable), typeof(ChatHistoryHost), new PropertyMetadata(null, OnAvailableGroupsChanged));

    private static readonly DependencyPropertyKey ActiveListPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(ActiveList), typeof(ListBox), typeof(ChatHistoryHost), new PropertyMetadata(null));

    public static readonly DependencyProperty ActiveListProperty = ActiveListPropertyKey.DependencyProperty;

    public static readonly DependencyProperty ActiveUnseenCountProperty = DependencyProperty.Register(
        nameof(ActiveUnseenCount), typeof(int), typeof(ChatHistoryHost), new PropertyMetadata(0));

    private static readonly DependencyPropertyKey IsPreparingPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsPreparing), typeof(bool), typeof(ChatHistoryHost), new PropertyMetadata(false));

    public static readonly DependencyProperty IsPreparingProperty = IsPreparingPropertyKey.DependencyProperty;

    private readonly Dictionary<GroupViewModel, Entry> cache = [];
    private readonly LinkedList<GroupViewModel> recency = [];
    private readonly Grid listHost = new();
    private INotifyCollectionChanged? observedGroups;
    private DispatcherOperation? ownerRefresh;
    private DispatcherOperation? showHistory;
    private DispatcherOperation? reveal;
    private DispatcherOperation? revealNudge;
    private EventHandler? preparedFrame;
    private GroupViewModel? requestedGroup;
    private GroupViewModel? observedGroup;
    private int transitionVersion;
    private int scrolledTransition = -1;
    private int revealNudges;

    public ChatHistoryHost()
    {
        Child = listHost;
        DataContextChanged += (_, _) =>
        {
            ownerRefresh?.Abort();
            ClearCache();
            PrepareFor(SelectedGroup);
            if (IsLoaded)
            {
                // Re-evaluate after the new owner's Group and command bindings have propagated,
                // including the case where both owners happen to select the same Group instance.
                ownerRefresh = Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
                {
                    ownerRefresh = null;
                    showHistory?.Abort();
                    showHistory = null;
                    ShowHistory();
                });
            }
        };
        Loaded += (_, _) =>
        {
            ObserveGroups();
            PrepareFor(SelectedGroup);
            ShowHistory();
        };
        LayoutUpdated += (_, _) => QueueReveal();
        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => QueueReveal()));
        Unloaded += (_, _) =>
        {
            ownerRefresh?.Abort();
            ownerRefresh = null;
            StopObservingGroups();
            showHistory?.Abort();
            showHistory = null;
            ClearCache();
            PrepareFor(null);
        };
    }

    public GroupViewModel? SelectedGroup
    {
        get => (GroupViewModel?)GetValue(SelectedGroupProperty);
        set => SetValue(SelectedGroupProperty, value);
    }

    public DataTemplate? HistoryTemplate
    {
        get => (DataTemplate?)GetValue(HistoryTemplateProperty);
        set => SetValue(HistoryTemplateProperty, value);
    }

    public ICommand? PopOutCommand
    {
        get => (ICommand?)GetValue(PopOutCommandProperty);
        set => SetValue(PopOutCommandProperty, value);
    }

    /// <summary>Optional owner inventory; removal evicts even an inactive conversation immediately.</summary>
    public IEnumerable? AvailableGroups
    {
        get => (IEnumerable?)GetValue(AvailableGroupsProperty);
        set => SetValue(AvailableGroupsProperty, value);
    }

    public ListBox? ActiveList => (ListBox?)GetValue(ActiveListProperty);

    public int ActiveUnseenCount => (int)GetValue(ActiveUnseenCountProperty);

    public int CachedListCount => cache.Count;

    public bool IsPreparing => (bool)GetValue(IsPreparingProperty);

    /// <summary>Synchronously cover the previous history, before the owner's selection notification.</summary>
    public void PrepareFor(GroupViewModel? group)
    {
        transitionVersion++;
        revealNudges = 0;
        CancelReveal();
        requestedGroup = group;
        if (!ReferenceEquals(observedGroup, group))
        {
            if (observedGroup is not null)
                PropertyChangedEventManager.RemoveHandler(observedGroup, OnHistoryLoadingChanged, nameof(GroupViewModel.IsHistoryLoading));
            observedGroup = group;
            if (group is not null)
                PropertyChangedEventManager.AddHandler(group, OnHistoryLoadingChanged, nameof(GroupViewModel.IsHistoryLoading));
        }
        // An unloaded host must not keep the cover latched if its owner clears DataContext during
        // window close; Loaded re-raises the cover before the first queued show.
        SetValue(IsPreparingPropertyKey, group is not null && IsLoaded);
        InvalidateVisual();
        if (group is not null && IsLoaded)
        {
            var version = transitionVersion;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (version == transitionVersion && IsPreparing) QueueReveal();
            });
        }
    }

    internal void NotifyContentPrepared()
    {
        if (IsPreparing) QueueReveal();
    }

    private void OnHistoryLoadingChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (observedGroup is { IsHistoryLoading: true } group
            && ReferenceEquals(group, SelectedGroup) && ReferenceEquals(group, requestedGroup))
            PrepareFor(group);
        InvalidateArrange();
        QueueReveal();
    }

    private static bool IsGroupHistorySource(object? itemsSource, GroupViewModel group) =>
        ReferenceEquals(itemsSource, group.ChatItems) || ReferenceEquals(itemsSource, group.TimelineItems);

    private bool ActiveListIs(GroupViewModel group) =>
        ActiveList is { } list && cache.TryGetValue(group, out var entry) && ReferenceEquals(entry.List, list)
        && IsGroupHistorySource(list.ItemsSource, group);

    private bool IsBindingAndLayoutReady() => IsLoaded && requestedGroup is { IsHistoryLoading: false } group &&
        ReferenceEquals(group, SelectedGroup) && cache.TryGetValue(group, out var entry) &&
        ReferenceEquals(entry.List, ActiveList) && entry.List.Visibility == Visibility.Visible &&
        IsGroupHistorySource(entry.List.ItemsSource, group) && entry.List.IsLoaded &&
        entry.List.IsMeasureValid && entry.List.IsArrangeValid &&
        !HasPreparingVisibleMessages(entry.List);

    private bool IsTargetReady()
    {
        if (!IsBindingAndLayoutReady()) return false;
        if (revealNudges >= 8) return true;
        var list = cache[requestedGroup!].List;
        return list.Items.Count == 0 || !ChatScroll.FollowsEnd(list) ||
            list.ItemContainerGenerator.ContainerFromIndex(list.Items.Count - 1) is FrameworkElement &&
            FindViewer(list) is { } viewer && viewer.ScrollableHeight - viewer.VerticalOffset <= 1;
    }

    private static bool HasPreparingVisibleMessages(ListBox list)
    {
        if (FindViewer(list) is not { } viewer || FindItemsHost(list) is not { } panel) return false;
        foreach (var row in panel.Children.OfType<FrameworkElement>())
        {
            if (!row.IsVisible || list.ItemContainerGenerator.ItemFromContainer(row) == DependencyProperty.UnsetValue) continue;
            var top = row.TranslatePoint(default, viewer).Y;
            // The message body can still have zero height before its first semantic chunk. Its
            // realized row, including avatar/header/margins, determines whether the reader needs it.
            if (top > viewer.ViewportHeight || top + Math.Max(1, row.ActualHeight) <= 0) continue;
            if (HasPreparingBody(row)) return true;
        }
        return false;
    }

    private static bool HasPreparingBody(DependencyObject parent)
    {
        if (parent is SelectableMessage { IsVisible: true } body && RichText.GetIsPreparing(body)) return true;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            if (HasPreparingBody(VisualTreeHelper.GetChild(parent, index))) return true;
        return false;
    }

    private static VirtualizingPanel? FindItemsHost(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is VirtualizingPanel panel) return panel;
            if (FindItemsHost(child) is { } nested) return nested;
        }
        return null;
    }

    private void QueueReveal()
    {
        if (!IsPreparing || preparedFrame is not null || reveal is not null) return;
        if (!IsTargetReady())
        {
            NudgeEndScrollIfReady();
            return;
        }
        var version = transitionVersion;
        TimeSpan? previousFrame = null;
        preparedFrame = (_, args) =>
        {
            // Complete one target composition pass behind the solid cover, then unmask on the
            // subsequent dispatcher turn. A second covered frame added latency without changing
            // the identity, loading, layout and final-offset checks below.
            // WPF may raise Rendering repeatedly for the same composition timestamp.
            if (args is RenderingEventArgs frame)
            {
                if (previousFrame == frame.RenderingTime) return;
                previousFrame = frame.RenderingTime;
            }
            CompositionTarget.Rendering -= preparedFrame;
            preparedFrame = null;
            reveal = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                reveal = null;
                if (version == transitionVersion && IsTargetReady()) SetValue(IsPreparingPropertyKey, false);
                else QueueReveal();
            });
        };
        CompositionTarget.Rendering += preparedFrame;
        InvalidateVisual();
    }

    private void NudgeEndScrollIfReady()
    {
        if (revealNudge is not null || revealNudges >= 8 || !IsLoaded || requestedGroup is { IsHistoryLoading: false } == false
            || requestedGroup is not { IsHistoryLoading: false } group || !ReferenceEquals(group, SelectedGroup)
            || !cache.TryGetValue(group, out var entry) || !ReferenceEquals(entry.List, ActiveList)
            || entry.List.Visibility != Visibility.Visible || !IsGroupHistorySource(entry.List.ItemsSource, group)
            || !entry.List.IsLoaded || !entry.List.IsMeasureValid || !entry.List.IsArrangeValid
            || entry.List.Items.Count == 0 || !ChatScroll.FollowsEnd(entry.List) || ChatScroll.IsFollowPending(entry.List))
            return;

        var lastIndex = entry.List.Items.Count - 1;
        var hasLastContainer = entry.List.ItemContainerGenerator.ContainerFromIndex(lastIndex) is FrameworkElement;
        var viewer = FindViewer(entry.List);
        if (hasLastContainer && viewer is not null && viewer.ScrollableHeight - viewer.VerticalOffset <= 1) return;

        revealNudges++;
        var version = transitionVersion;
        revealNudge = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            revealNudge = null;
            if (version != transitionVersion || !IsPreparing || !ReferenceEquals(ActiveList, entry.List)) return;
            if (!hasLastContainer && lastIndex < entry.List.Items.Count) entry.List.ScrollIntoView(entry.List.Items[lastIndex]);
            ChatScroll.ScrollToEnd(entry.List);
            QueueReveal();
        });
    }

    private void CancelReveal()
    {
        revealNudge?.Abort();
        revealNudge = null;
        reveal?.Abort();
        reveal = null;
        if (preparedFrame is not null) CompositionTarget.Rendering -= preparedFrame;
        preparedFrame = null;
    }

    private static void OnHistoryChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    {
        var host = (ChatHistoryHost)owner;
        host.PrepareFor((GroupViewModel?)args.NewValue);
        host.ScheduleShowHistory();
    }

    /// <summary>
    /// The cover is already up from <see cref="PrepareFor"/>. Creating or re-attaching the native
    /// history tree does not have to block the selection notification itself: run it at DataBind,
    /// before the layout/render pass that reveals the covered target. A later selection aborts the
    /// queued work, so rapid rail clicks still end on the latest conversation.
    /// </summary>
    private void ScheduleShowHistory()
    {
        showHistory?.Abort();
        showHistory = Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
        {
            showHistory = null;
            // Read the current selection when the queued turn runs; a later rail click has already
            // aborted this operation, so only the latest conversation is attached.
            ShowHistory();
        });
    }

    private static void OnTemplateChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    {
        var host = (ChatHistoryHost)owner;
        host.showHistory?.Abort();
        host.showHistory = null;
        host.ClearCache();
        host.PrepareFor(host.SelectedGroup);
        host.ShowHistory();
    }

    private static void OnCommandsChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    {
        var host = (ChatHistoryHost)owner;
        foreach (var entry in host.cache.Values)
        {
            entry.Context.PopOutCommand = host.PopOutCommand;
        }
    }

    private static void OnAvailableGroupsChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    {
        var host = (ChatHistoryHost)owner;
        host.StopObservingGroups();
        if (host.IsLoaded)
        {
            host.ObserveGroups();
        }
        host.PruneRemovedGroups();
    }

    private void ObserveGroups()
    {
        if (observedGroups is not null || AvailableGroups is not INotifyCollectionChanged collection)
        {
            return;
        }
        observedGroups = collection;
        CollectionChangedEventManager.AddHandler(collection, OnGroupsChanged);
    }

    private void StopObservingGroups()
    {
        if (observedGroups is not null)
        {
            CollectionChangedEventManager.RemoveHandler(observedGroups, OnGroupsChanged);
            observedGroups = null;
        }
    }

    private void OnGroupsChanged(object? sender, NotifyCollectionChangedEventArgs args) => PruneRemovedGroups();

    private void PruneRemovedGroups()
    {
        if (AvailableGroups is null)
        {
            return;
        }
        var available = AvailableGroups.OfType<GroupViewModel>().ToHashSet();
        foreach (var group in cache.Keys.Where(group => !available.Contains(group)).ToArray())
        {
            Remove(group);
        }
    }

    private void ShowHistory()
    {
        if (!IsLoaded)
        {
            return;
        }
        PruneRemovedGroups();
        if (SelectedGroup is not { } group || HistoryTemplate is null
            || AvailableGroups is { } groups && !groups.Cast<object>().Contains(group))
        {
            SetActive(null);
            PrepareFor(null);
            return;
        }

        if (!cache.TryGetValue(group, out var entry))
        {
            while (cache.Count >= CacheCapacity && recency.First is { } oldest)
            {
                Remove(oldest.Value);
            }
            if (HistoryTemplate.LoadContent() is not ListBox list)
            {
                throw new InvalidOperationException("The chat history template must contain a ListBox.");
            }
            ChatItemMotion.Attach(list, group, () => IsPreparing);
            var context = new HistoryContext(group, PopOutCommand);
            list.DataContext = context;
            list.Visibility = Visibility.Hidden;
            listHost.Children.Add(list);
            VirtualizingStackPanel.AddCleanUpVirtualizedItemHandler(list, KeepRecentBubble);
            NotifyCollectionChangedEventHandler reset = (_, change) =>
            {
                // A delayed Reset from the outgoing list can arrive while the new selection is
                // covered and its attach is queued at DataBind. It must not overwrite requestedGroup.
                if (change.Action == NotifyCollectionChangedAction.Reset
                    && ReferenceEquals(SelectedGroup, group) && ReferenceEquals(requestedGroup, group)
                    && ActiveListIs(group))
                    PrepareFor(group);
            };
            ((INotifyCollectionChanged)list.Items).CollectionChanged += reset;
            entry = new Entry(list, context, recency.AddLast(group), reset);
            cache.Add(group, entry);
        }
        else
        {
            recency.Remove(entry.Recency);
            recency.AddLast(entry.Recency);
        }

        var activeChanged = !ReferenceEquals(ActiveList, entry.List);
        SetActive(entry.List);
        // Loaded/ownerRefresh can reach ShowHistory after OnHistoryChanged already queued it.
        // Scroll once per transition (and when the active list changes or is not at the end),
        // instead of repeating ScrollToEnd/one more layout pass for the same attach.
        if (activeChanged || scrolledTransition != transitionVersion
            || !(entry.List.IsLoaded && ChatScroll.FollowsEnd(entry.List)))
        {
            ChatScroll.ScrollToEnd(entry.List);
            scrolledTransition = transitionVersion;
        }
    }

    // Rebuilding the activity template on every return to recent messages is expensive.
    // Retain at most the newest realized activity row, and only for an idle text message.
    private static void KeepRecentBubble(object sender, CleanUpVirtualizedItemEventArgs args)
    {
        if (sender is not ListBox list || args.Value is not FriendActivityBubbleViewModel
            {
                HasLiveStatus: false, HasRunningBackgroundTasks: false,
                CurrentMessage: { HasAttachments: false, HasCode: false, Body.Length: > 0 and <= RichText.ProgressiveFirstCharacters }
            } || args.UIElement is not ListBoxItem row ||
            VisualTreeHelper.GetParent(row) is not VirtualizingStackPanel panel) return;

        var generator = list.ItemContainerGenerator;
        var index = generator.IndexFromContainer(row);
        if (index < 0) return;
        foreach (UIElement child in panel.Children)
            if (child is ListBoxItem { Content: FriendActivityBubbleViewModel } &&
                generator.IndexFromContainer(child) > index) return;

        args.Cancel = true;
    }

    private void SetActive(ListBox? list)
    {
        if (ReferenceEquals(ActiveList, list))
        {
            return;
        }
        foreach (var child in listHost.Children.OfType<ListBox>())
        {
            if (!ReferenceEquals(child, list) && child.Visibility == Visibility.Visible)
                ChatItemMotion.Cancel(child);
            child.Visibility = ReferenceEquals(child, list) ? Visibility.Visible : Visibility.Hidden;
        }
        BindingOperations.ClearBinding(this, ActiveUnseenCountProperty);
        SetValue(ActiveUnseenCountProperty, 0);
        SetValue(ActiveListPropertyKey, list);
        if (list is not null)
        {
            BindingOperations.SetBinding(this, ActiveUnseenCountProperty, new Binding
            {
                Source = list,
                Path = new PropertyPath("(0)", ChatScroll.UnseenCountProperty),
                Mode = BindingMode.OneWay,
            });
        }
    }

    private void Remove(GroupViewModel group)
    {
        var entry = cache[group];
        if (ReferenceEquals(ActiveList, entry.List))
        {
            SetActive(null);
            if (ReferenceEquals(requestedGroup, group)) PrepareFor(null);
        }
        ChatItemMotion.Cancel(entry.List);
        VirtualizingStackPanel.RemoveCleanUpVirtualizedItemHandler(entry.List, KeepRecentBubble);
        recency.Remove(entry.Recency);
        cache.Remove(group);
        ChatItemMotion.Detach(entry.List);
        ((INotifyCollectionChanged)entry.List.Items).CollectionChanged -= entry.Reset;
        BindingOperations.ClearAllBindings(entry.List);
        entry.List.ItemsSource = null;
        entry.List.DataContext = null;
        listHost.Children.Remove(entry.List);
    }

    private void ClearCache()
    {
        CancelReveal();
        SetActive(null);
        foreach (var group in cache.Keys.ToArray())
        {
            Remove(group);
        }
    }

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

    private sealed record Entry(ListBox List, HistoryContext Context, LinkedListNode<GroupViewModel> Recency,
        NotifyCollectionChangedEventHandler Reset);

    private sealed class HistoryContext : ObservableObject
    {
        private ICommand? popOutCommand;
        public HistoryContext(GroupViewModel group, ICommand? popOutCommand)
        {
            SelectedGroup = group;
            this.popOutCommand = popOutCommand;
        }

        public GroupViewModel SelectedGroup { get; }

        public ICommand? PopOutCommand
        {
            get => popOutCommand;
            set => SetProperty(ref popOutCommand, value);
        }

    }
}
