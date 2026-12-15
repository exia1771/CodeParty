using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Behaviors;

internal enum ChatItemArrivalKind
{
    Enter,
    HandBack
}

internal readonly record struct ChatItemArrival(ChatItemViewModel Item, ChatItemArrivalKind Kind);

/// <summary>
/// Consumed once by the attached history list. Never persisted on the view model, so recycling,
/// switching conversations or paging history cannot replay an old arrival.
/// </summary>
internal interface IChatItemMotionSource
{
    event Action<ChatItemViewModel>? ItemRemoving;
    event Action<ChatItemArrival>? ItemArrived;
    event Action? AnimationsCanceled;
}

/// <summary>
/// Chat bubble motion attached to each native history list. Entrances are short render transforms;
/// exits take one bitmap snapshot and fade it in an input-transparent adorner, so removing or
/// replacing a row keeps normal layout, scroll anchoring, bottom-follow and input untouched.
/// </summary>
internal static class ChatItemMotion
{
    private readonly record struct PendingArrival(ChatItemArrivalKind Kind, long Serial);

    private static readonly ConditionalWeakTable<ListBox, Coordinator> Coordinators = new();
    private static readonly ConditionalWeakTable<FrameworkElement, Coordinator> ElementOwners = new();

    internal static event Action<ListBox>? ExitGhostCreated;
    internal static event Action<Adorner>? ExitGhostStarted;
    internal static event Action<ListBox, TimeSpan>? ExitGhostCaptured;

    public static void Attach(ListBox list, GroupViewModel group, Func<bool> isCovered)
    {
        Detach(list);
        Coordinators.Add(list, new Coordinator(list, group, isCovered));
    }

    public static void Detach(ListBox list)
    {
        if (!Coordinators.TryGetValue(list, out var coordinator)) return;
        coordinator.Dispose();
        Coordinators.Remove(list);
    }

    public static void HandleLoaded(FrameworkElement element)
    {
        var list = FindAncestorListBox(element);
        if (list is null || !Coordinators.TryGetValue(list, out var coordinator)) return;
        ElementOwners.Remove(element);
        ElementOwners.Add(element, coordinator);
        coordinator.HandleLoaded(element);
    }

    public static void HandleUnloaded(FrameworkElement element)
    {
        Motion.ResetEntrance(element);
        if (ElementOwners.TryGetValue(element, out var coordinator))
        {
            coordinator.HandleUnloaded(element);
            ElementOwners.Remove(element);
        }
    }

    public static void HandleDataContextChanged(FrameworkElement element)
    {
        Motion.ResetEntrance(element);
        if (ElementOwners.TryGetValue(element, out var coordinator)) coordinator.ForgetAnimated(element);
        if (element.IsLoaded) HandleLoaded(element);
    }

    internal static int VisibleGhostCount(ListBox list) =>
        Coordinators.TryGetValue(list, out var coordinator) ? coordinator.VisibleGhostCount : 0;

    internal static double? FirstGhostScrollDelta(ListBox list) =>
        Coordinators.TryGetValue(list, out var coordinator) ? coordinator.FirstGhostScrollDelta : null;

    internal static bool IsAttached(ListBox list) => Coordinators.TryGetValue(list, out _);

    public static void Cancel(ListBox list)
    {
        if (Coordinators.TryGetValue(list, out var coordinator)) coordinator.Cancel();
    }

    private static ListBox? FindAncestorListBox(DependencyObject element)
    {
        for (var node = VisualParent(element); node is not null; node = VisualParent(node))
        {
            if (node is ListBox list) return list;
        }
        return null;
    }

    private static DependencyObject? VisualParent(DependencyObject element) =>
        element is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(element)
            : LogicalTreeHelper.GetParent(element);

    private sealed class Coordinator : IDisposable
    {
        private const int MaxGhosts = 4;

