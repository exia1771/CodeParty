using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// List presentation of the current branch's real timeline. It intentionally does not build a second
/// data model: rows are the same message/card objects, only their compact templates and filtering differ.
/// </summary>
public partial class ChatListView : UserControl, INotifyPropertyChanged
{
    public static readonly DependencyProperty GroupProperty = DependencyProperty.Register(
        nameof(Group), typeof(GroupViewModel), typeof(ChatListView), new PropertyMetadata(null, OnGroupChanged));

    private ChatListFilterViewModel? filter;
    private GroupViewModel? observedGroup;
    private double rowWidth = 880;
    private bool scrollPending;

    public ChatListView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateRowWidth();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) TryScrollToEnd();
        };
        Loaded += (_, _) => EnsureFilter();
        Unloaded += (_, _) => ReleaseFilter();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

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
            if (filter is not null) ((INotifyCollectionChanged)filter.View).CollectionChanged -= OnVisibleRowsChanged;
            filter = value;
            if (filter is not null) ((INotifyCollectionChanged)filter.View).CollectionChanged += OnVisibleRowsChanged;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Filter)));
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

    /// <summary>Explicitly entered: reveal the latest item if this is the first view or the branch changed.</summary>
    public void Activate() => TryScrollToEnd();

    private static void OnGroupChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args) =>
        ((ChatListView)owner).BindGroup((GroupViewModel?)args.NewValue);

    private void BindGroup(GroupViewModel? group)
    {
        if (observedGroup is not null) observedGroup.PropertyChanged -= OnGroupPropertyChanged;
        observedGroup = group;
        if (observedGroup is not null) observedGroup.PropertyChanged += OnGroupPropertyChanged;
        EnsureFilter();
        scrollPending = true;
        TryScrollToEnd();
    }

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(GroupViewModel.UserCallName) or null or "")
            filter?.Refresh();
    }

    private void EnsureFilter()
    {
        if (filter is not null || Group is not { } group) return;
        Filter = new ChatListFilterViewModel(group);
        UpdateRowWidth();
        scrollPending = true;
        TryScrollToEnd();
    }

    private void ReleaseFilter()
    {
        Filter?.Dispose();
        Filter = null;
    }

    private void TryScrollToEnd()
    {
        if (!scrollPending || !IsVisible || Rows.Items.Count == 0) return;
        scrollPending = false;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!IsVisible || Rows.Items.Count == 0) return;
            Rows.ScrollIntoView(Rows.Items[^1]);
        });
    }

    private void OnVisibleRowsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == NotifyCollectionChangedAction.Add && args.NewStartingIndex <= 1)
        {
            AnchorPrepend();
            return;
        }
        if (args.Action is not (NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Reset)) return;
        FollowIfAtEnd();
    }

    /// <summary>
    /// Older history is inserted above the edge. Keep the reader's current top row in place instead of
    /// letting the ListBox jump to the new first item, matching the bubble history host.
    /// </summary>
    private void AnchorPrepend()
    {
        var viewer = FindViewer(Rows);
        if (viewer is null) return;
        var offset = viewer.VerticalOffset;
        var extent = viewer.ExtentHeight;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var current = FindViewer(Rows);
            if (current is null) return;
            current.ScrollToVerticalOffset(offset + Math.Max(0, current.ExtentHeight - extent));
        });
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

    /// <summary>
    /// The attached scroll behavior is created with the list, not with each filtered view. Following here
    /// keeps live appends at the end after a branch switch without pulling a reader who scrolled up.
    /// </summary>
    private void FollowIfAtEnd()
    {
        if (Rows.Items.Count == 0 || !ChatScroll.FollowsEnd(Rows)) return;
        if (!IsVisible)
        {
            scrollPending = true;
            return;
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!IsVisible || Rows.Items.Count == 0 || !ChatScroll.FollowsEnd(Rows)) return;
            Rows.ScrollIntoView(Rows.Items[^1]);
        });
    }

    private void UpdateRowWidth()
    {
        if (ActualWidth <= 0) return;
        RowWidth = Math.Min(920, Math.Max(240, ActualWidth - 56));
    }

    private void OnRowClick(object sender, RoutedEventArgs args)
    {
        if ((sender as FrameworkElement)?.DataContext is ChatItemViewModel item)
            item.IsListExpanded = !item.IsListExpanded;
    }

    private void OnClearFilters(object sender, RoutedEventArgs args) => Filter?.Clear();
}
