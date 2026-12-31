using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// The marker rail follows the visible chat rows. Only the current page creates WPF buttons.
/// </summary>
public partial class ChatNavigator : UserControl
{
    internal const double MinimumVisibleAreaWidth = 680;
    // 46 DIP rail, 15 DIP at the right edge and 3 DIP beside the reading column.
    internal const double ReadingColumnGutter = 64;
    internal const double MinPreviewWidth = 144;
    internal const double MaxPreviewWidth = 320;
    internal const double PreviewBodyMaxHeight = 72;
    private const double PreviewColumnGap = 6;
    private const double PreviewLeftInset = 8;
    private const double DefaultRailWidth = 46;

    public static readonly DependencyProperty ListProperty = DependencyProperty.Register(
        nameof(List), typeof(ListBox), typeof(ChatNavigator), new PropertyMetadata(null, (element, args) => ((ChatNavigator)element).OnListChanged(args)));

    public static readonly DependencyProperty GroupProperty = DependencyProperty.Register(
        nameof(Group), typeof(GroupViewModel), typeof(ChatNavigator), new PropertyMetadata(null, (element, _) => ((ChatNavigator)element).OnGroupChanged()));

    private ScrollViewer? scroll;
    private INotifyCollectionChanged? items;
    private DispatcherOperation? pending;
    private bool markersDirty = true;
    private bool widthAvailable;
    private bool viewportChanged = true;
    private double availableArea;
    private double readingColumnWidth;

    public ChatNavigator()
    {
        InitializeComponent();
        SizeChanged += (_, _) => { UpdatePreviewMaxWidth(); PositionPreview(); ResetPageLayout(); Schedule(); };
        Preview.SizeChanged += (_, _) => PositionPreview();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) markerRetriesPaused = false;
            else HidePreview();
            Schedule();
        };
        Loaded += (_, _) => { AttachMarkerGroup(); UpdatePreviewMaxWidth(); UpdateVisibility(); };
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

    internal void SetAvailableWidth(double area) => SetAvailableWidth(area, ChatView.ColumnFor(area));

    internal void SetAvailableWidth(double area, double columnWidth)
    {
        availableArea = area;
        readingColumnWidth = columnWidth;
        widthAvailable = area >= MinimumVisibleAreaWidth;
        UpdatePreviewMaxWidth();
        UpdateVisibility();
    }

    private void UpdatePreviewMaxWidth()
    {
        var area = availableArea > 0 ? availableArea : ActualWidth + Margin.Right;
        if (area <= 0) return;
        var column = readingColumnWidth > 0 ? readingColumnWidth : ChatView.ColumnFor(area);
        var railWidth = Rail.ActualWidth > 0 ? Rail.ActualWidth : DefaultRailWidth;
        var previewRight = area - Margin.Right - railWidth - Preview.Margin.Right;
        var columnRight = (area + column) / 2;
        var blankSpace = previewRight - columnRight - PreviewColumnGap;
        var limit = Math.Max(0, previewRight - PreviewLeftInset);
        var desired = Math.Clamp(blankSpace, MinPreviewWidth, MaxPreviewWidth);
        Preview.MaxWidth = Math.Floor(Math.Min(desired, limit));
    }

    // The outer viewer continues to report extent and viewport changes while this overlay is collapsed.
    private void UpdateVisibility()
    {
        Visibility = widthAvailable && scroll is { ViewportHeight: > 0, ScrollableHeight: > 0 }
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnListChanged(DependencyPropertyChangedEventArgs args)
    {
        ResetMarkerQueries();
        ResetSelection();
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
        UpdateVisibility();
        Schedule();
    }

    private void OnListLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is ListBox list) AttachScroll(list);
        UpdateVisibility();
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
        ResetSelection();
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
        if (!ReferenceEquals(args.OriginalSource, scroll)) return;
        var resized = args.ExtentHeightChange != 0 || args.ViewportHeightChange != 0;
        if (resized) UpdateVisibility();
        if (args.VerticalChange != 0 && jumpsInProgress == 0)
        {
            activated = false;
            if (!resized) browsingPage = false;
        }
        viewportChanged = true;
        Schedule();
    }

    private void Schedule()
    {
        if (!IsVisible || pending is { Status: DispatcherOperationStatus.Pending }) return;
        pending = Dispatcher.BeginInvoke(DispatcherPriority.Background, Refresh);
    }

    private void Refresh()
    {
        if (!IsVisible || List is not { } list || scroll is null) return;
        if (markersDirty)
        {
            RebuildMarkers(list, list.Items.Count);
            // Late marker results can change the latest target without moving the viewport.
            viewportChanged = true;
        }
        RefreshMarkerData();
        if (viewportChanged && jumpsInProgress == 0)
        {
            viewportChanged = false;
            // The tail can contain unmarked messages or activity after the last anchor.
            var (first, last) = !activated && ChatScroll.IsAtEndOffset(scroll)
                ? (0, list.Items.Count - 1) : VisibleRange(list);
            FollowViewport(first, last);
        }
        RenderPage();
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
            if (bounds.Bottom <= 0 || bounds.Top >= scroll.ViewportHeight) continue;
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
    public async void JumpTo(object item) => await JumpToLocalAsync(item);

    private async Task JumpToLocalAsync(object item)
    {
        if (List is not { } list || scroll is null) return;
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