        private readonly ListBox list;
        private readonly GroupViewModel group;
        private readonly Func<bool> isCovered;
        private readonly DependencyPropertyDescriptor? itemsSourceDescriptor;
        private readonly ScrollChangedEventHandler scrollChangedHandler;
        private readonly Dictionary<ChatItemViewModel, PendingArrival> pending = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<FrameworkElement> animated = [];
        private readonly HashSet<FrameworkElement> waitingStart = [];
        private readonly List<ExitGhostAdorner> ghosts = [];
        private ScrollViewer? viewer;
        private IChatItemMotionSource? source;
        private INotifyCollectionChanged? collection;
        private DispatcherOperation? pendingCleanup;
        private long arrivalSerial;
        private long cleanupSerial;
        private bool active;
        private bool disposed;

        public Coordinator(ListBox list, GroupViewModel group, Func<bool> isCovered)
        {
            this.list = list;
            this.group = group;
            this.isCovered = isCovered;
            scrollChangedHandler = OnViewerScrollChanged;
            itemsSourceDescriptor = DependencyPropertyDescriptor.FromProperty(
                ItemsControl.ItemsSourceProperty, typeof(ItemsControl));
            itemsSourceDescriptor?.AddValueChanged(list, OnItemsSourceChanged);
            list.Loaded += OnLoaded;
            list.Unloaded += OnUnloaded;
            SyncSource();
            if (list.IsLoaded) Activate();
        }

        private bool IsReady =>
            active && !disposed && !Motion.IsReduced
            && list.IsLoaded && list.IsVisible && list.ActualWidth > 0 && list.ActualHeight > 0
            && !group.IsHistoryLoading && !isCovered()
            && Window.GetWindow(list) is { IsVisible: true };

        private void OnLoaded(object sender, RoutedEventArgs args) => Activate();
        private void OnUnloaded(object sender, RoutedEventArgs args) => Deactivate();

        private void Activate()
        {
            if (active || disposed) return;
            active = true;
            Motion.ReducedMotionChanged += OnReducedMotionChanged;
            Motion.BubbleMotionStarted += OnBubbleMotionStarted;
            AttachViewer();
            if (Motion.IsReduced) CancelAll();
        }

        private void Deactivate()
        {
            if (!active) return;
            active = false;
            Motion.ReducedMotionChanged -= OnReducedMotionChanged;
            Motion.BubbleMotionStarted -= OnBubbleMotionStarted;
            DetachViewer();
            CancelAll();
        }

        private void OnReducedMotionChanged()
        {
            if (Motion.IsReduced) CancelAll();
        }

        private void OnBubbleMotionStarted(UIElement element, TimeSpan duration)
        {
            if (element is FrameworkElement framework && waitingStart.Remove(framework)
                && framework.DataContext is ChatItemViewModel item)
            {
                pending.Remove(item);
            }
        }

        private void OnItemsSourceChanged(object? sender, EventArgs args)
        {
            if (disposed) return;
            CancelAll();
            SyncSource();
        }

        private void AttachViewer()
        {
            viewer = FindViewer(list);
            list.AddHandler(ScrollViewer.ScrollChangedEvent, scrollChangedHandler);
            list.PreviewMouseWheel += OnPreviewReaderInput;
            list.PreviewKeyDown += OnPreviewReaderKeyDown;
            list.PreviewMouseDown += OnPreviewReaderPointerDown;
        }

        private void DetachViewer()
        {
            list.RemoveHandler(ScrollViewer.ScrollChangedEvent, scrollChangedHandler);
            list.PreviewMouseWheel -= OnPreviewReaderInput;
            list.PreviewKeyDown -= OnPreviewReaderKeyDown;
            list.PreviewMouseDown -= OnPreviewReaderPointerDown;
            viewer = null;
        }

        private void OnPreviewReaderInput(object sender, MouseWheelEventArgs args)
        {
            if (ghosts.Count > 0) CancelGhosts();
        }

