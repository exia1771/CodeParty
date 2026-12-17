using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels.Background;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// Hosts in-place background command (<see cref="CommandActivityDetailView"/>) and subagent
/// (<see cref="SubagentActivityDetailView"/>) detail content inside a lightweight <see cref="Popup"/>
/// anchored directly to the clicked list item or badge.
/// Contains no close button; closes automatically on blur (keyboard focus leaving the popup, host window
/// deactivation, clicking outside), Esc, scope reset, or task removal.
/// </summary>
public sealed class BackgroundTaskDetailPopupHost : IDisposable
{
    private const double CardMargin = 12;
    private const double ScreenEdge = 8;
    private const double AnchorGap = 6;

    private static readonly List<BackgroundTaskDetailPopupHost> ActiveHosts = [];

    private readonly Popup popup;
    private readonly MouseButtonEventHandler hostPreviewMouseDownHandler;
    private readonly KeyboardFocusChangedEventHandler hostGotKeyboardFocusHandler;
    private Window? hostWindow;
    private BackgroundTasksViewModel? ownerModel;
    private BackgroundTaskItemViewModel? item;
    private FrameworkElement? anchor;
    private FrameworkElement? content;
    private SubagentActivityDetailView? subagentView;
    private CommandActivityDetailView? commandView;
    private BackgroundTaskKey? suppressedAnchorKey;
    private DateTime suppressedAtUtc;
    private bool sessionActive;
    private bool opening;
    private bool focusReady;
    private bool closingInternally;
    private bool disposed;

    public BackgroundTaskDetailPopupHost()
    {
        popup = new Popup
        {
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.None,
            Placement = PlacementMode.Custom,
            StaysOpen = false
        };
        popup.Closed += OnPopupClosed;
        hostPreviewMouseDownHandler = OnHostPreviewMouseDown;
        hostGotKeyboardFocusHandler = OnHostGotKeyboardFocus;
    }

    public event Action? Closed;

    public bool IsOpen => sessionActive && popup.IsOpen;

    public BackgroundTaskItemViewModel? Item => IsOpen ? item : null;

    public FrameworkElement? ContentElement => IsOpen ? content : null;

    public FrameworkElement? AnchorElement => IsOpen ? anchor : null;

    public SubagentActivityDetailView? SubagentContent => IsOpen ? subagentView : null;

    public CommandActivityDetailView? CommandContent => IsOpen ? commandView : null;

    internal Popup PopupElement => popup;

    internal static int OpenCount => ActiveHosts.Count(host => host.IsOpen);

    internal static BackgroundTaskDetailPopupHost? FindOpen(BackgroundTasksViewModel model, BackgroundTaskKey key) =>
        ActiveHosts.FirstOrDefault(host => host.IsOpen
            && ReferenceEquals(host.ownerModel, model)
            && host.item is { } current
            && current.Key == key);

    internal static void CloseFor(BackgroundTasksViewModel model)
    {
        foreach (var host in ActiveHosts.Where(h => ReferenceEquals(h.ownerModel, model)).ToArray())
            host.Close(restoreFocus: false);
    }

