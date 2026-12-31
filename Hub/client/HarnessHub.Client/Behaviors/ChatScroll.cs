using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Chat list scrolling: follow new items only while the reader is at the bottom, otherwise
/// count them for the "有新消息" pill. Reading history is never yanked to the end.
/// </summary>
public static class ChatScroll
{
    private const double BottomTolerance = 24;
    private const double EndHintTolerance = 2;

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(ChatScroll),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    public static readonly DependencyProperty SmoothWheelProperty = DependencyProperty.RegisterAttached(
        "SmoothWheel", typeof(bool), typeof(ChatScroll), new PropertyMetadata(false));

    public static bool GetSmoothWheel(DependencyObject element) => (bool)element.GetValue(SmoothWheelProperty);
    public static void SetSmoothWheel(DependencyObject element, bool value) => element.SetValue(SmoothWheelProperty, value);

    /// <summary>Expanding a card is a local reading action, not a request to follow its new bottom.</summary>
    public static readonly DependencyProperty PreserveViewportOnClickProperty = DependencyProperty.RegisterAttached(
        "PreserveViewportOnClick", typeof(bool), typeof(ChatScroll), new PropertyMetadata(false, (target, args) =>
        {
            if (target is not ButtonBase button) return;
            button.PreviewMouseLeftButtonDown -= OnExpansionMouseDown;
            button.Click -= OnExpansionClick;
            if (args.NewValue is true)
            {
                button.PreviewMouseLeftButtonDown += OnExpansionMouseDown;
                button.Click += OnExpansionClick;
            }
        }));

    public static bool GetPreserveViewportOnClick(DependencyObject element) => (bool)element.GetValue(PreserveViewportOnClickProperty);
    public static void SetPreserveViewportOnClick(DependencyObject element, bool value) => element.SetValue(PreserveViewportOnClickProperty, value);

    private static void OnExpansionMouseDown(object sender, MouseButtonEventArgs args) => HoldExpansion((FrameworkElement)sender);
    private static void OnExpansionClick(object sender, RoutedEventArgs args) => HoldExpansion((FrameworkElement)sender);

    internal static void HoldExpansion(FrameworkElement header, bool resumeFollow = true)
    {
        for (DependencyObject? node = header; node is not null; node = ScrollState.VisualParent(node))
        {
            if (node.GetValue(StateProperty) is ScrollState state)
            {
                state.HoldExpansion(header, resumeFollow);
                return;
            }
        }
    }

    /// <summary>Keep a renderer append at the end for pinned readers, or at the same top anchor for history readers.</summary>
    public static IDisposable HoldContentUpdate(FrameworkElement body)
    {
        for (DependencyObject? node = body; node is not null; node = ScrollState.VisualParent(node))
            if (node.GetValue(StateProperty) is ScrollState state) return state.HoldContentUpdate(body);
        return new ContentUpdateHold(() => { });
    }