        private void OnPreviewReaderKeyDown(object sender, KeyEventArgs args)
        {
            if (ghosts.Count > 0 && args.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
                CancelGhosts();
        }

        private void OnPreviewReaderPointerDown(object sender, MouseButtonEventArgs args)
        {
            if (ghosts.Count == 0 || args.OriginalSource is not DependencyObject source) return;
            for (var node = source; node is not null && node != list; node = VisualParent(node))
            {
                if (node is ScrollBar)
                {
                    CancelGhosts();
                    return;
                }
            }
        }

        private void OnViewerScrollChanged(object sender, ScrollChangedEventArgs args)
        {
            if (ghosts.Count == 0) return;
            viewer ??= FindViewer(list);
            // Only the chat list's own scroll viewport moves the exit ghosts; nested message
            // bodies, code viewers and activity trajectories raise their own bubbling ScrollChanged.
            if (viewer is null || !ReferenceEquals(args.OriginalSource, viewer)) return;
            var offset = viewer.VerticalOffset;
            foreach (var ghost in ghosts.ToArray()) ghost.UpdateScrollOffset(offset);
        }

        private void SyncSource()
        {
            DetachSource();
            var itemsSource = list.ItemsSource;
            if (itemsSource is INotifyCollectionChanged notify)
            {
                collection = notify;
                notify.CollectionChanged += OnCollectionChanged;
            }
            if (itemsSource is IChatItemMotionSource motion)
            {
                source = motion;
                motion.ItemRemoving += OnItemRemoving;
                motion.ItemArrived += OnItemArrived;
                motion.AnimationsCanceled += CancelAll;
            }
        }

        private void DetachSource()
        {
            if (collection is not null)
            {
                collection.CollectionChanged -= OnCollectionChanged;
                collection = null;
            }
            if (source is not null)
            {
                source.ItemRemoving -= OnItemRemoving;
                source.ItemArrived -= OnItemArrived;
                source.AnimationsCanceled -= CancelAll;
                source = null;
            }
        }

        private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
        {
            if (args.Action == NotifyCollectionChangedAction.Reset) CancelAll();
        }

        private void OnItemRemoving(ChatItemViewModel item)
        {
            if (!IsReady || item is not (MessageItemViewModel or FriendActivityBubbleViewModel)) return;
            if (ghosts.Count >= MaxGhosts) return;
            if (list.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement container) return;
            if (!container.IsLoaded || !container.IsVisible || container.ActualWidth <= 1 || container.ActualHeight <= 1) return;
            if (AdornerLayer.GetAdornerLayer(list) is not { } layer) return;
            var captureStarted = Stopwatch.GetTimestamp();
            if (!TryCapture(container, out var bitmap, out var bounds, out var viewport)) return;
            var captureElapsed = Stopwatch.GetElapsedTime(captureStarted);
            var ghost = new ExitGhostAdorner(this, list, bitmap, bounds, viewport,
                viewer?.VerticalOffset ?? FindViewer(list)?.VerticalOffset ?? 0);
            layer.Add(ghost);
            ghosts.Add(ghost);
            ghost.Start(Motion.BubbleExit, -4);
            ExitGhostCreated?.Invoke(list);
            ExitGhostCaptured?.Invoke(list, captureElapsed);
        }

        private bool TryCapture(FrameworkElement container, out ImageSource bitmap, out Rect bounds, out Rect viewport)
        {
            bitmap = null!;
            bounds = Rect.Empty;
            viewport = Rect.Empty;
            if (FindViewport(list) is not { } scrollViewport || scrollViewport.ActualWidth <= 1 || scrollViewport.ActualHeight <= 1)
                return false;

            var containerOffset = container.TranslatePoint(default, list);
            var containerRect = new Rect(containerOffset, new Size(container.ActualWidth, container.ActualHeight));
            var viewportOffset = scrollViewport.TranslatePoint(default, list);
            var viewportRect = new Rect(viewportOffset, new Size(scrollViewport.ActualWidth, scrollViewport.ActualHeight));
            var clip = Rect.Intersect(containerRect, viewportRect);
            if (clip.IsEmpty || clip.Width <= 1 || clip.Height <= 1) return false;

            var dpi = VisualTreeHelper.GetDpi(container);
            var scaleX = Math.Max(0.1, dpi.DpiScaleX);
            var scaleY = Math.Max(0.1, dpi.DpiScaleY);
            var pixelWidth = Math.Clamp((int)Math.Ceiling(clip.Width * scaleX), 1, 4096);
            var pixelHeight = Math.Clamp((int)Math.Ceiling(clip.Height * scaleY), 1, 4096);
            var sourceRect = new Rect(
                clip.X - containerRect.X, clip.Y - containerRect.Y, clip.Width, clip.Height);
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen())
            {
                var brush = new VisualBrush(container)
                {
                    Stretch = Stretch.Fill,
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = sourceRect
                };
                context.DrawRectangle(brush, null, new Rect(0, 0, clip.Width, clip.Height));
            }
            var raster = new RenderTargetBitmap(
                pixelWidth, pixelHeight, 96 * scaleX, 96 * scaleY, PixelFormats.Pbgra32);
            raster.Render(drawing);
            raster.Freeze();
            bitmap = raster;
            bounds = clip;
            viewport = viewportRect;
            return true;
        }

