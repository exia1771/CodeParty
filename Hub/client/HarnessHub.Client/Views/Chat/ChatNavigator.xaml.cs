using System.Collections.Specialized;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// The chat's right-hand navigator (2026-11-10 一期 R6). Anchor positions follow the item index, not pixels, so they stay put
/// while the virtualized list estimates heights; the viewport thumb uses the same index scale (first / last item on screen).
/// Work happens at Background priority, coalesced, and only touches realized containers — never the whole list.
/// </summary>
public partial class ChatNavigator : UserControl
{
    private const double TrackInset = 14;
    /// <summary>Off-screen reply cues are bigger and sit centred over the chat (2026-11-10 第三轮：“回复的这个头像大一点……直接放在中间”).</summary>
    private const double BigCueSize = 44;
    /// <summary>Anchors live in a column this wide at the right edge of the overlay; the rest of the overlay is click-through.</summary>
    private const double RailWidth = 52;
    internal const double MinimumVisibleAreaWidth = 680;
    // Include the overlay's four-DIP right inset and eight DIPs of space beside its click targets.
    internal const double ReadingColumnGutter = RailWidth + 12;
    /// <summary>Space kept free above the bottom edge for the “N 条新消息” capsule.</summary>
    private const double CapsuleClearance = 58;
    private static readonly TimeSpan SeenAfter = TimeSpan.FromSeconds(1.6);
    /// <summary>
    /// A reply cue waits this long before it appears, so a burst of replies shows one bubble instead of flickering
    /// (2026-12-13 Exia: the bubble must stay a short delay, but show within 600 ms of the message reaching the client).
    /// </summary>
    private static readonly TimeSpan CueDelay = TimeSpan.FromMilliseconds(120);

    public static readonly DependencyProperty ListProperty = DependencyProperty.Register(
        nameof(List), typeof(ListBox), typeof(ChatNavigator), new PropertyMetadata(null, (element, args) => ((ChatNavigator)element).OnListChanged(args)));

    public static readonly DependencyProperty GroupProperty = DependencyProperty.Register(
        nameof(Group), typeof(GroupViewModel), typeof(ChatNavigator), new PropertyMetadata(null, (element, args) => ((ChatNavigator)element).OnGroupChanged(args)));

    private readonly Dictionary<Guid, FrameworkElement> cues = [];
    private readonly Dictionary<Guid, (Guid Reply, DateTime Since)> visibleSince = [];
    /// <summary>The cue instance each bubble currently shows; a newer reply on the same root replaces it.</summary>
    private readonly Dictionary<Guid, FriendReplyCue> cueInstances = [];
    /// <summary>Clears or sets a bubble's failure feedback (null = none).</summary>
    private readonly Dictionary<Guid, Action<string?>> cueFeedback = [];
    private ScrollViewer? scroll;
    private INotifyCollectionChanged? items;
    private DispatcherOperation? pending;
    private DispatcherTimer? cueTimer;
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
        Unloaded += (_, _) =>
        {
            DetachMarkerGroup();
            cueTimer?.Stop();
        };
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

    private void OnGroupChanged(DependencyPropertyChangedEventArgs args)
    {
        if (args.OldValue is GroupViewModel old) old.ReplyCues.CollectionChanged -= OnCuesChanged;
        if (args.NewValue is GroupViewModel group) group.ReplyCues.CollectionChanged += OnCuesChanged;
        DetachMarkerGroup();
        if (IsLoaded) AttachMarkerGroup();
        // The bubbles on screen belong to the conversation that is going away: drop them now, because the next refresh
        // cannot run while the incoming list is still preparing and would leave them floating over the new conversation.
        foreach (var element in cues.Values) Cues.Children.Remove(element);
        cues.Clear();
        visibleSince.Clear();
        cueInstances.Clear();
        cueFeedback.Clear();
        markersDirty = true;
        Schedule();
    }

