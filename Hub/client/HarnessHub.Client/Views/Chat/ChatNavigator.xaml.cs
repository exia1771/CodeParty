using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// The chat's right-hand navigator (2026-11-10 一期 R6). Anchor positions follow the item index, not pixels, so they stay put
/// while the virtualized list estimates heights; the viewport thumb uses the same index scale (first / last item on screen).
/// Work happens at Background priority, coalesced, and only touches realized containers — never the whole list.
/// </summary>
public partial class ChatNavigator : UserControl
{
    private const double TrackInset = 14;
    /// <summary>Anchors live in a column this wide at the right edge of the overlay; the rest of the overlay is click-through.</summary>
    private const double RailWidth = 52;
    internal const double MinimumVisibleAreaWidth = 680;
    // Include the overlay's four-DIP right inset and eight DIPs of space beside its click targets.
    internal const double ReadingColumnGutter = RailWidth + 12;

    public static readonly DependencyProperty ListProperty = DependencyProperty.Register(
        nameof(List), typeof(ListBox), typeof(ChatNavigator), new PropertyMetadata(null, (element, args) => ((ChatNavigator)element).OnListChanged(args)));

    public static readonly DependencyProperty GroupProperty = DependencyProperty.Register(
        nameof(Group), typeof(GroupViewModel), typeof(ChatNavigator), new PropertyMetadata(null, (element, _) => ((ChatNavigator)element).OnGroupChanged()));

    private ScrollViewer? scroll;
    private INotifyCollectionChanged? items;
    private DispatcherOperation? pending;
    private bool markersDirty = true;