        private void OnItemArrived(ChatItemArrival arrival)
        {
            if (!IsReady) return;
            pending[arrival.Item] = new PendingArrival(arrival.Kind, ++arrivalSerial);
            cleanupSerial = arrivalSerial;
            if (pendingCleanup is null)
            {
                pendingCleanup = list.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
                {
                    pendingCleanup = null;
                    if (disposed) return;
                    var cutoff = cleanupSerial;
                    foreach (var pair in pending.ToArray())
                    {
                        if (pair.Value.Serial <= cutoff) pending.Remove(pair.Key);
                    }
                });
            }
        }

        public void HandleLoaded(FrameworkElement element)
        {
            if (!IsReady || element.DataContext is not ChatItemViewModel item) return;
            if (!pending.TryGetValue(item, out var entry) || !waitingStart.Add(element)) return;
            if (entry.Kind == ChatItemArrivalKind.HandBack)
            {
                if (item is MessageItemViewModel message) message.ConsumeReturnedFromActivity();
                Motion.EnterHandBack(element);
            }
            else
            {
                Motion.EnterBubble(element);
            }
            animated.Add(element);
        }

        public void HandleUnloaded(FrameworkElement element)
        {
            animated.Remove(element);
            waitingStart.Remove(element);
        }

        public void ForgetAnimated(FrameworkElement element)
        {
            animated.Remove(element);
            waitingStart.Remove(element);
        }

        public void RemoveGhost(ExitGhostAdorner ghost)
        {
            if (!ghosts.Remove(ghost)) return;
            ghost.Stop();
            AdornerLayer.GetAdornerLayer(list)?.Remove(ghost);
        }

        private void CancelAll()
        {
            pendingCleanup?.Abort();
            pendingCleanup = null;
            pending.Clear();
            waitingStart.Clear();
            foreach (var element in animated.ToArray()) Motion.ResetEntrance(element);
            animated.Clear();
            CancelGhosts();
        }

        private void CancelGhosts()
        {
            foreach (var ghost in ghosts.ToArray())
                RemoveGhost(ghost);
        }

        public int VisibleGhostCount => ghosts.Count(ghost => ghost.IsInViewport);

        public double? FirstGhostScrollDelta => ghosts.Count > 0 ? ghosts[0].ScrollDelta : null;