    private void OnCuesChanged(object? sender, NotifyCollectionChangedEventArgs args) => ScheduleCues();

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        markerRetriesPaused = false;
        markersDirty = true;
        Schedule();
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs args) => Schedule();

    private void Schedule()
    {
        if (pending is { Status: DispatcherOperationStatus.Pending }) return;
        pending = Dispatcher.BeginInvoke(DispatcherPriority.Background, Refresh);
    }

    /// <summary>
    /// A new reply cue is shown on its own short timer at a priority that running animations cannot starve.
    /// The marker pass stays coalesced at Background priority; it was the reason a cue could appear seconds after
    /// the message had already reached the client (measured 0.7–11 s under a rendering load, 2026-12-13).
    /// </summary>
    private void ScheduleCues()
    {
        if (cueTimer is null)
        {
            cueTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = CueDelay };
            cueTimer.Tick += (_, _) =>
            {
                cueTimer.Stop();
                RefreshCues();
            };
        }
        if (!cueTimer.IsEnabled) cueTimer.Start();
    }

    private void RefreshCues()
    {
        if (!IsVisible || List is not { } list || scroll is null) return;
        var count = list.Items.Count;
        var (first, last) = VisibleRange(list);
        UpdateCues(list, count, first, last);
    }

    private double TrackTop => TrackInset;
    private double TrackHeight => Math.Max(1, ActualHeight - TrackInset * 2);

    private double YOf(int index, int count) => TrackTop + (count <= 1 ? 0 : index / (double)(count - 1)) * TrackHeight;

    private void Refresh()
    {
        if (!IsVisible || List is not { } list || scroll is null) return;
        var count = list.Items.Count;
        var (first, last) = VisibleRange(list);
        if (markersDirty) RebuildMarkers(list, count);
        RefreshMarkerData();
        HighlightMarkers(first, last);
        UpdateCues(list, count, first, last);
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

    private void UpdateCues(ListBox list, int count, int first, int last)
    {
        var group = Group;
        var live = group?.ReplyCues.ToArray() ?? [];
        foreach (var gone in cues.Keys.Where(id => live.All(cue => cue.RootId != id)).ToArray())
        {
            Cues.Children.Remove(cues[gone]);
            cues.Remove(gone);
            visibleSince.Remove(gone);
            cueInstances.Remove(gone);
            cueFeedback.Remove(gone);
        }
        int above = 0, below = 0;
        foreach (var cue in live.Reverse())
        {
            var index = IndexOfRoot(list, cue.RootId);
            if (cue.ReplyMessageId is { } replyId && ReplyIsVisible(list, group!, cue))
            {
                var now = DateTime.UtcNow;
                if (!visibleSince.TryGetValue(cue.RootId, out var seen) || seen.Reply != replyId)
                    visibleSince[cue.RootId] = seen = (replyId, now);
                if (now - seen.Since >= SeenAfter) { group!.DismissReplyCue(cue.RootId); continue; }
                Dispatcher.BeginInvoke(DispatcherPriority.Background, async () => { await Task.Delay(SeenAfter); Schedule(); });
            }
            else visibleSince.Remove(cue.RootId);
            if (!cues.TryGetValue(cue.RootId, out var element))
            {
                element = CreateCue(cue, list);
                cues[cue.RootId] = element;
                cueInstances[cue.RootId] = cue;
                Cues.Children.Add(element);
            }
            else if (!ReferenceEquals(cueInstances.GetValueOrDefault(cue.RootId), cue))
            {
                // A newer reply on the same root took this bubble over: nothing of the previous reply may stay on it
                // (2026-12-13 复现：点旧提醒后新回复到达、旧导航失败，新提醒的徽标和 UIA 状态显示了旧回复的错误).
                cueInstances[cue.RootId] = cue;
                if (cueFeedback.TryGetValue(cue.RootId, out var clear)) clear(null);
                AutomationProperties.SetName(element, cue.AccessibleName);
                element.ToolTip = Loc.F("Chat.0573", cue.Friend.Name);
            }
            double x, y;
            var arrow = (Path)((Grid)element).Children[0];
            var pitch = BigCueSize + 10;
            if (index < 0 || first >= 0 && index < first)
            {
                // Above the viewport: centred near the top, several side by side.
                x = ActualWidth / 2 - BigCueSize / 2 + Spread(above++) * pitch;
                y = 10;
                arrow.Visibility = Visibility.Visible;
                arrow.RenderTransform = new RotateTransform(180, 6, 3);
                arrow.VerticalAlignment = VerticalAlignment.Top;
            }
            else if (first >= 0 && index > last)
            {
                // Below: centred above the “N 条新消息” capsule so the two never overlap.
                x = ActualWidth / 2 - BigCueSize / 2 + Spread(below++) * pitch;
                y = ActualHeight - CapsuleClearance - (BigCueSize + 6);
                arrow.Visibility = Visibility.Visible;
                arrow.RenderTransform = null;
                arrow.VerticalAlignment = VerticalAlignment.Bottom;
            }
            else
            {
                // A visible root is not proof its exact reply has been read.
                x = ActualWidth - RailWidth - BigCueSize;
                y = PositionOfRoot(list, index) ?? YOf(index, count) - BigCueSize / 2;
                arrow.Visibility = Visibility.Collapsed;
            }
            Canvas.SetLeft(element, Math.Clamp(x, 0, Math.Max(0, ActualWidth - BigCueSize)));
            Canvas.SetTop(element, Math.Clamp(y, -4, Math.Max(0, ActualHeight - BigCueSize)));
        }
    }

    /// <summary>The clicked cue still owns its bubble only while the group holds that very instance for its root.</summary>
    private bool IsStillCurrent(GroupViewModel group, FriendReplyCue clicked) =>
        ReferenceEquals(Group, group)
        && ReferenceEquals(group.ReplyCues.FirstOrDefault(cue => cue.RootId == clicked.RootId), clicked);

    /// <summary>0, +1, −1, +2, −2 … so several pinned cues fan out from the centre.</summary>
    private static int Spread(int slot) => slot == 0 ? 0 : slot % 2 == 1 ? (slot + 1) / 2 : -(slot / 2);

    private double? PositionOfRoot(ListBox list, int index)
    {
        if (list.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement container) return null;
        try
        {
            var top = container.TranslatePoint(new Point(0, 0), this).Y;
            return top + Math.Min(container.ActualHeight, 48) / 2 - BigCueSize / 2;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static int IndexOfRoot(ListBox list, Guid rootId)
    {
        for (var index = list.Items.Count - 1; index >= 0; index--)
        {
            if (list.Items[index] switch
            {
                MessageItemViewModel message => !message.IsReply && message.MessageId == rootId,
                FriendActivityBubbleViewModel bubble => bubble.ContainsMessage(rootId),
                InteractionCardViewModel card => card.MessageId == rootId,
                DecisionCardViewModel card => card.MessageId == rootId,
                ApprovalRunViewModel run => run.Cards.Any(card => card.MessageId == rootId),
                _ => false
            }) return index;
        }
        return -1;
    }

    private bool ReplyIsVisible(ListBox list, GroupViewModel group, FriendReplyCue cue)
    {
        if (scroll is null || group.FindInlineThread(cue.RootId) is not { } thread || thread.Root.IsThreadFolded) return false;
        var reply = thread.Replies.OfType<MessageItemViewModel>().FirstOrDefault(message => message.MessageId == cue.ReplyMessageId);
        if (reply is null) return false;
        object? displayItem = list.Items.Contains(reply)
            ? reply
            : cue.ReplyMessageId is { } rid ? group.ChatStream.ResolveDisplayItem(rid) : null;
        if (displayItem is null || list.ItemContainerGenerator.ContainerFromItem(displayItem) is not FrameworkElement { IsVisible: true } target) return false;
        var top = target.TranslatePoint(default, scroll).Y;
        return top >= 56 && top + Math.Min(32, target.ActualHeight) <= scroll.ViewportHeight;
    }

    private FrameworkElement CreateCue(FriendReplyCue cue, ListBox list)
    {
        var root = new Grid { Width = BigCueSize, Height = BigCueSize + 6, Cursor = Cursors.Hand, Background = Brushes.Transparent, RenderTransformOrigin = new Point(0.5, 0.5) };
        AutomationProperties.SetName(root, cue.AccessibleName);
        root.ToolTip = Loc.F("Chat.0573", cue.Friend.Name);
        ToolTipService.SetPlacement(root, PlacementMode.Left);
        // Pointer toward the reply when it is off screen (above: flipped on top; below: at the bottom).
        var arrow = new Path { Data = Geometry.Parse("M0,0 L12,0 L6,6 Z"), Width = 12, Height = 6, HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Collapsed };
        arrow.SetResourceReference(Shape.FillProperty, "Brush.AccentStrong");
        root.Children.Add(arrow);
        var bubble = new Grid { Width = BigCueSize, Height = BigCueSize, VerticalAlignment = VerticalAlignment.Center, RenderTransformOrigin = new Point(0.5, 0.5) };
        var halo = new Ellipse { Margin = new Thickness(-5), Opacity = 0.35 };
        halo.SetResourceReference(Shape.FillProperty, "Brush.AccentSoft");
        var ring = new Ellipse { StrokeThickness = 2.5 };
        bubble.SetResourceReference(EffectProperty, "Effect.Raised");
        ring.SetResourceReference(Shape.StrokeProperty, "Brush.AccentStrong");
        ring.SetResourceReference(Shape.FillProperty, "Brush.Surface.Card");
        var avatar = new Avatar { Size = BigCueSize - 8, Initial = cue.Friend.Initial, StartColor = cue.Friend.StartColor, EndColor = cue.Friend.EndColor, ImageSource = cue.Friend.AvatarImage, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        bubble.Children.Add(halo);
        bubble.Children.Add(ring);
        bubble.Children.Add(avatar);
        // Shown when a click could not reach the reply: the cue stays for a retry, and says why it did not go away.
        var badge = new Border
        {
            Width = 16, Height = 16, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, -2, -2, 0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = "!", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
        badge.SetResourceReference(Border.BackgroundProperty, "Brush.Warning");
        bubble.Children.Add(badge);
        root.Children.Add(bubble);
        void ShowFailure(string? message)
        {
            badge.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
            root.ToolTip = message ?? Loc.F("Chat.0573", cue.Friend.Name);
            AutomationProperties.SetItemStatus(root, message ?? "");
        }
        cueFeedback[cue.RootId] = ShowFailure;
        root.MouseLeftButtonUp += async (_, args) =>
        {
            // The bubble reacts to the left button only; a right-click release must not jump anywhere.
            if (args.ChangedButton != MouseButton.Left) return;
            args.Handled = true;
            // A cue is keyed by root; a newer reply replaces its target even if its visual is reused.
            var group = Group;
            var latest = group?.ReplyCues.FirstOrDefault(item => item.RootId == cue.RootId);
            if (group is null || latest is null) return;
            StopGlide();
            ShowFailure(null);
            var view = FindAncestor<ChatView>(this);
            if (view is null)
            {
                ShowFailure(Loc.T("Chat.0001"));
                return;
            }
            try
            {
                await view.NavigateReplyCueAsync(latest.ReplyMessageId ?? latest.RootId);
                // Only the bubble that was clicked goes away, and only in the conversation that owns it: a newer reply
                // on the same root keeps its own cue, and a conversation switched to meanwhile is never touched.
                group.DismissReplyCue(latest);
            }
            catch (OperationCanceledException)
            {
                if (IsStillCurrent(group, latest)) ShowFailure(Loc.T("Chat.0001"));
            }
            catch (Exception exception)
            {
                // A failed jump leaves the cue available for a retry, and says so instead of looking like a dead click —
                // but only while the clicked cue is still the one this bubble shows.
                if (IsStillCurrent(group, latest)) ShowFailure(string.IsNullOrWhiteSpace(exception.Message) ? Loc.T("Chat.0001") : exception.Message);
            }
        };
        if (!Motion.IsReduced) Animate(bubble, halo);
        return root;
    }

    /// <summary>Breathing scale with a short side-to-side wiggle every couple of seconds (“变大变小左右摇动”).</summary>
    private static void Animate(FrameworkElement bubble, UIElement halo)
    {
        var scale = new ScaleTransform(1, 1);
        var rotate = new RotateTransform(0);
        bubble.RenderTransform = new TransformGroup { Children = { scale, rotate } };
        var pulse = new DoubleAnimation(1, 1.14, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);
        var wiggle = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(2400), RepeatBehavior = RepeatBehavior.Forever };
        foreach (var (ms, angle) in new[] { (0, 0d), (90, -12d), (180, 10d), (270, -6d), (360, 3d), (450, 0d), (2400, 0d) })
            wiggle.KeyFrames.Add(new EasingDoubleKeyFrame(angle, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms))));
        rotate.BeginAnimation(RotateTransform.AngleProperty, wiggle);
        var glow = new DoubleAnimation(0.2, 0.55, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
        halo.BeginAnimation(OpacityProperty, glow);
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
