using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Chat;

/// <summary>Content of a pill's in-place flyout; the hosting popup (ChatView) owns opening, closing and focus return.</summary>
public partial class ActivityFlyoutView : UserControl
{
    private static double savedWidth = 400;
    private static double savedHeight = double.NaN;
    private readonly ShellLayoutStore? store = ShellLayoutStore.Shared;
    private ActivityFlyoutViewModel? subscribed;
    private HashSet<string>? seenIds;
    private string? seenScope;
    private string? anchorId;
    private int anchorIndex;
    private double anchorViewportY;
    private bool followBottom = true;
    private bool restoringAnchor;
    private bool keepAnchorOnce;
    private bool programmaticScroll;
    private int newCount;
    private int handledLocateVersion;
    private bool dragging;
    private Point dragOrigin;
    private ResizeDrag? resizeDrag;
    private Rect resizeBounds;
    private Point pinnedPopupOrigin;
    private DispatcherOperation? resizeFrame;

    public ActivityFlyoutView()
    {
        InitializeComponent();
        if (store?.ActivityFlyoutSize is { } persisted)
        {
            savedWidth = persisted.Width;
            savedHeight = persisted.Height;
        }
        FlyoutRoot.Width = Math.Max(320, savedWidth);
        if (savedHeight > 0) FlyoutRoot.Height = savedHeight;
        FitActivityList();
        FlyoutHeader.PreviewMouseLeftButtonDown += OnHeaderMouseDown;
        FlyoutHeader.PreviewMouseMove += OnHeaderMouseMove;
        FlyoutHeader.PreviewMouseLeftButtonUp += OnHeaderMouseUp;
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) =>
        {
            SyncFlyoutFonts();
            FontAppearance.Applied += OnFontsApplied;
            EnsureBaseline();
        };
        Unloaded += (_, _) =>
        {
            FontAppearance.Applied -= OnFontsApplied;
            resizeFrame?.Abort();
            resizeFrame = null;
            resizeDrag = null;
            dragging = false;
        };
        SyncFlyoutFonts();
    }

    private void OnFontsApplied(object? sender, EventArgs args) => SyncFlyoutFonts();

    private void SyncFlyoutFonts()
    {
        var baseSize = Application.Current?.TryFindResource("Size.Menu") is double size ? size : 13.0;
        Resources["WorkTimeline.Font.Small"] = baseSize;
        Resources["WorkTimeline.Font.Caption"] = baseSize + 1.0;
        Resources["WorkTimeline.Font.Code"] = baseSize + 1.5;
        Resources["WorkTimeline.Font.Body"] = baseSize + 2.0;
        Resources["WorkTimeline.Font.Title"] = baseSize + 2.5;
        Resources["FlyoutStep.MaxHeight"] = Math.Max(46.0, Math.Round((baseSize + 2.5) * 3.0));
    }

    internal ActivityFlyoutView(ActivityFlyoutViewModel snapshot, double availableWidth) : this()
    {
        // A nested flyout must not resize the live panel or open a live member menu.
        FlyoutRoot.Width = Math.Clamp(availableWidth - 28, 320, 400);
        FlyoutRoot.Height = double.NaN;
        if (snapshot.Records.Count > 0) FlyoutRoot.MinHeight = 0;
        FitActivityList();
        FlyoutHeader.PreviewMouseLeftButtonDown -= OnHeaderMouseDown;
        FlyoutIdentity.ContextMenu = null;
        ResizeEdges.Visibility = Visibility.Collapsed;
        // Saved commands have turn attribution only. Keep the plan nodes, without step drill-down.
        PlanSteps.ItemTemplate = (DataTemplate)FindResource("FlyoutStepContent");
        DataContext = snapshot;
    }

    /// <summary>The header's pop-out button: open this friend's details window.</summary>
    public event Action? PopOutRequested;

    /// <summary>Close button or Esc.</summary>
    public event Action? CloseRequested;

    private ActivityFlyoutViewModel? Model => DataContext as ActivityFlyoutViewModel;

    private void OnHeaderMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu menu) return;
        if (Model is { } model)
        {
            Members.MemberMenu.Build(menu, model.Group, model.Member, model.Group.OpenMemberCommand);
            return;
        }
        menu.Items.Clear();
        menu.IsOpen = false;
    }

    /// <summary>Focus the first useful control (or the located item when opened from current activity).</summary>
    public void FocusFirst()
    {
        if (Model is { IsActivityMode: true, LocatedItem: { } located } && TryFocusLocatedItem(located))
            return;
        (FlyoutBack.IsVisible ? FlyoutBack : FlyoutPopOut.IsVisible ? FlyoutPopOut : FlyoutClose).Focus();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (subscribed is not null) subscribed.PropertyChanged -= OnModelPropertyChanged;
        subscribed = args.NewValue as ActivityFlyoutViewModel;
        if (subscribed is not null) subscribed.PropertyChanged += OnModelPropertyChanged;
        seenIds = null;
        seenScope = null;
        handledLocateVersion = 0;
        EnsureBaseline();
        anchorId = null;
        followBottom = true;
        newCount = 0;
        NewActivityButton.Visibility = Visibility.Collapsed;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            BringCurrentIntoView();
            if (Model is { IsActivityMode: true, LocatedItem: { } located })
            {
                handledLocateVersion = Model.LocateVersion;
                LocateItemInView(located);
            }
            else if (Model is { IsActivityMode: true })
            {
                ScrollActivityToEnd();
            }
        });
    }

    private void EnsureBaseline()
    {
        if (seenIds is not null || subscribed is not { IsActivityMode: true, Entry: { } entry }) return;
        seenScope = ScopeOf(subscribed, entry);
        seenIds = entry.Items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not ("" or nameof(ActivityFlyoutViewModel.Entry))) return;
        if (Model is not { IsActivityMode: true, Entry: { } entry }) return;
        var scope = ScopeOf(Model, entry);
        if (Model.LocatedItem is { } locate && Model.LocateVersion != handledLocateVersion)
        {
            handledLocateVersion = Model.LocateVersion;
            seenScope = scope;
            seenIds = entry.Items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            anchorId = null;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => LocateItemInView(locate));
            return;
        }
        if (seenIds is null || seenScope != scope)
        {
            // Establish the baseline as soon as the scope is known. A later ordinary status refresh
            // must not be mistaken for "first load" and navigate the reader to the bottom.
            seenScope = scope;
            seenIds = entry.Items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            anchorId = null;
            if (followBottom && Model.LocateTarget is null) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ScrollActivityToEnd);
            return;
        }

        var added = entry.Items.Where(item => !seenIds.Contains(item.Id)).ToList();
        if (added.Count == 0)
        {
            if (!followBottom) ScheduleRestoreAnchor();
            return;
        }

        foreach (var item in added) seenIds.Add(item.Id);
        // At the very bottom the list follows new activities (2026-11-08 user: “如果滚动到最下面，自动跟随”); a reader scrolled
        // up is never moved (“如果有新活动的话，会造成滚动，很影响阅读”) and gets the floating hint for what it cannot see.
        if (followBottom)
        {
            newCount = 0;
            NewActivityButton.Visibility = Visibility.Collapsed;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, FollowToEnd);
            return;
        }

        ScheduleRestoreAnchor();
        // Only activities the reader cannot see are announced (2026-11-08 user: “我已经在下面了能看到新消息的时候，不用显示新消息”):
        // after layout, a new row whose top shows inside the viewport counts as seen.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => AnnounceUnseen(added));
    }

    private ScrollViewer? ActivityScroll =>
        ActivityItems.Template?.FindName("PART_ActivityScroll", ActivityItems) as ScrollViewer ?? FindDescendant<ScrollViewer>(ActivityItems);

    private void AnnounceUnseen(IReadOnlyList<WorkItemViewModel> added)
    {
        if (ActivityScroll is not { } scroll) return;
        ActivityItems.UpdateLayout();
        var unseen = added.Count(item => ContainerFor(item) is not { } row || !row.IsVisible
            || row.TransformToAncestor(scroll).Transform(new Point(0, 0)).Y >= scroll.ViewportHeight - 4);
        if (unseen == 0) return;
        newCount += unseen;
        NewActivityButton.Content = Loc.F("Chat.0516", newCount);
        NewActivityButton.Visibility = Visibility.Visible;
    }

    private void OnActivityScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (args.ExtentHeightChange == 0 && args.VerticalChange == 0 && args.ViewportHeightChange == 0) return;
        if ((sender as ScrollViewer ?? ActivityScroll) is not { } scroll) return;
        // Our own restoring scroll: the anchor already describes the reader's position.
        if (programmaticScroll) { programmaticScroll = false; return; }
        // Rows above changed size while a restore is queued: let the restore put the reader back first.
        if (restoringAnchor && args.VerticalChange == 0) return;
        // Following the bottom: rows growing at the end (a running activity, a new one) keep the newest in view.
        if (followBottom && args.VerticalChange == 0 && args.ExtentHeightChange > 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, FollowToEnd);
            return;
        }

        // The reader scrolled (wheel, keys, thumb): that wins over a queued restore, which would pull the list back.
        restoringAnchor = false;
        var atBottom = scroll.ScrollableHeight <= 0
            || scroll.VerticalOffset + scroll.ViewportHeight >= scroll.ExtentHeight - 2;
        followBottom = atBottom;
        if (atBottom)
        {
            newCount = 0;
            NewActivityButton.Visibility = Visibility.Collapsed;
            anchorId = null;
        }
        else
        {
            CaptureAnchor();
        }
    }

    /// <summary>Lists the activities the first screen left out, keeping the rows the reader is looking at where they are.</summary>
    private void OnShowAllActivityClick(object sender, RoutedEventArgs args)
    {
        if (Model is not { HasHiddenItems: true } model) return;
        CaptureAnchor();
        model.ShowAllItems();
        keepAnchorOnce = true;
        if (restoringAnchor) return; // the model change already queued one
        restoringAnchor = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RestoreAnchor);
    }

    private void OnNewActivityClick(object sender, RoutedEventArgs args)
    {
        followBottom = true;
        newCount = 0;
        NewActivityButton.Visibility = Visibility.Collapsed;
        ScrollActivityToEnd();
        ActivityScroll?.Focus();
    }

    /// <summary>Auto-follow step: only while still following, flagged so it is not mistaken for the reader scrolling.</summary>
    private void FollowToEnd()
    {
        if (!followBottom || ActivityScroll is not { } scroll) return;
        scroll.UpdateLayout();
        if (scroll.ScrollableHeight - scroll.VerticalOffset <= 0.5) return;
        programmaticScroll = true;
        scroll.ScrollToEnd();
    }

    private void ScrollActivityToEnd()
    {
        if (ActivityScroll is not { } scroll) return;
        scroll.UpdateLayout();
        scroll.ScrollToEnd();
    }

    private static string ScopeOf(ActivityFlyoutViewModel model, WorkPlanEntryViewModel entry) =>
        $"{model.AgentId:N}/{entry.SessionKey}/{entry.Id}";

    private void ScheduleRestoreAnchor()
    {
        restoringAnchor = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RestoreAnchor);
    }

    private FrameworkElement? ContainerFor(WorkItemViewModel item)
    {
        var slot = ActivityItems.Items.OfType<StableSlot>()
            .FirstOrDefault(candidate => candidate.Item is WorkItemViewModel work && work.Id == item.Id);
        return slot is null ? null : ActivityItems.ItemContainerGenerator.ContainerFromItem(slot) as FrameworkElement;
    }

    private void LocateItemInView(WorkItemViewModel target)
    {
        if (Model is not { IsActivityMode: true } model) return;
        var index = -1;
        for (var i = 0; i < ActivityItems.Items.Count; i++)
        {
            if (ActivityItems.Items[i] is StableSlot { Item: WorkItemViewModel work } && work.Id == target.Id)
            {
                index = i;
                break;
            }
        }
        if (index < 0) return;

        ActivityItems.UpdateLayout();
        if (ContainerFor(target) is null && FindDescendant<VirtualizingStackPanel>(ActivityItems) is { } panel)
        {
            panel.BringIndexIntoViewPublic(index);
            ActivityItems.UpdateLayout();
        }

        if (ContainerFor(target) is not { } container) return;
        programmaticScroll = true;
        container.BringIntoView();
        ActivityItems.UpdateLayout();
        programmaticScroll = false;

        if (ActivityScroll is { } scroll)
        {
            var atBottom = scroll.ScrollableHeight <= 0
                || scroll.VerticalOffset + scroll.ViewportHeight >= scroll.ExtentHeight - 2;
            followBottom = atBottom;
            if (!atBottom) CaptureAnchor();
        }

        TryFocusLocatedItem(target);
    }

    private bool TryFocusLocatedItem(WorkItemViewModel target)
    {
        if (ContainerFor(target) is not { } container) return false;
        if (FindDescendant<ToggleButton>(container) is { IsVisible: true, IsEnabled: true } toggle)
            return toggle.Focus();
        return false;
    }

    /// <summary>Remember the first visible stable activity and its viewport offset before a refresh.</summary>
    private void CaptureAnchor()
    {
        if (Model is not { } model || ActivityScroll is not { ViewportHeight: > 0 } scroll) return;
        var items = model.DisplayItems;
        (string Id, int Index, double Top)? partial = null;
        for (var index = 0; index < items.Count; index++)
        {
            if (ActivityItems.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement container) continue;
            var top = container.TransformToAncestor(scroll).Transform(new Point(0, 0)).Y;
            var bottom = top + container.ActualHeight;
            if (bottom <= 0 || top >= scroll.ViewportHeight) continue;
            // Prefer the first fully visible row. A partially visible growing row above the reader
            // is a poor anchor: its top can stay while its new height pushes everything below it.
            if (top >= 0 && bottom <= scroll.ViewportHeight)
            {
                anchorId = items[index].Id;
                anchorIndex = index;
                anchorViewportY = top;
                return;
            }

            partial ??= (items[index].Id, index, top);
        }

        // Reading inside a row taller than the viewport (an unfolded thought) leaves no fully visible row. Anchor on the
        // row being read instead of keeping the previous anchor: a stale one pulled the wheel back to the last position
        // and flashed on every refresh (2026-11-08 user: “查看展开的思考内容时，鼠标滚轮滚动时会往上次所在的位置滚回去”).
        if (partial is { } reading)
        {
            anchorId = reading.Id;
            anchorIndex = reading.Index;
            anchorViewportY = reading.Top;
        }
        else
        {
            anchorId = null;
        }
    }

    /// <summary>Keep the same visible activity at the same viewport coordinate when rows above change.</summary>
    private void RestoreAnchor()
    {
        if (!restoringAnchor) { keepAnchorOnce = false; return; } // cancelled by the reader's own scroll
        // keepAnchorOnce: the reader asked for the folded activities; the rows above appear and the view must not jump,
        // even when it was following the bottom.
        if ((followBottom && !keepAnchorOnce) || anchorId is null || Model is not { } model || ActivityScroll is not { } scroll)
        {
            restoringAnchor = false;
            keepAnchorOnce = false;
            return;
        }

        keepAnchorOnce = false;
        var items = model.DisplayItems;
        var item = items.FirstOrDefault(candidate => candidate.Id == anchorId)
            ?? items.ElementAtOrDefault(anchorIndex);
        if (item is null) { anchorId = null; restoringAnchor = false; return; }
        ActivityItems.UpdateLayout();
        if (ContainerFor(item) is not { } container) { restoringAnchor = false; return; }
        var top = container.TransformToAncestor(scroll).Transform(new Point(0, 0)).Y;
        var delta = top - anchorViewportY;
        restoringAnchor = false;
        var target = Math.Clamp(scroll.VerticalOffset + delta, 0, scroll.ScrollableHeight);
        // Only flag a scroll that will really happen (and so raise ScrollChanged); a stuck flag would swallow the next wheel.
        if (Math.Abs(target - scroll.VerticalOffset) > 0.5)
        {
            programmaticScroll = true;
            scroll.ScrollToVerticalOffset(target);
        }
    }

    private void OnStepClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: WorkPlanEntryViewModel entry }) Model?.ShowStep(entry);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { ScrollActivityToEnd(); FocusFirst(); });
    }

    private void OnBackClick(object sender, RoutedEventArgs args)
    {
        Model?.ShowPlan();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { BringCurrentIntoView(); FocusFirst(); });
    }

    private void OnPopOutClick(object sender, RoutedEventArgs args) => PopOutRequested?.Invoke();

    private void OnCloseClick(object sender, RoutedEventArgs args) => CloseRequested?.Invoke();

    private void OnKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        CloseRequested?.Invoke();
        args.Handled = true;
    }

    /// <summary>The task list opens on the step in progress.</summary>
    private void BringCurrentIntoView()
    {
        if (Model is not { IsPlanMode: true, Plan.Current: { } current }) return;
        PlanSteps.UpdateLayout();
        if (PlanSteps.ItemContainerGenerator.ContainerFromItem(current) is FrameworkElement row) row.BringIntoView();
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton != MouseButton.Left || FindAncestor<Button>(args.OriginalSource as DependencyObject) is not null
            || FindAncestor<Thumb>(args.OriginalSource as DependencyObject) is not null) return;
        dragging = true;
        dragOrigin = ScreenPoint(args);
        FlyoutHeader.CaptureMouse();
        args.Handled = true;
    }

    /// <summary>
    /// Moves like a window: the flyout follows the pointer's screen position. The old version measured the pointer against
    /// the flyout itself, which moves with every step, so it lagged and jumped (2026-11-08 user: “拖拽太反人类了，普通的窗口拖拽就行了”).
    /// </summary>
    private void OnHeaderMouseMove(object sender, MouseEventArgs args)
    {
        if (!dragging || args.LeftButton != MouseButtonState.Pressed || Parent is not Popup popup) return;
        var point = ScreenPoint(args);
        var delta = point - dragOrigin;
        if (Math.Abs(delta.X) < 0.5 && Math.Abs(delta.Y) < 0.5) return;
        popup.HorizontalOffset += delta.X;
        popup.VerticalOffset += delta.Y;
        dragOrigin = point;
    }

    /// <summary>The pointer on the screen, in device-independent units like the popup's offsets.</summary>
    private Point ScreenPoint(MouseEventArgs args)
    {
        var device = PointToScreen(args.GetPosition(this));
        return PresentationSource.FromVisual(this)?.CompositionTarget is { } target ? target.TransformFromDevice.Transform(device) : device;
    }

    private void OnHeaderMouseUp(object sender, MouseButtonEventArgs args)
    {
        if (!dragging) return;
        dragging = false;
        FlyoutHeader.ReleaseMouseCapture();
    }

    private void OnResizeStarted(object sender, DragStartedEventArgs args)
    {
        if (sender is Thumb { Tag: string edge })
            BeginResize(edge, PointToScreen(Mouse.GetPosition(this)));
    }

    private void OnResizeDrag(object sender, DragDeltaEventArgs args)
    {
        if (resizeDrag is not null)
            ResizeTo(PointToScreen(Mouse.GetPosition(this)));
    }

    internal void BeginResize(string edge, Point pointer)
    {
        if (Parent is not Popup { PlacementTarget: FrameworkElement anchor } popup
            || PresentationSource.FromVisual(this) is not HwndSource source)
        {
            return;
        }

        var bounds = new Rect(PointToScreen(new Point()), PointToScreen(new Point(ActualWidth, ActualHeight)));
        var dpi = VisualTreeHelper.GetDpi(this);
        var padding = new Size(Math.Max(0, ActualWidth - FlyoutRoot.ActualWidth), Math.Max(0, ActualHeight - FlyoutRoot.ActualHeight));
        var minimum = new Size(
            Math.Min(bounds.Width, Math.Ceiling((FlyoutRoot.MinWidth + padding.Width) * dpi.DpiScaleX)),
            Math.Min(bounds.Height, Math.Ceiling((FlyoutRoot.MinHeight + padding.Height) * dpi.DpiScaleY)));
        var monitor = WindowMonitor.FromHandle(source.Handle);
        var fallback = SystemParameters.WorkArea;
        var workArea = monitor?.WorkArea ?? new Rect(fallback.X * dpi.DpiScaleX, fallback.Y * dpi.DpiScaleY,
            fallback.Width * dpi.DpiScaleX, fallback.Height * dpi.DpiScaleY);
        workArea.Union(bounds);
        // WPF also limits popups to 75% of the monitor area. Apply that limit to the moving edges here.
        var maximumArea = monitor is { Screen: var screen }
            ? Math.Max(bounds.Width * bounds.Height, Math.Floor(screen.Width * screen.Height * 0.75))
            : double.PositiveInfinity;
        var horizontal = edge.EndsWith("Left", StringComparison.Ordinal) ? -1
            : edge.EndsWith("Right", StringComparison.Ordinal) ? 1 : 0;
        var vertical = edge.StartsWith("Top", StringComparison.Ordinal) ? -1
            : edge.StartsWith("Bottom", StringComparison.Ordinal) ? 1 : 0;
        resizeDrag = new ResizeDrag(bounds, pointer, workArea, minimum, padding, dpi, maximumArea, horizontal, vertical);
        resizeBounds = bounds;
        pinnedPopupOrigin = bounds.TopLeft;

        // One placement candidate in screen pixels. WPF calls it after measuring the new size,
        // so an edge drag never asks the anchored placement algorithm to pick a different side.
        var dragOffset = new Vector(popup.HorizontalOffset, popup.VerticalOffset);
        popup.CustomPopupPlacementCallback = (_, _, _) =>
        {
            var targetPoint = popup.PlacementRectangle.IsEmpty ? new Point() : popup.PlacementRectangle.Location;
            var reference = anchor.PointToScreen(targetPoint + dragOffset);
            var offset = pinnedPopupOrigin - reference;
            return [new CustomPopupPlacement(new Point(offset.X, offset.Y), PopupPrimaryAxis.None)];
        };
        popup.Placement = PlacementMode.Custom;
        popup.PlacementRectangle = new Rect(anchor.PointFromScreen(bounds.TopLeft) - dragOffset, new Size());
    }

    internal void ResizeTo(Point pointer)
    {
        if (resizeDrag is not { } drag) return;
        var bounds = drag.BoundsAt(pointer);
        if (bounds == resizeBounds) return;

        resizeBounds = bounds;
        resizeFrame ??= Dispatcher.BeginInvoke(DispatcherPriority.Render, ApplyResize);
    }

    private void ApplyResize()
    {
        resizeFrame = null;
        if (resizeDrag is not { } drag) return;

        pinnedPopupOrigin = resizeBounds.TopLeft;
        FlyoutRoot.Width = resizeBounds.Width / drag.Dpi.DpiScaleX - drag.Padding.Width;
        FlyoutRoot.Height = resizeBounds.Height / drag.Dpi.DpiScaleY - drag.Padding.Height;
        FitActivityList();
    }

    /// <summary>
    /// With a chosen height the activity list fills the flyout; the fixed 380 px cap only applies to an auto-sized flyout.
    /// The cap left a tall empty band under the list (2026-11-08 user: “实际的活动窗口上下的高度边距好大，尽量贴近”).
    /// </summary>
    private void FitActivityList() =>
        ActivityItems.MaxHeight = double.IsNaN(FlyoutRoot.Height) ? 380 : double.PositiveInfinity;

    /// <summary>Remember the size once, when the drag ends, instead of writing on every mouse move.</summary>
    private void OnResizeCompleted(object sender, DragCompletedEventArgs args) => CompleteResize();

    internal void CompleteResize()
    {
        if (resizeDrag is not { } drag) return;
        if (resizeFrame is not null)
        {
            resizeFrame.Abort();
            ApplyResize();
        }
        resizeDrag = null;
        if (resizeBounds == drag.Bounds) return;

        savedWidth = FlyoutRoot.Width;
        savedHeight = FlyoutRoot.Height;
        if (store is not null) _ = store.SaveActivityFlyoutSizeAsync(savedWidth, savedHeight);
    }

    private sealed record ResizeDrag(Rect Bounds, Point Pointer, Rect WorkArea, Size Minimum, Size Padding, DpiScale Dpi,
        double MaximumArea, int Horizontal, int Vertical)
    {
        public Rect BoundsAt(Point pointer)
        {
            var delta = pointer - Pointer;
            var width = Bounds.Width;
            var height = Bounds.Height;
            if (Horizontal != 0)
            {
                var screenWidth = Horizontal < 0 ? Bounds.Right - WorkArea.Left : WorkArea.Right - Bounds.Left;
                var maxWidth = Math.Min(screenWidth, MaximumArea / (Vertical == 0 ? height : Minimum.Height));
                width = ClampExtent(width + delta.X * Horizontal, Minimum.Width, maxWidth);
            }
            if (Vertical != 0)
            {
                var screenHeight = Vertical < 0 ? Bounds.Bottom - WorkArea.Top : WorkArea.Bottom - Bounds.Top;
                height = ClampExtent(height + delta.Y * Vertical, Minimum.Height, Math.Min(screenHeight, MaximumArea / width));
            }

            return new Rect(Horizontal < 0 ? Bounds.Right - width : Bounds.Left,
                Vertical < 0 ? Bounds.Bottom - height : Bounds.Top, width, height);
        }

        private static double ClampExtent(double requested, double minimum, double maximum) =>
            Math.Clamp(Math.Round(requested), minimum, Math.Max(minimum, Math.Floor(maximum)));
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }
}