    public ChatNavigator()
    {
        InitializeComponent();
        SizeChanged += (_, _) => { markersDirty = true; Schedule(); };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) markerRetriesPaused = false;
            Schedule();
        };
        Loaded += (_, _) => AttachMarkerGroup();
        Unloaded += (_, _) => DetachMarkerGroup();
    }

    public ListBox? List
    {
        get => (ListBox?)GetValue(ListProperty);
        set => SetValue(ListProperty, value);
    }

    public GroupViewModel? Group
    {
        get => (GroupViewModel?)GetValue(GroupProperty);
        set => SetValue(GroupProperty, value);
    }

    private void OnListChanged(DependencyPropertyChangedEventArgs args)
    {
        ResetMarkerQueries();
        if (args.OldValue is ListBox old)
        {
            old.Loaded -= OnListLoaded;
            if (scroll is not null) scroll.ScrollChanged -= OnScrollChanged;
            scroll = null;
        }
        if (items is not null) items.CollectionChanged -= OnItemsChanged;
        items = null;
        if (args.NewValue is ListBox list)
        {
            items = list.Items;
            items.CollectionChanged += OnItemsChanged;
            list.Loaded += OnListLoaded;
            AttachScroll(list);
        }
        markersDirty = true;
        Schedule();
    }

    private void OnListLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is ListBox list) AttachScroll(list);
        Schedule();
    }

    private void AttachScroll(ListBox list)
    {
        if (scroll is not null) return;
        scroll = FindDescendant<ScrollViewer>(list);
        if (scroll is not null) scroll.ScrollChanged += OnScrollChanged;
    }

    private void OnGroupChanged()
    {
        DetachMarkerGroup();
        if (IsLoaded) AttachMarkerGroup();
        markersDirty = true;
        Schedule();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        markerRetriesPaused = false;
        markersDirty = true;
        Schedule();
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (ReferenceEquals(args.OriginalSource, scroll)) Schedule();
    }

    private void Schedule()
    {
        if (!IsVisible || pending is { Status: DispatcherOperationStatus.Pending }) return;
        pending = Dispatcher.BeginInvoke(DispatcherPriority.Background, Refresh);
    }

    private double TrackHeight => Math.Max(1, ActualHeight - TrackInset * 2);

    private void Refresh()
    {
        if (!IsVisible || List is not { } list || scroll is null) return;
        var count = list.Items.Count;
        var (first, last) = VisibleRange(list);
        if (markersDirty) RebuildMarkers(list, count);
        RefreshMarkerData();
        HighlightMarkers(first, last);
    }

    /// <summary>First and last item index whose container intersects the viewport; (-1, -1) when nothing is realized.</summary>
    private (int First, int Last) VisibleRange(ListBox list)
    {
        if (scroll is null) return (-1, -1);
        var panel = FindDescendant<VirtualizingPanel>(list);
        if (panel is null) return (-1, -1);
        int first = int.MaxValue, last = -1;
        foreach (var child in panel.Children.OfType<FrameworkElement>())
        {
            if (!child.IsVisible) continue;
            Rect bounds;
            try { bounds = child.TransformToAncestor(scroll).TransformBounds(new Rect(child.RenderSize)); }
            catch (InvalidOperationException) { continue; }
            if (bounds.Bottom < 0 || bounds.Top > scroll.ViewportHeight) continue;
            var index = list.ItemContainerGenerator.IndexFromContainer(child);
            if (index < 0) continue;
            first = Math.Min(first, index);
            last = Math.Max(last, index);
        }
        return last < 0 ? (-1, -1) : (first, last);
    }

    /// <summary>
    /// Glides the list so the item's top sits just below the viewport top, then flashes it like a search hit
    /// (2026-11-10 Exia：“锚点的页面位置切换采用自动滚动而不是直接跳转”). A realized item is reached in one eased scroll; an item
    /// far away (not realized under virtualization) is approached by its estimated position first, then settled precisely.
    /// Reduced motion jumps directly. A new jump, the wheel or a drag cancels the glide.
    /// </summary>
    public async void JumpTo(object item)
    {
        if (List is not { } list || scroll is null) return;
        StopGlide();
        try { await ChatScroll.ScrollToItemAsync(list, item, CancellationToken.None, () => ReferenceEquals(List, list), smooth: true); }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { }
    }

    private static T? FindAncestor<T>(DependencyObject child) where T : DependencyObject
    {
        for (DependencyObject? node = child; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is T match) return match;
        return null;
    }

    private double? OffsetOf(ListBox list, object item)
    {
        if (scroll is null || list.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement container) return null;
        try { return Math.Max(0, scroll.VerticalOffset + container.TransformToAncestor(scroll).Transform(new Point(0, 0)).Y - 24); }
        catch (InvalidOperationException) { return null; }
    }

    private void Settle(ListBox list, object item, bool animate)
    {
        if (OffsetOf(list, item) is not { } target || scroll is null) return;
        void Flash()
        {
            if (list.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement container) ConversationLocationHighlight.Show(list, container, item);
        }
        if (animate && Math.Abs(target - scroll.VerticalOffset) > 2) Glide(target, Flash);
        else
        {
            scroll.ScrollToVerticalOffset(target);
            Flash();
        }
    }

    private EventHandler? glide;

    /// <summary>Eased (cubic out, 260–420 ms by distance) scroll to <paramref name="target"/>; user wheel / drag input stops it.</summary>
    private void Glide(double target, Action? done)
    {
        if (scroll is not { } viewer) return;
        StopGlide();
        var from = viewer.VerticalOffset;
        target = Math.Clamp(target, 0, viewer.ScrollableHeight);
        var distance = Math.Abs(target - from);
        if (distance < 1) { done?.Invoke(); return; }
        var duration = Math.Clamp(260 + distance / 12, 260, 420);
        var started = DateTime.UtcNow;
        viewer.PreviewMouseWheel += CancelGlide;
        viewer.PreviewMouseDown += CancelGlide;
        glide = (_, _) =>
        {
            var t = Math.Clamp((DateTime.UtcNow - started).TotalMilliseconds / duration, 0, 1);
            var eased = 1 - Math.Pow(1 - t, 3);
            viewer.ScrollToVerticalOffset(from + (target - from) * eased);
            if (t < 1) return;
            StopGlide();
            done?.Invoke();
        };
        CompositionTarget.Rendering += glide;
    }

    private void CancelGlide(object sender, RoutedEventArgs args) => StopGlide();

    private void StopGlide()
    {
        if (glide is not null) CompositionTarget.Rendering -= glide;
        glide = null;
        if (scroll is not null)
        {
            scroll.PreviewMouseWheel -= CancelGlide;
            scroll.PreviewMouseDown -= CancelGlide;
        }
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
}