    private sealed class ContentUpdateHold(Action release) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            release();
        }
    }

    /// <summary>Items that arrived while the reader was away from the bottom.</summary>
    public static readonly DependencyProperty UnseenCountProperty = DependencyProperty.RegisterAttached(
        "UnseenCount",
        typeof(int),
        typeof(ChatScroll),
        new PropertyMetadata(0));

    public static int GetUnseenCount(DependencyObject element) => (int)element.GetValue(UnseenCountProperty);

    private static void SetUnseenCount(DependencyObject element, int value) => element.SetValue(UnseenCountProperty, value);

    // The jump action reflects the viewport, independently of unread messages and the follow threshold.
    private static readonly DependencyPropertyKey CanScrollToEndPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "CanScrollToEnd", typeof(bool), typeof(ChatScroll), new PropertyMetadata(false));
    public static readonly DependencyProperty CanScrollToEndProperty = CanScrollToEndPropertyKey.DependencyProperty;
    public static bool GetCanScrollToEnd(DependencyObject element) => (bool)element.GetValue(CanScrollToEndProperty);

    internal static bool IsAtEndOffset(ScrollViewer viewer) =>
        viewer.ScrollableHeight - viewer.VerticalOffset <= EndHintTolerance;

    /// <summary>Predicate distinguishing message/card entries from chrome spacers or dividers for unseen visibility checks.</summary>
    public static Func<object, bool>? IsMessageItem { get; set; }

    /// <summary>Allows a projected timeline collection to coordinate insert anchoring and viewport holds around row re-projection.</summary>
    internal interface IScrollAnchorPolicy
    {
        bool SuppressInsertHold { get; }
        bool IsPrependingHistory { get; }
        event Action<int?>? PreserveViewportRequested;
    }

    internal static bool FollowsEnd(ItemsControl list) =>
        list.GetValue(StateProperty) is not ScrollState state || state.IsAtEnd;

    internal static bool IsFollowPending(ItemsControl list) =>
        list.GetValue(StateProperty) is ScrollState { IsFollowingNow: true };


    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State",
        typeof(ScrollState),
        typeof(ChatScroll),
        new PropertyMetadata(null));

    public static void ScrollToEnd(ItemsControl list, bool readerInitiated = false)
    {
        var state = (ScrollState?)list.GetValue(StateProperty);
        if (readerInitiated) state?.NoteReaderNavigation();
        state?.ScrollToEnd(force: true);
    }

    internal static int NavigationVersion(ItemsControl list) =>
        (list.GetValue(StateProperty) as ScrollState)?.NavigationVersion ?? 0;

    internal static bool HoldBubble(ItemsControl list, Guid sourceId) =>
        list.GetValue(StateProperty) is ScrollState state && state.HoldBubble(sourceId);

    internal static void TrackLocalAppend(ItemsControl list, object item)
    {
        if (!list.Items.Contains(item) && list.GetValue(StateProperty) is ScrollState state)
            state.LocalAppend = item;
    }

    public static NavigationHold HoldNavigation(ItemsControl list, Action? onCanceled = null)
    {
        var state = (ScrollState?)list.GetValue(StateProperty);
        var operation = state?.BeginReveal(onCanceled);
        return new NavigationHold(list, operation, () => state?.IsRevealCurrent(operation) != false, () => state?.EndReveal(operation));
    }

    public sealed class NavigationHold : IDisposable
    {
        private readonly Func<bool> current;
        private readonly Action release;
        internal NavigationHold(ItemsControl list, int? operation, Func<bool> current, Action release)
        {
            List = list;
            Operation = operation;
            this.current = current;
            this.release = release;
        }
        internal ItemsControl List { get; }
        internal int? Operation { get; }
        public bool IsCurrent => current();
        public void Dispose() => release();
    }

    /// <summary>Reveal one existing item and cancel all queued end-follow/history-anchor work.</summary>
    public static Task ScrollToItemAsync(ListBox list, object item, CancellationToken cancellationToken,
        Func<bool> isCurrent, bool smooth = false) => ScrollToElementAsync(list, item, null, cancellationToken, isCurrent, () => 24, smooth);

    /// <summary>One reveal owns realization, inner target layout, sticky-header clearance and highlighting.</summary>
    public static async Task ScrollToElementAsync(ListBox list, object item, Func<FrameworkElement, FrameworkElement?>? findTarget,
        CancellationToken cancellationToken, Func<bool> isCurrent, Func<double>? topInset = null, bool smooth = false,
        object? highlightItem = null, NavigationHold? navigation = null, bool markLocation = true)
    {
        ConversationLocationHighlight.Clear(list);
        cancellationToken.ThrowIfCancellationRequested();
        if (!isCurrent() || !list.IsLoaded || !list.Items.Contains(item))
            throw new OperationCanceledException(cancellationToken);
        var state = (ScrollState?)list.GetValue(StateProperty);
        if (navigation is not null && (!ReferenceEquals(navigation.List, list) || !navigation.IsCurrent))
            throw new OperationCanceledException(cancellationToken);
        var operation = navigation is not null ? navigation.Operation : state?.BeginReveal();
        void Verify()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!isCurrent() || !list.IsLoaded || !list.Items.Contains(item) || state?.IsRevealCurrent(operation) == false)
                throw new OperationCanceledException(cancellationToken);
        }
        async Task Glide(ScrollViewer viewer, double target)
        {
            target = Math.Clamp(target, 0, viewer.ScrollableHeight);
            if (!smooth || Motion.IsReduced) { viewer.ScrollToVerticalOffset(target); return; }
            var from = viewer.VerticalOffset;
            var distance = Math.Abs(target - from);
            if (distance < 2) return;
            var duration = Math.Clamp(260 + distance / 12, 260, 420);
            var start = DateTime.UtcNow;
            while (true)
            {
                Verify();
                var t = Math.Clamp((DateTime.UtcNow - start).TotalMilliseconds / duration, 0, 1);
                viewer.ScrollToVerticalOffset(from + (target - from) * (1 - Math.Pow(1 - t, 3)));
                if (t >= 1) return;
                await Task.Delay(16, cancellationToken);
            }
        }
        try
        {
            // Defer the native realization request too, so a wheel/cancel in the same input turn wins.
            await list.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!isCurrent() || state?.IsRevealCurrent(operation) == false)
                throw new OperationCanceledException(cancellationToken);
            if (state is not null) state.RevealTarget = item;
            var glided = false;
            if (smooth && FindDescendant<ScrollViewer>(list) is { } initialViewer
                && list.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement)
            {
                await Glide(initialViewer, initialViewer.ExtentHeight * list.Items.IndexOf(item) / Math.Max(1, list.Items.Count));
                glided = true;
            }
            if (list.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement) list.ScrollIntoView(item);
            var until = DateTime.UtcNow.AddSeconds(3);
            var settled = 0;
            var expectRealize = true;
            while (DateTime.UtcNow < until)
            {
                await list.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!isCurrent() || !list.IsLoaded || !list.Items.Contains(item) || state?.IsRevealCurrent(operation) == false)
                    throw new OperationCanceledException(cancellationToken);
                if (list.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement)
                {
                    if (expectRealize)
                    {
                        list.ScrollIntoView(item);
                        settled = 0;
                    }
                    await Task.Delay(16, cancellationToken);
                    continue;
                }
                expectRealize = false;
                if (list.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement { IsVisible: true, ActualHeight: > 0 } container
                    && (findTarget?.Invoke(container) ?? (findTarget is null ? container : null)) is { IsVisible: true, ActualHeight: > 0 } target
                    && !HasPreparingContent(target, highlightItem ?? item)
                    && FindDescendant<ScrollViewer>(list) is { } viewer)
                {
                    var inset = Math.Min(topInset?.Invoke() ?? 24, Math.Max(0, viewer.ViewportHeight - 32));
                    var top = target.TranslatePoint(default, viewer).Y;
                    var desired = Math.Clamp(viewer.VerticalOffset + top - inset, 0, viewer.ScrollableHeight);
                    if (Math.Abs(desired - viewer.VerticalOffset) > 1)
                    {
                        if (glided) viewer.ScrollToVerticalOffset(desired);
                        else
                        {
                            await Glide(viewer, desired);
                            glided = true;
                        }
                        expectRealize = true;
                        settled = 0;
                    }
                    else if ((top >= inset - 1 || desired <= 0 && top >= -1) && top + Math.Min(32, target.ActualHeight) <= viewer.ViewportHeight + 1)
                    {
                        if (++settled >= 2)
                        {
                            if (markLocation) ConversationLocationHighlight.Show(list, target, highlightItem ?? item);
                            return;
                        }
                    }
                }
                await Task.Delay(16, cancellationToken);
            }
            throw new InvalidOperationException(Loc.T("Chat.0001"));
        }
        finally { if (navigation is null) state?.EndReveal(operation); }
    }

    /// <summary>
    /// Keeps what the reader is looking at in place through a change that re-measures every item
    /// (a theme swap re-templates them). Call right before the change.
    /// </summary>
    public static void HoldPosition(ItemsControl list)
    {
        var state = (ScrollState?)list.GetValue(StateProperty);
        state?.Hold(insertedAt: null);
    }

    private static bool HasPreparingContent(DependencyObject element, object targetIdentity)
    {
        // A root's row can contain a whole thread. Navigation to the root need not await every
        // offscreen reply; each reply's own navigation waits for its own semantic content.
        if (element is FrameworkElement { DataContext: ChatItemViewModel context } && !ReferenceEquals(context, targetIdentity)) return false;
        if (element is SelectableMessage { IsVisible: true } body && RichText.GetIsPreparing(body)) return true;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
            if (HasPreparingContent(VisualTreeHelper.GetChild(element, index), targetIdentity)) return true;
        return false;
    }

    private static void OnIsEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (element is not ItemsControl list || eventArgs.NewValue is not true || list.GetValue(StateProperty) is not null)
        {
            return;
        }

        list.SetValue(StateProperty, new ScrollState(list));
    }

    private sealed class ScrollState
    {
        private readonly ItemsControl list;
        private ScrollViewer? viewer;
        private const int MaxSettlePasses = 4;
        private const int MaxAnchorSettlePasses = 8;

        private bool atBottom = true;
        private bool held;
        private bool following;
        private bool followSettling;
        private bool revealing;
        private bool readerScrollPending;
        private bool unseenCheckPending;
        private EventHandler? readerScrollFrame;
        private double wheelDistance;
        private double wheelApplied;
        private long wheelStart;
        private TimeSpan lastWheelFrame;
        private VirtualizationCacheLength? restingCache;
        private EventHandler? contentSettleFrame;
        private EventHandler? contentSettleLayout;
        private bool inContentSettleLayout;
        private readonly Dictionary<FrameworkElement, int> renderingBodies = [];
        private readonly HashSet<object> heldAnchorItems = new(ReferenceEqualityComparer.Instance);
        private int contentUpdateSerial;
        private Action? revealCanceled;
        private bool holdingExpansion;
        private FrameworkElement? expansionContainer;
        private FrameworkElement? itemsHost;
        private int operation;
        private int followPasses;
        private DispatcherOperation? pending;
        private IScrollAnchorPolicy? anchorPolicy;
        private DependencyPropertyDescriptor? itemsSourceDescriptor;

        public bool IsAtEnd => atBottom;

        internal bool IsFollowingNow => following;
        public int NavigationVersion { get; private set; }
        public void NoteReaderNavigation() => NavigationVersion++;
        public object? LocalAppend { private get; set; }
        public object? RevealTarget { private get; set; }


        public ScrollState(ItemsControl list)
        {
            this.list = list;
            list.Loaded += (_, _) => Attach();
            list.Unloaded += (_, _) => Detach();
            // Creating a thread can insert its original message and divider above the
            // held activity. Keep the row alive until its scroll offset is corrected.
            // During a history prepend hold, also keep the currently visible anchor rows
            // realized so their measured rich-text heights survive the pre-render settle.
            VirtualizingStackPanel.AddCleanUpVirtualizedItemHandler(list, (_, args) =>
            {
                // Whole-row BringIntoView is suppressed during precise navigation.
                // Keep its offscreen row until we can measure and align the target.
                if (revealing && ReferenceEquals(args.Value, RevealTarget)) args.Cancel = true;
                else if (args.UIElement == expansionContainer && args.Value is FriendActivityBubbleViewModel) args.Cancel = true;
                else if (held && args.Value is not null && heldAnchorItems.Contains(args.Value)) args.Cancel = true;
            });
            list.PreviewMouseWheel += OnMouseWheel;
            list.PreviewKeyDown += OnKeyDown;
            list.PreviewMouseDown += OnMouseDown;
            list.PreviewGotKeyboardFocus += (_, args) => ClearRendererForUserInput(args.NewFocus);
            ((INotifyCollectionChanged)list.Items).CollectionChanged += OnItemsChanged;
            if (list.IsLoaded)
            {
                Attach();
            }
        }

        public int BeginReveal(Action? onCanceled = null)
        {
            NoteReaderNavigation();
            CancelPending();
            atBottom = false;
            revealing = true;
            revealCanceled = onCanceled;
            return operation;
        }

        public bool IsRevealCurrent(int? current) => current == operation && revealing;

        public void EndReveal(int? current)
        {
            if (current != operation) return;
            revealing = false;
            RevealTarget = null;
            revealCanceled = null;
            atBottom = IsAtBottomOffset();
            UpdateEndHint();
        }

        public void ScrollToEnd() => ScrollToEnd(force: false);

        public void ScrollToEnd(bool force)
        {
            if (revealing)
            {
                if (!force) return;
                CancelPending();
            }
            atBottom = true;
            followSettling = true;
            list.SetValue(CanScrollToEndPropertyKey, false);
            SetUnseenCount(list, 0);
            if (following || viewer is null || !list.IsLoaded)
            {
                return;
            }

            CancelPending();
            followPasses = 0;
            followSettling = true;
            following = true;
            var current = operation;
            Schedule(current, FollowEnd);
        }

        private void FollowEnd()
        {
            if (viewer is null || !atBottom)
            {
                following = false;
                followSettling = false;
                return;
            }

            // Queue one native end request and let WPF perform its normal virtualized layout.
            // ScrollIntoView + UpdateLayout used to realize and measure multiple pages of rich
            // messages synchronously, ahead of both rendering and user input.
            if (FindDescendant<VirtualizingPanel>(list) is IScrollInfo { ScrollOwner: not null } scrollInfo)
            {
                // Set the virtual panel's target before its next natural measure instead of
                // waiting for ScrollViewer to replay an end command after an intermediate layout.
                scrollInfo.SetVerticalOffset(double.PositiveInfinity);
            }
            else
            {
                viewer.ScrollToEnd();
            }
            following = false;
            var current = operation;
            list.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (current != operation || !atBottom || following || held || revealing || readerScrollPending || viewer is null || !list.IsLoaded)
                    return;
                if ((!viewer.IsMeasureValid || !viewer.IsArrangeValid || viewer.ScrollableHeight - viewer.VerticalOffset > 1)
                    && followPasses < 6)
                {
                    followPasses++;
                    following = true;
                    Schedule(current, FollowEnd);
                    return;
                }
                if (viewer.ScrollableHeight - viewer.VerticalOffset > 1) viewer.ScrollToEnd();
                followSettling = false;
            });
            list.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
            {
                if (current == operation && !following
                    && (viewer is null || viewer.ScrollableHeight - viewer.VerticalOffset <= 1 || followPasses >= 6))
                    followSettling = false;
            });
        }

        private void StopContentSettle()
        {
            if (contentSettleLayout is not null) list.LayoutUpdated -= contentSettleLayout;
            contentSettleLayout = null;
            if (contentSettleFrame is not null) CompositionTarget.Rendering -= contentSettleFrame;
            contentSettleFrame = null;
        }

        private void CancelPending()
        {
            StopReaderScrollWait();
            StopContentSettle();
            var canceled = revealCanceled;
            revealCanceled = null;
            operation++;
            followPasses = 0;
            pending?.Abort();
            pending = null;
            following = false;
            followSettling = false;
            held = false;
            heldAnchorItems.Clear();
            revealing = false;
            RevealTarget = null;
            StopHoldingExpansion();
            canceled?.Invoke();
        }

        private void OnBringIntoView(object sender, RequestBringIntoViewEventArgs args)
        {
            // Focus can queue an automatic MakeVisible for the whole item. Once it has grown,
            // that request would scroll even though its clicked header was already visible.
            if (holdingExpansion) args.Handled = true;
        }

        private void OnWholeElementBringIntoView(object sender, RequestBringIntoViewEventArgs args)
        {
            // TextSelection can queue a bounded caret rectangle after a renderer append, even
            // for an unfocused cached body. Only requests from our own marked document update
            // are suppressed; ordinary bounded navigation and real editor input stay available.
            if (IsRendererBring(args.TargetObject) || IsRendererBring(args.OriginalSource)) { args.Handled = true; return; }
            if (holdingExpansion) { args.Handled = true; return; }
            if (viewer is null || !args.TargetRect.IsEmpty || args.TargetObject is not FrameworkElement element
                || !element.IsVisible || OwningViewer(element) != viewer) return;
            // VirtualizingPanel can request the whole item while ScrollIntoView realizes it. The
            // current reveal or history hold will position its bounded target; this is not new keyboard input.
            if (revealing || held) { args.Handled = true; return; }
            // WPF focuses an entire RichTextBox/ListBoxItem on the first click. A partially visible tall
            // bubble must retain its current reading position. Explicit bounded navigation remains intact.
            var top = element.TranslatePoint(default, viewer).Y;
            if (top < viewer.ViewportHeight && top + element.ActualHeight > 0)
            {
                args.Handled = true;
                return;
            }
            // A keyboard focus target completely outside the viewport still enters with the smallest move.
            CancelPending();
            atBottom = false;
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset + (top < 0 ? top : top - viewer.ViewportHeight + Math.Min(32, element.ActualHeight)));
            args.Handled = true;
        }

        private bool IsRendererBring(object? source)
        {
            for (var node = source as DependencyObject; node is not null && node != list; node = VisualParent(node))
                if (node is FrameworkElement element && renderingBodies.ContainsKey(element)) return true;
            return false;
        }

        private void ClearRendererForUserInput(object? source)
        {
            for (var node = source as DependencyObject; node is not null && node != list; node = VisualParent(node))
                if (node is FrameworkElement element) renderingBodies.Remove(element);
        }

        private void StopHoldingExpansion()
        {
            holdingExpansion = false;
            if (expansionContainer is not null)
            {
                expansionContainer.RequestBringIntoView -= OnBringIntoView;
                expansionContainer = null;
            }
        }

        public bool HoldBubble(Guid sourceId)
        {
            if (viewer is null || itemsHost is not VirtualizingPanel panel) return false;
            foreach (var row in panel.Children.OfType<ListBoxItem>())
            {
                if (!row.IsVisible || row.DataContext is not FriendActivityBubbleViewModel bubble
                    || bubble.CurrentMessage?.MessageId != sourceId) continue;
                var top = row.TranslatePoint(default, viewer).Y;
                if (top >= viewer.ViewportHeight || top + row.ActualHeight <= 0) continue;
                HoldExpansion(row, resumeFollow: false);
                return true;
            }
            return false;
        }

        public void HoldExpansion(FrameworkElement header, bool resumeFollow)
        {
            if (viewer is null || !list.IsLoaded || !header.IsVisible) return;
            var top = header.TranslatePoint(default, viewer).Y;
            CancelPending();
            atBottom = false;
            held = true;
            holdingExpansion = true;
            // Intercept on the item, before the event reaches ScrollViewer's class handler.
            expansionContainer = ItemsControl.ContainerFromElement(list, header) as FrameworkElement;
            if (expansionContainer is not null) expansionContainer.RequestBringIntoView += OnBringIntoView;
            var current = operation;
            Schedule(current, () => SettleExpansion(current, header, top, resumeFollow, 0));
        }

        public IDisposable HoldContentUpdate(FrameworkElement body)
        {
            if (!list.IsLoaded) return new ContentUpdateHold(() => { });
            var serial = ++contentUpdateSerial;
            renderingBodies[body] = serial;
            var position = HoldContentPosition();
            return new ContentUpdateHold(() =>
            {
                position.Dispose();
                // EndChange/selection restoration may enqueue caret scrolling after this scope.
                // A later append renews its marker, so an older cleanup cannot expose that request.
                list.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
                {
                    if (renderingBodies.TryGetValue(body, out var latest) && latest == serial) renderingBodies.Remove(body);
                });
            });
        }

        private double CurrentVerticalOffset() =>
            viewer is null ? 0
            : FindDescendant<VirtualizingPanel>(list) is IScrollInfo scrollInfo && ReferenceEquals(scrollInfo.ScrollOwner, viewer)
                ? scrollInfo.VerticalOffset
                : viewer.VerticalOffset;

        private IDisposable HoldContentPosition()
        {
            if (viewer is null || !list.IsLoaded || readerScrollPending || revealing || held || following)
                return new ContentUpdateHold(() => { });
            var current = operation;
            // A pinned viewport follows the new end and never uses a history anchor.
            if (atBottom)
            {
                held = true;
                return new ContentUpdateHold(() =>
                {
                    if (current != operation || viewer is null || !list.IsLoaded) return;
                    held = false;
                    ScrollToEnd();
                });
            }
            var offset = CurrentVerticalOffset();
            var first = VisibleItems(-1).FirstOrDefault();
            var outer = first.Item is { } item ? list.ItemContainerGenerator.ContainerFromItem(item) as FrameworkElement : null;
            // A whole expanded thread is one virtualized row. Its root top does not move when an
            // earlier reply grows, so anchor the visible reply presenter within that row instead.
            var anchor = outer is not null ? FindVisibleReply(outer, viewer) ?? outer : null;
            var identity = anchor?.DataContext;
            var top = anchor?.TranslatePoint(default, viewer).Y;
            held = true;
            return new ContentUpdateHold(() =>
            {
                if (current != operation || viewer is null || !list.IsLoaded) return;
                ScheduleContentSettle(current, anchor, identity, top, offset, 0);
            });
        }

        private void ScheduleContentSettle(int current, FrameworkElement? anchor, object? identity, double? top, double offset, int pass)
        {
            if (current != operation || !list.IsLoaded || viewer is null || contentSettleFrame is not null || contentSettleLayout is not null || pending is not null) return;
            if (inContentSettleLayout)
            {
                pending = list.Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
                {
                    if (current != operation || !list.IsLoaded) return;
                    pending = null;
                    SettleContentUpdate(current, anchor, identity, top, offset, pass, finalizeOnClear: true);
                });
                return;
            }
            // Chunk construction already invalidated the document. Settle on LayoutUpdated so WPF batches
            // measure/arrange before Rendering runs; finalize held=false at Rendering once no drift remains.
            contentSettleLayout = (_, _) =>
            {
                if (inContentSettleLayout) return;
                if (current != operation || !list.IsLoaded) { StopContentSettle(); return; }
                inContentSettleLayout = true;
                try { SettleContentUpdate(current, anchor, identity, top, offset, pass, finalizeOnClear: false); }
                finally { inContentSettleLayout = false; }
            };
            contentSettleFrame = (_, _) =>
            {
                StopContentSettle();
                if (current != operation || !list.IsLoaded) return;
                SettleContentUpdate(current, anchor, identity, top, offset, pass, finalizeOnClear: true);
            };
            list.LayoutUpdated += contentSettleLayout;
            CompositionTarget.Rendering += contentSettleFrame;
            list.InvalidateVisual();
        }

        private static FrameworkElement? FindVisibleReply(DependencyObject parent, ScrollViewer viewer)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is FrameworkElement { IsVisible: false }) continue;
                if (child is ContentPresenter { DataContext: MessageItemViewModel { IsReply: true } } reply)
                {
                    var top = reply.TranslatePoint(default, viewer).Y;
                    if (top < viewer.ViewportHeight && top + reply.ActualHeight > 0) return reply;
                }
                if (FindVisibleReply(child, viewer) is { } found) return found;
            }
            return null;
        }

        private void SettleContentUpdate(int current, FrameworkElement? anchor, object? identity, double? top, double offset, int pass, bool finalizeOnClear = true)
        {
            if (viewer is null || current != operation || !list.IsLoaded) return;
            if (!list.IsMeasureValid || !list.IsArrangeValid || !viewer.IsMeasureValid || !viewer.IsArrangeValid)
            {
                if (finalizeOnClear) ScheduleContentSettle(current, anchor, identity, top, offset, pass);
                return;
            }
            var currentOffset = CurrentVerticalOffset();
            // Appending semantic blocks grows the end of a row. Preserve its TOP, including a
            // negative top for a tall message, rather than following the row's growing bottom.
            var delta = anchor is not null && top is { } previousTop && ReferenceEquals(anchor.DataContext, identity)
                && list.IsAncestorOf(anchor) && anchor.IsVisible
                ? anchor.TranslatePoint(default, viewer).Y - previousTop
                : offset - currentOffset;
            if (Math.Abs(delta) < .5 || pass >= MaxSettlePasses)
            {
                if (finalizeOnClear || pass >= MaxSettlePasses)
                {
                    StopContentSettle();
                    held = false;
                    atBottom = false;
                    UpdateEndHint();
                }
                return;
            }
            StopContentSettle();
            viewer.ScrollToVerticalOffset(currentOffset + delta);
            ScheduleContentSettle(current, anchor, identity, top, offset, pass + 1);
        }

        private void SettleExpansion(int current, FrameworkElement header, double top, bool resumeFollow, int pass)
        {
            if (viewer is null || !header.IsVisible)
            {
                held = false;
                StopHoldingExpansion();
                UpdateEndHint();
                return;
            }
            viewer.UpdateLayout();
            if (current != operation || viewer is null) return;
            var delta = header.TranslatePoint(default, viewer).Y - top;
            if (Math.Abs(delta) < 0.5 || pass >= MaxSettlePasses)
            {
                held = false;
                StopHoldingExpansion();
                atBottom = resumeFollow && IsAtBottomOffset();
                UpdateEndHint();
                return;
            }
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset + delta);
            Schedule(current, () => SettleExpansion(current, header, top, resumeFollow, pass + 1));
        }

        private void Schedule(int current, Action action, DispatcherPriority priority = DispatcherPriority.DataBind)
        {
            // Coalesce binding changes before WPF's next layout; never force layout here.
            pending = list.Dispatcher.BeginInvoke(priority, () =>
            {
                // A history anchor, bottom request or unload from another conversation must
                // never reposition the collection currently bound to this reused control.
                if (current != operation || !list.IsLoaded)
                {
                    return;
                }

                pending = null;
                action();
            });
        }

        /// <summary>
        /// Remembers the item at the top of the viewport and where its bottom edge sat, then puts it back there once
        /// layout has run. With virtualization the heights of items that are not on screen are only
        /// estimates, so a single extent-based correction lands about one item off; instead the real
        /// container is measured and the offset corrected until it stops moving (a few passes at most).
        /// </summary>
        /// <param name="insertedAt">Where history was inserted; only items below it can be anchors. Null: nothing was inserted.</param>
        public void Hold(int? insertedAt)
        {
            // If history arrives during a glide, the current row must survive the
            // prepend. Stop spending wheel distance before capturing its position.
            if (wheelDistance != 0) StopReaderScrollWait();
            if (viewer is null || held || revealing || readerScrollPending)
            {
                return;
            }

            if (atBottom)
            {
                // Pinned readers stay pinned; ScrollChanged keeps them at the end through re-layout.
                return;
            }

            var candidates = VisibleItems(insertedAt ?? -1);
            // A late arrival below the viewport does not displace a visible row.
            // In that case the extent change must not be applied to the reader.
            if (insertedAt is not null && candidates.Count == 0) return;
            var extent = viewer.ExtentHeight;
            var offset = viewer.VerticalOffset;
            heldAnchorItems.Clear();
            foreach (var candidate in candidates)
            {
                heldAnchorItems.Add(candidate.Item);
            }

            held = true;
            var current = operation;
            Schedule(current, () =>
            {
                if (viewer is null)
                {
                    heldAnchorItems.Clear();
                    held = false;
                    return;
                }

                viewer.UpdateLayout();
                if (current != operation || viewer is null)
                {
                    return;
                }

                // A candidate can disappear in the same change (a day label merged at the junction).
                if (candidates.FirstOrDefault(candidate => list.Items.Contains(candidate.Item)) is { Item: not null } anchor)
                {
                    // A realized anchor can be measured directly. A queued extent-based
                    // jump could otherwise run after we have settled that row.
                    if (insertedAt is not null && list.ItemContainerGenerator.ContainerFromItem(anchor.Item) is null)
                        viewer.ScrollToVerticalOffset(Math.Max(0, offset + (viewer.ExtentHeight - extent)));
                    SettleAnchor(current, anchor.Item, anchor.Bottom, verifyLayout: insertedAt is not null);
                }
                else
                {
                    heldAnchorItems.Clear();
                    held = false;
                    UpdateEndHint();
                }
            });
        }

        /// <summary>
        /// Lines the anchor's bottom edge up with where it was. The bottom, not the top: an anchor can
        /// lose its name header when older messages from the same author join its group, and its text
        /// must not move when that happens. Converges inside the DataBind pass before the first rendered
        /// frame so the reader never sees a flashed intermediate jump.
        /// </summary>
        private void SettleAnchor(int current, object item, double bottom, bool verifyLayout = false)
        {
            if (viewer is null)
            {
                heldAnchorItems.Clear();
                held = false;
                return;
            }

            var realizedRetries = 0;
            for (var pass = 0; pass <= MaxAnchorSettlePasses; pass++)
            {
                viewer.UpdateLayout();
                if (current != operation || viewer is null)
                {
                    return;
                }

                if (list.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement container
                    && container.IsVisible && container.ActualHeight > 0)
                {
                    var top = container.TranslatePoint(default, viewer).Y;
                    var delta = top + container.ActualHeight - bottom;
                    if (Math.Abs(delta) < 0.5 || pass >= MaxAnchorSettlePasses)
                    {
                        break;
                    }

                    viewer.ScrollToVerticalOffset(Math.Max(0, viewer.VerticalOffset + delta));
                }
                else if (realizedRetries < 2 && list is ListBox listBox)
                {
                    // The estimate overshot past the realized range: realize the anchor, then measure.
                    realizedRetries++;
                    listBox.ScrollIntoView(item);
                }
                else
                {
                    break;
                }
            }

            if (current != operation) return;
            if (verifyLayout)
            {
                // A recycled row can still have its previous height during DataBind.
                // Recheck once after the new template and virtualized cache settle.
                Schedule(current, () => SettleAnchor(current, item, bottom), DispatcherPriority.ContextIdle);
                return;
            }
            heldAnchorItems.Clear();
            held = false;
            UpdateEndHint();
        }

        /// <summary>
        /// Realized items that reach into the viewport (bottom below its top edge) and sit after
        /// <paramref name="afterIndex"/>, top-most first, with their bottom edges in viewport coordinates.
        /// </summary>
        private List<(object Item, double Bottom)> VisibleItems(int afterIndex)
        {
            var found = new List<(object Item, double Bottom)>();
            if (viewer is null || FindDescendant<VirtualizingPanel>(list) is not { } panel)
            {
                return found;
            }

            foreach (UIElement child in panel.Children)
            {
                if (child is not FrameworkElement { IsVisible: true } container)
                {
                    continue;
                }

                var top = container.TranslatePoint(default, viewer).Y;
                var bottom = top + container.ActualHeight;
                if (bottom <= 0 || top >= viewer.ViewportHeight) continue;
                var item = list.ItemContainerGenerator.ItemFromContainer(container);
                if (item != DependencyProperty.UnsetValue && (afterIndex < 0 || list.Items.IndexOf(item) > afterIndex))
                {
                    found.Add((item, bottom));
                }
            }

            found.Sort((left, right) => left.Bottom.CompareTo(right.Bottom));
            return found;
        }

        private void Attach()
        {
            if (viewer is not null)
            {
                return;
            }

            viewer = FindDescendant<ScrollViewer>(list);
            if (viewer is null)
            {
                return;
            }

            viewer.ScrollChanged += OnScrollChanged;
            itemsHost = FindDescendant<VirtualizingPanel>(list);
            if (itemsHost is not null && GetSmoothWheel(list)) itemsHost.MouseWheel += OnPanelWheel;
            itemsHost?.AddHandler(FrameworkElement.RequestBringIntoViewEvent, new RequestBringIntoViewEventHandler(OnWholeElementBringIntoView));
            itemsSourceDescriptor ??= DependencyPropertyDescriptor.FromProperty(ItemsControl.ItemsSourceProperty, typeof(ItemsControl));
            itemsSourceDescriptor?.AddValueChanged(list, OnItemsSourceChanged);
            SyncAnchorPolicy();
            ScrollToEnd();
        }

        private void Detach()
        {
            CancelPending();
            LocalAppend = null;
            renderingBodies.Clear();
            itemsSourceDescriptor?.RemoveValueChanged(list, OnItemsSourceChanged);
            UnsubscribeAnchorPolicy();
            if (itemsHost is not null) itemsHost.MouseWheel -= OnPanelWheel;
            itemsHost?.RemoveHandler(FrameworkElement.RequestBringIntoViewEvent, new RequestBringIntoViewEventHandler(OnWholeElementBringIntoView));
            itemsHost = null;
            if (viewer is not null)
            {
                viewer.ScrollChanged -= OnScrollChanged;
                viewer = null;
            }
        }

        private void OnItemsSourceChanged(object? sender, EventArgs args) => SyncAnchorPolicy();

        private void SyncAnchorPolicy()
        {
            var next = list.ItemsSource as IScrollAnchorPolicy;
            if (ReferenceEquals(anchorPolicy, next)) return;
            UnsubscribeAnchorPolicy();
            anchorPolicy = next;
            if (anchorPolicy is not null) anchorPolicy.PreserveViewportRequested += OnPreserveViewportRequested;
        }

        private void UnsubscribeAnchorPolicy()
        {
            if (anchorPolicy is null) return;
            anchorPolicy.PreserveViewportRequested -= OnPreserveViewportRequested;
            anchorPolicy = null;
        }

        private void OnPreserveViewportRequested(int? insertedAt) => Hold(insertedAt);

        private void OnMouseWheel(object sender, MouseWheelEventArgs eventArgs)
        {
            // A nested thought/code viewer owns its own wheel gestures.
            if (eventArgs.OriginalSource is DependencyObject source && (source == list || OwningViewer(source) == viewer))
            {
                if (wheelDistance * eventArgs.Delta < 0 && CanGlide(eventArgs))
                {
                    NoteReaderNavigation();
                    return;
                }
                ReaderScroll(towardHistory: eventArgs.Delta > 0);
            }
            else
            {
                NoteReaderNavigation();
            }
        }

        // Let inner scroll viewers handle the bubbling event first. Precision deltas,
        // page-at-a-time scrolling and reduced motion keep their native behaviour.
        private static bool CanGlide(MouseWheelEventArgs args) =>
            args.Delta != 0 && args.Delta % Mouse.MouseWheelDeltaForOneLine == 0
            && SystemParameters.WheelScrollLines > 0 && Keyboard.Modifiers == ModifierKeys.None && !Motion.IsReduced;

        private void OnPanelWheel(object sender, MouseWheelEventArgs args)
        {
            if (readerScrollFrame is null || !CanGlide(args) || viewer is not { ScrollableHeight: > 0 }
                || itemsHost is not IScrollInfo info || info.ScrollOwner != viewer) return;
            // Match WPF's pixel-scrolling line distance. Accumulate unconsumed pixels,
            // never an absolute offset: virtualization can rebase it between frames.
            var delta = -args.Delta / (double)Mouse.MouseWheelDeltaForOneLine * SystemParameters.WheelScrollLines * 16;
            // Keep the initial measured neighbours for the first notch. Under
            // sustained motion the deferred cache pass otherwise detaches and
            // rebinds an off-screen row on nearly every frame.
            if (wheelDistance != 0 && restingCache is null)
            {
                restingCache = VirtualizingPanel.GetCacheLength(list);
                list.SetCurrentValue(VirtualizingPanel.CacheLengthProperty, new VirtualizationCacheLength(0));
            }
            wheelDistance = Math.Clamp(wheelDistance - wheelApplied + delta, -info.VerticalOffset,
                Math.Max(0, viewer.ScrollableHeight - info.VerticalOffset));
            wheelApplied = 0;
            wheelStart = Stopwatch.GetTimestamp();
            args.Handled = true;
        }

        private bool AdvanceWheel(TimeSpan frame)
        {
            if (wheelDistance == 0 || itemsHost is not IScrollInfo info || viewer is null || !list.IsVisible) return false;
            if (lastWheelFrame == frame) return true;
            lastWheelFrame = frame;
            const double durationMs = 84;
            var t = Motion.IsReduced ? 1 : Math.Min(1, Stopwatch.GetElapsedTime(wheelStart).TotalMilliseconds / durationMs);
            var desired = t == 1 ? wheelDistance : Math.Round(wheelDistance * t);
            var step = desired - wheelApplied;
            if (step == 0) return t < 1;
            var target = Math.Clamp(info.VerticalOffset + step, 0, viewer.ScrollableHeight);
            info.SetVerticalOffset(target);
            wheelApplied = desired;
            return t < 1 && target > 0 && target < viewer.ScrollableHeight;
        }

        private void OnKeyDown(object sender, KeyEventArgs eventArgs)
        {
            ClearRendererForUserInput(eventArgs.OriginalSource);
            if (eventArgs.Key is Key.Tab or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End
                && eventArgs.OriginalSource is DependencyObject source && (source == list || OwningViewer(source) == viewer))
            {
                ReaderScroll(towardHistory: eventArgs.Key is Key.Up or Key.PageUp or Key.Home);
            }
        }

        private void OnMouseDown(object sender, MouseButtonEventArgs eventArgs)
        {
            if (wheelDistance != 0)
            {
                StopReaderScrollWait();
                atBottom = IsAtBottomOffset();
                UpdateEndHint();
            }
            ClearRendererForUserInput(eventArgs.OriginalSource);
            if (eventArgs.OriginalSource is not DependencyObject source)
            {
                return;
            }

            for (DependencyObject? node = source; node is not null && node != viewer; node = VisualParent(node))
            {
                if (node is ScrollBar && OwningViewer(node) == viewer)
                {
                    ReaderScroll(towardHistory: false);
                    break;
                }
            }
        }

        private void ReaderScroll(bool towardHistory)
        {
            NoteReaderNavigation();
            CancelPending();
            // A wheel gesture cannot leave the end while all content fits in the viewport.
            // For overflowing content, upward gestures cancel immediately, before the deferred
            // scroll command is processed; a no-op downward gesture keeps the reader pinned.
            atBottom = viewer is not null && (viewer.ScrollableHeight <= 0
                || !towardHistory && viewer.VerticalOffset >= viewer.ScrollableHeight - BottomTolerance);
            // ScrollViewer queues Home/wheel commands until layout. A renderer callback in that
            // interval must not capture the still-old viewport and restore it after the user's move.
            readerScrollPending = true;
            var current = operation;
            readerScrollFrame = (_, args) =>
            {
                if (current != operation || !list.IsLoaded) return;
                if (wheelDistance != 0 && AdvanceWheel(((RenderingEventArgs)args).RenderingTime)) return;
                StopWheelFrames();
                list.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    if (current != operation || !list.IsLoaded) return;
                    readerScrollPending = false;
                    if (viewer is not null)
                    {
                        if (!viewer.IsMeasureValid || !viewer.IsArrangeValid) viewer.UpdateLayout();
                        atBottom = IsAtBottomOffset();
                        UpdateEndHint();
                    }
                });
            };
            CompositionTarget.Rendering += readerScrollFrame;
            list.InvalidateVisual();
        }

        private void StopReaderScrollWait()
        {
            readerScrollPending = false;
            StopWheelFrames();
        }

        private void StopWheelFrames()
        {
            wheelDistance = wheelApplied = 0;
            if (readerScrollFrame is not null) CompositionTarget.Rendering -= readerScrollFrame;
            readerScrollFrame = null;
            if (restingCache is not { } cache) return;
            restingCache = null;
            list.SetCurrentValue(VirtualizingPanel.CacheLengthProperty, cache);
        }

        private static ScrollViewer? OwningViewer(DependencyObject source)
        {
            for (DependencyObject? node = source; node is not null; node = VisualParent(node))
            {
                if (node is ScrollViewer scrollViewer && scrollViewer.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled)
                {
                    return scrollViewer;
                }
            }

            return null;
        }

        internal static DependencyObject? VisualParent(DependencyObject element) =>
            element is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);

        private bool IsAtBottomOffset() => viewer is not null && viewer.VerticalOffset >= viewer.ScrollableHeight - BottomTolerance;

        private int LastMessageIndex()
        {
            for (var index = list.Items.Count - 1; index >= 0; index--)
            {
                if (IsMessageItem is null || IsMessageItem(list.Items[index])) return index;
            }
            return -1;
        }

        private bool IsLastMessageVisible()
        {
            if (viewer is null || !list.IsLoaded || list.Items.Count == 0 || viewer.ViewportHeight <= 0) return false;
            var index = LastMessageIndex();
            if (index < 0) return false;
            if (list.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement { IsVisible: true, ActualHeight: > 0 } container)
                return false;

            var target = FindNamedDescendant(container, "Bubble") ?? FindNamedDescendant(container, "Row") ?? container;
            if (!target.IsVisible || target.ActualHeight <= 0) target = container;
            FrameworkElement viewport = FindDescendant<ScrollContentPresenter>(viewer) is { IsVisible: true, ActualHeight: > 0 } presenter
                ? presenter
                : viewer;
            if (!viewport.IsAncestorOf(target)) return false;

            var top = target.TranslatePoint(default, viewport).Y;
            var bottom = top + target.ActualHeight;
            var viewportHeight = viewport.ActualHeight > 0 ? viewport.ActualHeight : viewer.ViewportHeight;
            if (viewportHeight <= 0) return false;
            var visibleOverlap = Math.Min(bottom, viewportHeight) - Math.Max(top, 0);
            var threshold = Math.Min(target.ActualHeight, 12);
            return visibleOverlap >= threshold - 0.5 && top < viewportHeight - 0.5 && bottom > 0.5;
        }

        // Layout can reach the end during an expansion or anchor hold, when ScrollChanged is ignored.
        // Reconcile the hint once the hold ends without changing the reader's follow policy.
        private void UpdateEndHint()
        {
            if (viewer is null) return;
            var canScroll = !IsAtEndOffset(viewer);
            if (GetCanScrollToEnd(list) != canScroll) list.SetValue(CanScrollToEndPropertyKey, canScroll);
            if (GetUnseenCount(list) <= 0) return;
            if (IsAtBottomOffset() || IsLastMessageVisible())
            {
                SetUnseenCount(list, 0);
                return;
            }
            ScheduleUnseenCheck();
        }

        private void ScheduleUnseenCheck()
        {
            if (unseenCheckPending || !list.IsLoaded) return;
            unseenCheckPending = true;
            var current = operation;
            list.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                unseenCheckPending = false;
                if (current != operation || !list.IsLoaded || readerScrollPending || held || following || revealing) return;
                if (GetUnseenCount(list) <= 0) return;
                if (IsAtBottomOffset() || IsLastMessageVisible()) SetUnseenCount(list, 0);
            });
        }

        private static FrameworkElement? FindNamedDescendant(DependencyObject root, string name)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            {
                var child = VisualTreeHelper.GetChild(root, index);
                if (child is FrameworkElement element && string.Equals(element.Name, name, StringComparison.Ordinal))
                    return element;
                if (FindNamedDescendant(child, name) is { } nested) return nested;
            }
            return null;
        }

        private void OnScrollChanged(object sender, ScrollChangedEventArgs eventArgs)
        {
            if (viewer is null || !ReferenceEquals(eventArgs.OriginalSource, viewer))
            {
                return;
            }

            // An explicit upward scroll before a queued FollowEnd applies cancels the delayed end jump.
            if (following && eventArgs.VerticalChange < 0 && eventArgs.ExtentHeightChange == 0 && eventArgs.ViewportHeightChange == 0)
            {
                CancelPending();
                atBottom = IsAtBottomOffset();
                UpdateEndHint();
                return;
            }

            if (readerScrollPending || held || following || revealing)
            {
                return;
            }

            var reachedBottom = IsAtBottomOffset();
            // Scrolling to an unrealized history item also replaces estimated item heights,
            // so a real upward scroll can arrive together with an extent change. Preserve that
            // departure instead of treating every combined change as layout-only.
            if (eventArgs.ExtentHeightChange != 0 || eventArgs.ViewportHeightChange != 0)
            {
                if (followSettling || IsAtEndOffset(viewer))
                {
                    atBottom = true;
                }
                else if (eventArgs.VerticalChange < 0 && !reachedBottom || eventArgs.VerticalChange != 0 && !atBottom)
                {
                    atBottom = reachedBottom;
                }

                if (atBottom)
                {
                    ScrollToEnd();
                }
                else
                {
                    UpdateEndHint();
                }

                return;
            }

            if (eventArgs.VerticalChange < 0 && !reachedBottom) followSettling = false;
            atBottom = reachedBottom;
            UpdateEndHint();
        }

        private bool IsTailBeforeTrailingActivity(int newStartingIndex, int newCount)
        {
            if (newStartingIndex < 0) return false;
            if (list.ItemsSource is IScrollAnchorPolicy { IsPrependingHistory: true }) return false;
            var afterStart = newStartingIndex + newCount;
            if (afterStart >= list.Items.Count) return true;
            for (var index = afterStart; index < list.Items.Count; index++)
            {
                if (list.Items[index] is not FriendActivityBubbleViewModel)
                {
                    return false;
                }
            }

            return true;
        }

        private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs eventArgs)
        {
            if (eventArgs.Action == NotifyCollectionChangedAction.Reset)
            {
                // Switched to another conversation: start at its latest message.
                CancelPending();
                LocalAppend = null;
                ScrollToEnd(force: true);
                return;
            }

            // Server time can move a confirmed quote or reply above its source.
            // Anchor the visible bubble before the virtualizing panel measures the move.
            if (eventArgs.Action == NotifyCollectionChangedAction.Move && !held && !following && !revealing && !readerScrollPending
                && eventArgs.NewItems is [MessageItemViewModel { IsMine: true } moved]
                && (moved.ReplyToMessageId ?? moved.ComposerQuotes.LastOrDefault()?.SourceMessageId) is { } sourceId)
            {
                HoldBubble(sourceId);
                return;
            }

            if (eventArgs.Action != NotifyCollectionChangedAction.Add || eventArgs.NewItems is null)
            {
                return;
            }

            var hasChatChild = eventArgs.NewItems.Cast<object>().Any(item => item is ChatItemViewModel { IsChatChild: true });
            var isPrepending = list.ItemsSource is IScrollAnchorPolicy { IsPrependingHistory: true };
            var appended = !hasChatChild && !isPrepending
                && (eventArgs.NewStartingIndex < 0
                    || eventArgs.NewStartingIndex >= list.Items.Count - eventArgs.NewItems.Count
                    || IsTailBeforeTrailingActivity(eventArgs.NewStartingIndex, eventArgs.NewItems.Count));
            if (!appended)
            {
                // A reply joins its own thread, which can be above or below
                // the reader. Retain the visible row without guessing the offset.
                if (hasChatChild)
                {
                    Hold(insertedAt: null);
                    return;
                }
                if (list.ItemsSource is IScrollAnchorPolicy { SuppressInsertHold: true }) return;
                // History inserted above: pixel scrolling does no anchoring by itself, so keep the
                // content the reader was looking at in place.
                Hold(eventArgs.NewStartingIndex);
                return;
            }

            var localAppend = LocalAppend;
            if (localAppend is not null && eventArgs.NewItems.Contains(localAppend))
            {
                LocalAppend = null;
                // The sending pane already owns an exact-target reveal. Leave other panes on their
                // normal scroll policy and keep a queued end jump from outliving reader input here.
                CancelPending();
                atBottom = false;
            }
            if (atBottom && !revealing)
            {
                ScrollToEnd();
            }
            else
            {
                var predicate = IsMessageItem;
                var count = eventArgs.NewItems.Cast<object>()
                    .Count(item => !ReferenceEquals(item, localAppend)
                        && item is not ChatItemViewModel { IsReturnedFromActivity: true }
                        && (predicate?.Invoke(item) ?? true));
                if (count > 0)
                {
                    SetUnseenCount(list, GetUnseenCount(list) + count);
                    // A short or reprojected list may lay out the new row without a ScrollChanged event.
                    ScheduleUnseenCheck();
                }
            }
        }
    }

    private static T? FindDescendant<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match)
            {
                return match;
            }

            if (FindDescendant<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}