        public void Cancel() => CancelAll();

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Deactivate();
            list.Loaded -= OnLoaded;
            list.Unloaded -= OnUnloaded;
            itemsSourceDescriptor?.RemoveValueChanged(list, OnItemsSourceChanged);
            DetachSource();
        }

        private static ScrollContentPresenter? FindViewport(DependencyObject root)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            {
                var child = VisualTreeHelper.GetChild(root, index);
                if (child is ScrollContentPresenter presenter) return presenter;
                if (FindViewport(child) is { } nested) return nested;
            }
            return null;
        }

        private static ScrollViewer? FindViewer(DependencyObject root)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            {
                var child = VisualTreeHelper.GetChild(root, index);
                if (child is ScrollViewer scrollViewer) return scrollViewer;
                if (FindViewer(child) is { } nested) return nested;
            }
            return null;
        }
    }

    private sealed class ExitGhostAdorner : Adorner
    {
        private readonly Coordinator owner;
        private readonly ImageSource image;
        private readonly Rect bounds;
        private readonly Rect viewport;
        private readonly double capturedOffset;
        private readonly TranslateTransform translate = new();
        private double scrollDelta;
        private EventHandler? startHandler;
        private bool stopped;

        public ExitGhostAdorner(Coordinator owner, ListBox list, ImageSource image, Rect bounds, Rect viewport, double capturedOffset)
            : base(list)
        {
            this.owner = owner;
            this.image = image;
            this.bounds = bounds;
            this.viewport = viewport;
            this.capturedOffset = capturedOffset;
            IsHitTestVisible = false;
            Focusable = false;
            RenderTransform = translate;
        }

        public void Start(TimeSpan duration, double slideY)
        {
            if (Motion.IsReduced || duration <= TimeSpan.Zero)
            {
                owner.RemoveGhost(this);
                return;
            }
            startHandler = (_, _) =>
            {
                if (startHandler is not null) CompositionTarget.Rendering -= startHandler;
                startHandler = null;
                if (stopped) return;
                if (Motion.IsReduced)
                {
                    owner.RemoveGhost(this);
                    return;
                }
                BeginFade(duration, slideY);
            };
            // Wait for the first frame after layout so a heavy reflow cannot consume the whole fade.
            CompositionTarget.Rendering += startHandler;
        }

        private void BeginFade(TimeSpan duration, double slideY)
        {
            var fade = new DoubleAnimation(1, 0, duration) { EasingFunction = Motion.EaseOut };
            var slide = new DoubleAnimation(0, slideY, duration) { EasingFunction = Motion.EaseOut };
            fade.Completed += (_, _) =>
            {
                if (!stopped) owner.RemoveGhost(this);
            };
            BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
            translate.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
            ExitGhostStarted?.Invoke(this);
        }

        public void UpdateScrollOffset(double currentOffset)
        {
            if (stopped) return;
            scrollDelta = capturedOffset - currentOffset;
            InvalidateVisual();
        }

        public bool IsInViewport
        {
            get
            {
                if (stopped) return false;
                var shifted = new Rect(bounds.X, bounds.Y + scrollDelta, bounds.Width, bounds.Height);
                var visible = Rect.Intersect(shifted, viewport);
                return !visible.IsEmpty && visible.Width > 1 && visible.Height > 1;
            }
        }

        public double ScrollDelta => scrollDelta;

        public void Stop()
        {
            stopped = true;
            if (startHandler is not null)
            {
                CompositionTarget.Rendering -= startHandler;
                startHandler = null;
            }
            BeginAnimation(OpacityProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
        }

        protected override Size MeasureOverride(Size constraint) => AdornedElement.RenderSize;

        protected override Size ArrangeOverride(Size finalSize) => finalSize;

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (image is null || bounds.Width <= 1 || bounds.Height <= 1) return;
            drawingContext.PushClip(new RectangleGeometry(viewport));
            drawingContext.DrawImage(image, new Rect(bounds.X, bounds.Y + scrollDelta, bounds.Width, bounds.Height));
            drawingContext.Pop();
        }
    }
}