    public bool Open(
        Window? host,
        BackgroundTasksViewModel model,
        BackgroundTaskItemViewModel task,
        FrameworkElement anchorElement,
        Func<Guid, CancellationToken, Task>? jumpToMessage = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(anchorElement);
        if (disposed || (!task.IsSubagent && !task.IsCommand)) return false;

        // Clicking the same item that just dismissed the popup on MouseDown acts as a toggle close.
        if (ConsumeAnchorCloseSuppression(task.Key))
            return false;

        // Re-clicking the already-open item toggles it closed.
        if (sessionActive && popup.IsOpen
            && ReferenceEquals(ownerModel, model)
            && item is { } openItem && openItem.Key == task.Key
            && ReferenceEquals(anchor, anchorElement))
        {
            Close(restoreFocus: true);
            return false;
        }

        if (sessionActive) Close(restoreFocus: false);

        hostWindow = host ?? Window.GetWindow(anchorElement);
        ownerModel = model;
        item = task;
        anchor = anchorElement;

        var workArea = ResolveWorkArea(hostWindow, anchorElement);
        if (task.IsSubagent)
        {
            var view = new SubagentActivityDetailView();
            view.ApplyWorkAreaBounds(workArea.Width, workArea.Height);
            view.CloseRequested += OnContentCloseRequested;
            view.Attach(model, task, jumpToMessage);
            subagentView = view;
            content = view;
        }
        else
        {
            var view = new CommandActivityDetailView();
            view.ApplyWorkAreaBounds(workArea.Width, workArea.Height);
            view.CloseRequested += OnContentCloseRequested;
            view.Attach(model, task);
            commandView = view;
            content = view;
        }

        content.IsKeyboardFocusWithinChanged += OnContentKeyboardFocusWithinChanged;
        anchor.IsVisibleChanged += OnAnchorVisibilityChanged;
        model.ScopeReset += OnScopeReset;
        model.TaskRemoved += OnTaskRemoved;

        if (hostWindow is { } window)
        {
            window.Deactivated += OnHostDeactivated;
            window.Closed += OnHostClosed;
            window.AddHandler(UIElement.PreviewMouseDownEvent, hostPreviewMouseDownHandler, true);
            window.AddHandler(Keyboard.GotKeyboardFocusEvent, hostGotKeyboardFocusHandler, true);
        }

        popup.Child = content;
        popup.PlacementTarget = anchor;
        popup.Placement = PlacementMode.Custom;
        popup.CustomPopupPlacementCallback = PlacePopup;
        popup.HorizontalOffset = 0;
        popup.VerticalOffset = 0;
        popup.StaysOpen = false;

        sessionActive = true;
        focusReady = false;
        if (!ActiveHosts.Contains(this)) ActiveHosts.Add(this);

        opening = true;
        try
        {
            popup.IsOpen = true;
            FocusContent();
        }
        finally
        {
            opening = false;
        }

        // Arm keyboard-focus blur dismissal once the popup's HwndSource owns focus,
        // avoiding false dismissal from WM_SETFOCUS returning to the host when replacing a prior popup.
        var openedContent = content;
        if (openedContent.IsKeyboardFocusWithin)
        {
            focusReady = true;
        }
        else
        {
            _ = openedContent.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (!sessionActive || !popup.IsOpen || !ReferenceEquals(content, openedContent)) return;
                opening = true;
                try
                {
                    FocusContent();
                }
                finally
                {
                    opening = false;
                    focusReady = true;
                }
            });
        }

        return true;
    }

    public void Close(bool restoreFocus)
    {
        if (!sessionActive)
            return;

        closingInternally = true;
        var restoreTarget = restoreFocus ? anchor : null;
        var restoreHost = hostWindow;
        try
        {
            if (popup.IsOpen) popup.IsOpen = false;
            CleanupActive();
        }
        finally
        {
            closingInternally = false;
        }

        if (restoreTarget is { IsVisible: true } && restoreHost is { IsActive: true })
        {
            FocusRestoreTarget(restoreTarget);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        popup.Closed -= OnPopupClosed;
        if (sessionActive) Close(restoreFocus: false);
    }

    private bool ConsumeAnchorCloseSuppression(BackgroundTaskKey key)
    {
        if (suppressedAnchorKey is not { } suppressed) return false;
        suppressedAnchorKey = null;
        return suppressed == key && (DateTime.UtcNow - suppressedAtUtc).TotalMilliseconds < 350;
    }

    private void FocusContent()
    {
        subagentView?.FocusDefault();
        commandView?.FocusDefault();
    }

    private CustomPopupPlacement[] PlacePopup(Size popupSize, Size targetSize, Point offset)
    {
        if (anchor is not { } target || PresentationSource.FromVisual(target) is null)
            return [new CustomPopupPlacement(new Point(0, 0), PopupPrimaryAxis.Horizontal)];

        var dpi = VisualTreeHelper.GetDpi(target);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        // CustomPopupPlacement works in physical pixels; convert DIP dimensions carefully.
        var workDip = ResolveWorkArea(hostWindow, target);
        var work = new Rect(workDip.Left * scaleX, workDip.Top * scaleY, workDip.Width * scaleX, workDip.Height * scaleY);
        var anchorTopLeft = target.PointToScreen(new Point(0, 0));
        var anchorBottomRight = target.PointToScreen(new Point(
            target.ActualWidth > 0 ? target.ActualWidth : targetSize.Width / scaleX,
            target.ActualHeight > 0 ? target.ActualHeight : targetSize.Height / scaleY));
        var anchorRect = new Rect(anchorTopLeft, anchorBottomRight);

        var marginX = CardMargin * scaleX;
        var marginY = CardMargin * scaleY;
        var edgeX = ScreenEdge * scaleX;
        var edgeY = ScreenEdge * scaleY;
        var gapX = AnchorGap * scaleX;
        var gapY = AnchorGap * scaleY;

        var visibleWidth = Math.Max(1, popupSize.Width - marginX * 2);
        var visibleHeight = Math.Max(1, popupSize.Height - marginY * 2);

        double screenLeft;
        double screenTop;

        // Prefer beside the clicked list item (left of right-docked panel, else right, else below/above).
        var leftSpace = anchorRect.Left - work.Left - edgeX - gapX;
        var rightSpace = work.Right - anchorRect.Right - edgeX - gapX;
        if (leftSpace >= visibleWidth)
        {
            screenLeft = anchorRect.Left - gapX - visibleWidth - marginX;
            screenTop = ClampTop(anchorRect.Top - marginY);
        }
        else if (rightSpace >= visibleWidth)
        {
            screenLeft = anchorRect.Right + gapX - marginX;
            screenTop = ClampTop(anchorRect.Top - marginY);
        }
        else
        {
            var desiredLeft = anchorRect.Left - marginX;
            var minLeft = work.Left + edgeX - marginX;
            var maxLeft = Math.Max(minLeft, work.Right - edgeX - visibleWidth - marginX);
            screenLeft = Math.Clamp(desiredLeft, minLeft, maxLeft);

            var belowTop = anchorRect.Bottom + gapY - marginY;
            var aboveTop = anchorRect.Top - gapY - visibleHeight - marginY;
            screenTop = belowTop + visibleHeight + marginY <= work.Bottom - edgeY
                ? belowTop
                : aboveTop + marginY >= work.Top + edgeY
                    ? aboveTop
                    : ClampTop(anchorRect.Top - marginY);
        }

        return [new CustomPopupPlacement(new Point(screenLeft - anchorRect.Left, screenTop - anchorRect.Top), PopupPrimaryAxis.Horizontal)];

        double ClampTop(double desired)
        {
            var minTop = work.Top + edgeY - marginY;
            var maxTop = Math.Max(minTop, work.Bottom - edgeY - visibleHeight - marginY);
            return Math.Clamp(desired, minTop, maxTop);
        }
    }

    private static Rect ResolveWorkArea(Window? host, FrameworkElement target)
    {
        var dpi = VisualTreeHelper.GetDpi(target);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        var hwnd = host is not null ? new WindowInteropHelper(host).Handle : IntPtr.Zero;
        if (hwnd != IntPtr.Zero && WindowMonitor.FromHandle(hwnd) is { WorkArea: var work })
        {
            return new Rect(work.Left / scaleX, work.Top / scaleY, work.Width / scaleX, work.Height / scaleY);
        }

        var fallback = SystemParameters.WorkArea;
        return fallback.IsEmpty
            ? new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight)
            : fallback;
    }

    private void OnContentCloseRequested() => Close(restoreFocus: true);

    private void OnScopeReset() => Close(restoreFocus: false);

    private void OnTaskRemoved(BackgroundTaskKey key)
    {
        if (!sessionActive || item is not { } current || current.Key != key) return;
        Close(restoreFocus: false);
    }

    private void OnAnchorVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is false && sessionActive)
            Close(restoreFocus: false);
    }

    private void OnHostDeactivated(object? sender, EventArgs args)
    {
        if (sessionActive) Close(restoreFocus: false);
    }

    private void OnHostClosed(object? sender, EventArgs args)
    {
        if (sessionActive) Close(restoreFocus: false);
    }

    private void OnHostPreviewMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (!sessionActive || opening) return;
        var source = args.OriginalSource as DependencyObject;
        if (IsInsideContentOrOwnedMenu(source)) return;
        if (anchor is { } target && IsWithin(target, source) && item is { } current)
        {
            suppressedAnchorKey = current.Key;
            suppressedAtUtc = DateTime.UtcNow;
        }
        Close(restoreFocus: false);
    }

    private void OnHostGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (!sessionActive || opening || !focusReady || closingInternally) return;
        if (IsInsideContentOrOwnedMenu(args.NewFocus as DependencyObject)) return;
        Close(restoreFocus: false);
    }

    private void OnContentKeyboardFocusWithinChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (!sessionActive || opening || !focusReady || closingInternally || args.NewValue is not false) return;
        if (IsInsideContentOrOwnedMenu(Keyboard.FocusedElement as DependencyObject)) return;
        Close(restoreFocus: false);
    }

    private void OnPopupClosed(object? sender, EventArgs args)
    {
        if (closingInternally || popup.IsOpen) return;
        if (sessionActive && item is { } current
            && (anchor?.IsMouseOver == true || IsWithin(anchor, Mouse.DirectlyOver as DependencyObject)))
        {
            suppressedAnchorKey = current.Key;
            suppressedAtUtc = DateTime.UtcNow;
        }
        if (sessionActive) CleanupActive();
    }

    private void CleanupActive()
    {
        if (!sessionActive) return;
        sessionActive = false;
        focusReady = false;
        ActiveHosts.Remove(this);

        if (hostWindow is { } window)
        {
            window.Deactivated -= OnHostDeactivated;
            window.Closed -= OnHostClosed;
            window.RemoveHandler(UIElement.PreviewMouseDownEvent, hostPreviewMouseDownHandler);
            window.RemoveHandler(Keyboard.GotKeyboardFocusEvent, hostGotKeyboardFocusHandler);
        }

        if (anchor is not null)
            anchor.IsVisibleChanged -= OnAnchorVisibilityChanged;

        if (ownerModel is not null)
        {
            ownerModel.ScopeReset -= OnScopeReset;
            ownerModel.TaskRemoved -= OnTaskRemoved;
        }

        if (content is not null)
            content.IsKeyboardFocusWithinChanged -= OnContentKeyboardFocusWithinChanged;

        if (subagentView is not null)
        {
            subagentView.CloseRequested -= OnContentCloseRequested;
            subagentView.Detach();
        }

        if (commandView is not null)
        {
            commandView.CloseRequested -= OnContentCloseRequested;
            commandView.Detach();
        }

        popup.Child = null;
        popup.PlacementTarget = null;
        popup.CustomPopupPlacementCallback = null;

        subagentView = null;
        commandView = null;
        content = null;
        anchor = null;
        item = null;
        ownerModel = null;
        hostWindow = null;

        Closed?.Invoke();
    }

    private bool IsInsideContentOrOwnedMenu(DependencyObject? node)
    {
        if (content is null || node is null) return false;
        if (IsWithin(content, node)) return true;

        // Keep the popup open if the user opens a right-click ContextMenu on a TextBox inside the popup.
        for (var current = node; current is not null; current = GetTreeParent(current))
        {
            if (current is ContextMenu { PlacementTarget: DependencyObject target } && IsWithin(content, target))
                return true;
        }
        return false;
    }

    private static void FocusRestoreTarget(FrameworkElement target)
    {
        if (target.Focusable && target.Focus()) return;
        if (FindFirstFocusableButton(target) is { } button) button.Focus();
    }

    private static Button? FindFirstFocusableButton(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is Button { IsVisible: true, Focusable: true } button) return button;
            if (FindFirstFocusableButton(child) is { } nested) return nested;
        }
        return null;
    }

    private static bool IsWithin(DependencyObject? ancestor, DependencyObject? source)
    {
        if (ancestor is null || source is null) return false;
        for (var current = source; current is not null; current = GetTreeParent(current))
        {
            if (ReferenceEquals(current, ancestor)) return true;
        }
        return false;
    }

    private static DependencyObject? GetTreeParent(DependencyObject node)
    {
        if (node is Visual or Visual3D)
            return VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node);
        if (node is FrameworkContentElement content && content.Parent is { } contentParent)
            return contentParent;
        if (node is ContentElement element && ContentOperations.GetParent(element) is { } documentParent)
            return documentParent;
        return LogicalTreeHelper.GetParent(node);
    }
}
