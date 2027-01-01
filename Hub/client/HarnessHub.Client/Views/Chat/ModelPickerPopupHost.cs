using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// Hosts <see cref="ModelPickerPopupView"/> in a lightweight in-window <see cref="Popup"/>.
/// The same host serves the chat composer / avatar entries and non-chat member menus:
/// opening retargets an already-open popup, clicking outside or deactivating the host window closes it,
/// and dismissal commits the edited routes once unless the user cancels with Escape.
/// </summary>
public sealed class ModelPickerPopupHost : IDisposable
{
    private const double CardMargin = 12;
    private const double ScreenEdge = 4;
    private const double AnchorGap = 6;

    private static readonly List<ModelPickerPopupHost> TransientHosts = [];

    private readonly Popup popup;
    private readonly ModelPickerPopupView content;
    private Window? hostWindow;
    private GroupViewModel? group;
    private FrameworkElement? anchor;
    private ModelPickerPopupViewModel? viewModel;
    private bool anchorToggles;
    private bool closingInternally;
    private bool disposed;
    private bool sessionActive;
    private bool suppressNextAnchorClick;
    private double? dragStartLeft;

    public ModelPickerPopupHost(Popup popup, ModelPickerPopupView content)
    {
        this.popup = popup ?? throw new ArgumentNullException(nameof(popup));
        this.content = content ?? throw new ArgumentNullException(nameof(content));
        content.CancelRequested += OnCancelRequested;
        content.LostKeyboardFocus += OnContentLostFocus;
        content.MoveHandle.DragStarted += OnMoveStarted;
        content.MoveHandle.DragDelta += OnMoveDelta;
        content.MoveHandle.DragCompleted += OnMoveCompleted;
        popup.Closed += OnPopupClosed;
    }

    /// <summary>Raised after the popup has closed and its view model is no longer presented.</summary>
    public event Action? Closed;

    public bool IsOpen => popup.IsOpen;

    public ModelPickerPopupView? PickerView => popup.IsOpen ? content : null;

    public ModelPickerPopupViewModel? ViewModel => popup.IsOpen ? viewModel : null;

    internal Window? HostWindow => hostWindow;

    internal GroupViewModel? Group => group;

    internal Popup PopupElement => popup;

    internal ModelPickerPopupView PickerContent => content;

    /// <summary>Opens (or retargets) the picker for <paramref name="group"/> inside <paramref name="host"/>'s top-level window.</summary>
    public ModelPickerPopupViewModel? Open(
        Window host,
        GroupViewModel group,
        FrameworkElement? anchor = null,
        MemberViewModel? member = null,
        bool anchorToggles = false)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(group);
        if (disposed) return null;

        member = member is not null ? group.ResolveCurrentMember(member) : null;
        if (sessionActive && viewModel is not null && popup.IsOpen
            && ReferenceEquals(this.group, group) && ReferenceEquals(hostWindow, host))
        {
            if (anchor is not null)
            {
                this.anchor = anchor;
                PlaceAt(anchor);
            }
            this.anchorToggles = anchorToggles;
            if (member is not null) SelectMember(member);
            ScheduleFocusDefault();
            return viewModel;
        }

        if (sessionActive) Close(restoreFocus: false);
        this.group = group;
        group.ModelPickerScopeChanging += OnScopeChanging;
        hostWindow = host;
        this.anchor = anchor;
        this.anchorToggles = anchorToggles;

        viewModel = new ModelPickerPopupViewModel(group);
        content.DataContext = viewModel;

        host.Deactivated += OnHostDeactivated;
        host.AddHandler(UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler(OnHostPreviewMouseDown), true);
        host.Closed += OnHostClosed;

        var hostWidth = host.ActualWidth > 0 ? host.ActualWidth : host.Width;
        var hostHeight = host.ActualHeight > 0 ? host.ActualHeight : host.Height;
        content.ApplyHostBounds(hostWidth, hostHeight);

        PlaceAt(anchor ?? host);
        // Native outside-click capture would dismiss the entire popup before the
        // host can give an open model or effort menu the first press.
        popup.StaysOpen = true;
        if (member is not null) SelectMember(member);
        sessionActive = true;
        popup.IsOpen = true;
        viewModel?.SetPopupOpen(true);
        ScheduleFocusDefault();
        return viewModel;
    }

    /// <summary>True when the popup was just dismissed by a pointer press on its own toggle anchor.</summary>
    internal bool ConsumeAnchorCloseSuppression()
    {
        var suppress = suppressNextAnchorClick;
        suppressNextAnchorClick = false;
        return suppress;
    }

    public void Close(bool restoreFocus) => Dismiss(restoreFocus, saveChanges: true);

    private void Dismiss(bool restoreFocus, bool saveChanges)
    {
        if (!sessionActive)
        {
            if (restoreFocus) RestoreAnchorFocus();
            return;
        }

        closingInternally = true;
        var restoreTarget = restoreFocus ? anchor : null;
        var restoreHost = hostWindow;
        try
        {
            if (popup.IsOpen) popup.IsOpen = false;
            CleanupActive(saveChanges);
        }
        finally
        {
            closingInternally = false;
        }
        if (restoreTarget is { IsVisible: true } && restoreHost is { IsActive: true })
            restoreTarget.Focus();
    }

    /// <summary>Opens the shared picker popup from a member menu outside a <see cref="ChatView"/>.</summary>
    internal static ModelPickerPopupHost OpenForMember(
        Window owner,
        GroupViewModel group,
        MemberViewModel member,
        FrameworkElement anchor)
    {
        var existing = FindOpen(owner, group);
        if (existing is not null)
        {
            existing.Open(owner, group, anchor, member, anchorToggles: false);
            return existing;
        }

        var popup = new Popup
        {
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.None,
            Placement = PlacementMode.Custom
        };
        var view = new ModelPickerPopupView();
        popup.Child = view;
        var host = new ModelPickerPopupHost(popup, view);
        TransientHosts.Add(host);
        host.Closed += () =>
        {
            TransientHosts.Remove(host);
            host.Dispose();
        };
        host.Open(owner, group, anchor, member, anchorToggles: false);
        return host;
    }

    internal static ModelPickerPopupHost? FindOpen(Window owner, GroupViewModel group) =>
        TransientHosts.FirstOrDefault(host => host.IsOpen
            && ReferenceEquals(host.hostWindow, owner)
            && ReferenceEquals(host.group, group));

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        content.CancelRequested -= OnCancelRequested;
        content.LostKeyboardFocus -= OnContentLostFocus;
        content.MoveHandle.DragStarted -= OnMoveStarted;
        content.MoveHandle.DragDelta -= OnMoveDelta;
        content.MoveHandle.DragCompleted -= OnMoveCompleted;
        popup.Closed -= OnPopupClosed;
        if (sessionActive) CleanupActive();
        if (ReferenceEquals(popup.Child, content)) popup.Child = null;
    }

    private void SelectMember(MemberViewModel member)
    {
        if (viewModel is null) return;
        var resolved = group?.ResolveCurrentMember(member) ?? member;
        var selected = viewModel.Members.FirstOrDefault(item => ReferenceEquals(item.Member, resolved))
            ?? (resolved.MembershipId is { } mid && mid != Guid.Empty
                ? viewModel.Members.FirstOrDefault(item => item.Picker.MembershipId == mid)
                : null)
            ?? (resolved.AgentId is { } aid && aid != Guid.Empty
                ? viewModel.Members.FirstOrDefault(item => item.Member.AgentId == aid)
                : null);
        if (selected is not null)
            viewModel.SelectedMember = selected;
    }

    private void ScheduleFocusDefault()
    {
        _ = content.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (popup.IsOpen && content.IsVisible) content.FocusDefault();
        });
    }

    private void RestoreAnchorFocus()
    {
        if (hostWindow is { IsActive: true } && anchor is { IsVisible: true } target) target.Focus();
    }

    private void PlaceAt(FrameworkElement target)
    {
        // Resizing pins the popup to screen coordinates until the next opening or retarget.
        popup.CustomPopupPlacementCallback = PlacePopup;
        popup.PlacementRectangle = Rect.Empty;
        popup.PlacementTarget = target;
        popup.Placement = PlacementMode.Custom;
        popup.HorizontalOffset = 0;
        popup.VerticalOffset = 0;
    }

    private CustomPopupPlacement[] PlacePopup(Size popupSize, Size targetSize, Point offset)
    {
        if (hostWindow is not { } host)
            return [new CustomPopupPlacement(new Point(0, 0), PopupPrimaryAxis.Horizontal)];

        var hostWidth = host.ActualWidth > 0 ? host.ActualWidth : host.Width;
        var hostHeight = host.ActualHeight > 0 ? host.ActualHeight : host.Height;
        // WPF's custom placement callback receives and returns device pixels.
        var dpi = VisualTreeHelper.GetDpi(host);
        popupSize = new Size(popupSize.Width / dpi.DpiScaleX, popupSize.Height / dpi.DpiScaleY);
        targetSize = new Size(targetSize.Width / dpi.DpiScaleX, targetSize.Height / dpi.DpiScaleY);
        double windowTop;
        double anchorX;
        double anchorY;
        double targetHeight;
        if (anchor is { } target && !ReferenceEquals(target, host))
        {
            var origin = target.TranslatePoint(new Point(0, 0), host);
            anchorX = origin.X;
            anchorY = origin.Y;
            targetHeight = target.ActualHeight > 0 ? target.ActualHeight : targetSize.Height;
        }
        else
        {
            anchorX = 0;
            anchorY = 0;
            targetHeight = hostHeight;
        }

        if (anchor is null || ReferenceEquals(anchor, host))
        {
            windowTop = Math.Max(ScreenEdge, (hostHeight - popupSize.Height) / 2);
        }
        else
        {
            var aboveTop = anchorY - popupSize.Height + CardMargin - AnchorGap;
            var belowTop = anchorY + targetHeight - CardMargin + AnchorGap;
            windowTop = aboveTop >= ScreenEdge ? aboveTop : belowTop;
            var maxTop = Math.Max(ScreenEdge, hostHeight - popupSize.Height - ScreenEdge);
            windowTop = Math.Clamp(windowTop, ScreenEdge, maxTop);
        }

        var shift = ShellLayoutStore.Shared?.Current.ModelPickerHorizontalOffset ?? 0;
        var windowLeft = ClampLeft(DefaultLeft(anchorX, hostWidth, popupSize.Width) + shift, hostWidth, popupSize.Width);
        return [new CustomPopupPlacement(new Point((windowLeft - anchorX) * dpi.DpiScaleX, (windowTop - anchorY) * dpi.DpiScaleY), PopupPrimaryAxis.Horizontal)];
    }

    private double DefaultLeft(double anchorX, double hostWidth, double width) =>
        anchor is null || ReferenceEquals(anchor, hostWindow) ? (hostWidth - width) / 2 : anchorX - CardMargin;

    private static double ClampLeft(double left, double hostWidth, double width) =>
        Math.Clamp(left, ScreenEdge, Math.Max(ScreenEdge, hostWidth - width - ScreenEdge));

    private void OnMoveStarted(object sender, DragStartedEventArgs args)
    {
        if (hostWindow is { } host)
            dragStartLeft = host.PointFromScreen(content.PointToScreen(new Point())).X;
    }

    private void OnMoveDelta(object sender, DragDeltaEventArgs args)
    {
        if (dragStartLeft is null || hostWindow is not { } host) return;
        var origin = host.PointFromScreen(content.PointToScreen(new Point()));
        MoveTo(host, ClampLeft(origin.X + args.HorizontalChange, host.ActualWidth, content.ActualWidth));
    }

    private void MoveTo(Window host, double left)
    {
        // A resize may have pinned the popup to the screen. Keep its current Y and
        // move the placement rectangle itself, in the placement target's coordinates.
        var target = anchor ?? host;
        var origin = content.PointToScreen(new Point());
        origin.X = host.PointToScreen(new Point(left, 0)).X;
        popup.CustomPopupPlacementCallback = static (_, _, _) =>
            [new CustomPopupPlacement(new Point(), PopupPrimaryAxis.None)];
        popup.PlacementRectangle = new Rect(target.PointFromScreen(origin), new Size());
    }

    private void OnMoveCompleted(object sender, DragCompletedEventArgs args)
    {
        if (dragStartLeft is not { } start || hostWindow is not { } host) return;
        dragStartLeft = null;
        if (args.Canceled) { MoveTo(host, start); return; }
        var left = host.PointFromScreen(content.PointToScreen(new Point())).X;
        if (Math.Abs(left - start) < 1 || ShellLayoutStore.Shared is not { } store) return;
        var anchorX = anchor?.TranslatePoint(new Point(), host).X ?? 0;
        var shift = left - DefaultLeft(anchorX, host.ActualWidth, content.ActualWidth);
        _ = store.UpdateAsync(p => p with { ModelPickerHorizontalOffset = shift });
    }

    private void OnCancelRequested() => Dismiss(restoreFocus: true, saveChanges: false);

    private void OnContentLostFocus(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (viewModel is not { } current || IsWithin(content, args.NewFocus as DependencyObject)) return;
        // Template changes can temporarily clear focus while rebuilding the selected model row.
        _ = content.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (ReferenceEquals(viewModel, current) && !content.IsKeyboardFocusWithin
                && Keyboard.FocusedElement is DependencyObject focused && !IsWithin(content, focused))
                Close(restoreFocus: false);
        });
    }

    private void OnHostDeactivated(object? sender, EventArgs args)
    {
        if (sessionActive) Close(restoreFocus: false);
    }

    private void OnHostPreviewMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (!sessionActive || args.ChangedButton is not (MouseButton.Left or MouseButton.Right)) return;
        var source = args.OriginalSource as DependencyObject;
        if (args.ChangedButton == MouseButton.Right && hostWindow is { } host)
            host.PreviewMouseRightButtonUp -= ConsumeContextClick;
        if (IsWithin(content, source)) return;
        if (content.TryDismissMenu())
        {
            // WPF opens context menus on release, even if the press was handled.
            if (args.ChangedButton == MouseButton.Right && hostWindow is { } owner)
                owner.PreviewMouseRightButtonUp += ConsumeContextClick;
            args.Handled = true;
            return;
        }
        if (args.ChangedButton == MouseButton.Left && anchorToggles && anchor is { } toggle && IsWithin(toggle, source))
        {
            suppressNextAnchorClick = true;
            Close(restoreFocus: false);
            return;
        }
        Close(restoreFocus: false);
    }

    private void ConsumeContextClick(object sender, MouseButtonEventArgs args)
    {
        ((Window)sender).PreviewMouseRightButtonUp -= ConsumeContextClick;
        args.Handled = true;
    }

    private void OnHostClosed(object? sender, EventArgs args)
    {
        if (!sessionActive) return;
        closingInternally = true;
        try
        {
            if (popup.IsOpen) popup.IsOpen = false;
            CleanupActive();
        }
        finally
        {
            closingInternally = false;
        }
    }

    private void OnPopupClosed(object? sender, EventArgs args)
    {
        if (closingInternally) return;
        if (popup.IsOpen) return;
        if (sessionActive && anchorToggles && viewModel is { IsApplyingAll: false }
            && (anchor?.IsMouseOver == true || IsWithin(anchor, Mouse.DirectlyOver as DependencyObject)))
        {
            suppressNextAnchorClick = true;
        }
        if (sessionActive) CleanupActive();
    }

    private void OnScopeChanging() => Close(restoreFocus: false);

    private void CleanupActive(bool saveChanges = true)
    {
        if (!sessionActive) return;
        sessionActive = false;
        dragStartLeft = null;
        if (hostWindow is { } host)
        {
            host.Deactivated -= OnHostDeactivated;
            host.RemoveHandler(UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler(OnHostPreviewMouseDown));
            host.PreviewMouseRightButtonUp -= ConsumeContextClick;
            host.Closed -= OnHostClosed;
        }
        var model = viewModel;
        viewModel = null;
        content.DataContext = null;
        if (group is not null) group.ModelPickerScopeChanging -= OnScopeChanging;
        group = null;
        hostWindow = null;
        anchor = null;
        anchorToggles = false;
        if (model is not null)
        {
            // Dispose drops local edits. On a normal dismissal, first hand them to
            // the conversation-owned pickers, which can finish after the popup closes.
            if (saveChanges) _ = model.SaveAsync();
            model.Dispose();
        }
        Closed?.Invoke();
    }

    internal static bool IsWithin(DependencyObject? ancestor, DependencyObject? source)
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
        {
            return VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node);
        }
        if (node is FrameworkContentElement content && content.Parent is { } contentParent)
        {
            return contentParent;
        }
        if (node is ContentElement element && ContentOperations.GetParent(element) is { } documentParent)
        {
            return documentParent;
        }
        return LogicalTreeHelper.GetParent(node);
    }
}
