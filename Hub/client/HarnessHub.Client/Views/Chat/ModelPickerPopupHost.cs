using System.ComponentModel;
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
/// and closing always discards unapplied drafts. If the popup closes while an apply request is in flight,
/// the request is allowed to finish before its view model is disposed; an open confirmation dialog owned
/// by the picker keeps the popup alive so it can be answered normally.
/// </summary>
public sealed class ModelPickerPopupHost : IDisposable
{
    private const double CardMargin = 12;
    private const double ScreenEdge = 4;
    private const double AnchorGap = 6;

    private static readonly List<ModelPickerPopupHost> TransientHosts = [];

    private readonly Popup popup;
    private readonly ModelPickerPopupView content;
    private readonly List<ModelPickerPopupViewModel> pendingModels = [];
    private ShellLayoutStore? store;
    private Window? hostWindow;
    private GroupViewModel? group;
    private FrameworkElement? anchor;
    private ModelPickerPopupViewModel? viewModel;
    private int confirmOutstanding;
    private bool anchorToggles;
    private bool closingInternally;
    private bool disposed;
    private bool sessionActive;
    private bool suppressNextAnchorClick;

    public ModelPickerPopupHost(Popup popup, ModelPickerPopupView content, ShellLayoutStore? store = null)
    {
        this.popup = popup ?? throw new ArgumentNullException(nameof(popup));
        this.content = content ?? throw new ArgumentNullException(nameof(content));
        this.store = store;
        content.CloseRequested += OnContentCloseRequested;
        content.LeftPaneWidthCommitted += OnLeftPaneWidthCommitted;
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
                popup.PlacementTarget = anchor;
            }
            this.anchorToggles = anchorToggles;
            if (member is not null) SelectMember(member);
            ScheduleFocusDefault();
            return viewModel;
        }

        if (sessionActive) Close(restoreFocus: false);
        this.group = group;
        hostWindow = host;
        this.anchor = anchor;
        this.anchorToggles = anchorToggles;
        store ??= ShellLayoutStore.Shared;

        viewModel = new ModelPickerPopupViewModel(group)
        {
            Confirm = async request =>
            {
                confirmOutstanding++;
                try { return await Shell.ConfirmWindow.AskAsync(host, request); }
                finally { confirmOutstanding--; }
            }
        };
        viewModel.ApplyCompleted += OnApplyCompleted;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        content.DataContext = viewModel;

        host.Deactivated += OnHostDeactivated;
        host.AddHandler(UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler(OnHostPreviewMouseDown), true);
        host.Closed += OnHostClosed;

        var hostWidth = host.ActualWidth > 0 ? host.ActualWidth : host.Width;
        var hostHeight = host.ActualHeight > 0 ? host.ActualHeight : host.Height;
        content.ApplyHostBounds(hostWidth, hostHeight);
        var cardWidth = content.PopupCard.Width;
        var cardBorder = content.PopupCard is Border cardBorderHost ? cardBorderHost.BorderThickness : new Thickness(0);
        content.RestoreLeftColumnWidth(store?.ModelPickerLeftWidth,
            double.IsFinite(cardWidth) ? cardWidth - cardBorder.Left - cardBorder.Right : null);

        popup.PlacementTarget = anchor ?? host;
        popup.Placement = PlacementMode.Custom;
        popup.CustomPopupPlacementCallback = PlacePopup;
        popup.HorizontalOffset = 0;
        popup.VerticalOffset = 0;
        popup.StaysOpen = false;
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

    public void Close(bool restoreFocus)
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
            CleanupActive();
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
            Placement = PlacementMode.Custom,
            StaysOpen = false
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
        content.CloseRequested -= OnContentCloseRequested;
        content.LeftPaneWidthCommitted -= OnLeftPaneWidthCommitted;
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

    private CustomPopupPlacement[] PlacePopup(Size popupSize, Size targetSize, Point offset)
    {
        if (hostWindow is not { } host)
            return [new CustomPopupPlacement(new Point(0, 0), PopupPrimaryAxis.Horizontal)];

        var hostWidth = host.ActualWidth > 0 ? host.ActualWidth : host.Width;
        var hostHeight = host.ActualHeight > 0 ? host.ActualHeight : host.Height;
        double windowLeft;
        double windowTop;
        double anchorX;
        double anchorY;
        double targetWidth;
        double targetHeight;
        if (anchor is { } target && !ReferenceEquals(target, host))
        {
            var origin = target.TranslatePoint(new Point(0, 0), host);
            anchorX = origin.X;
            anchorY = origin.Y;
            targetWidth = target.ActualWidth > 0 ? target.ActualWidth : targetSize.Width;
            targetHeight = target.ActualHeight > 0 ? target.ActualHeight : targetSize.Height;
        }
        else
        {
            anchorX = 0;
            anchorY = 0;
            targetWidth = hostWidth;
            targetHeight = hostHeight;
        }

        if (anchor is null || ReferenceEquals(anchor, host))
        {
            windowLeft = Math.Max(ScreenEdge, (hostWidth - popupSize.Width) / 2);
            windowTop = Math.Max(ScreenEdge, (hostHeight - popupSize.Height) / 2);
        }
        else
        {
            var desiredLeft = anchorX - CardMargin;
            var maxLeft = Math.Max(ScreenEdge, hostWidth - popupSize.Width - ScreenEdge);
            windowLeft = Math.Clamp(desiredLeft, ScreenEdge, maxLeft);

            var aboveTop = anchorY - popupSize.Height + CardMargin - AnchorGap;
            var belowTop = anchorY + targetHeight - CardMargin + AnchorGap;
            windowTop = aboveTop >= ScreenEdge ? aboveTop : belowTop;
            var maxTop = Math.Max(ScreenEdge, hostHeight - popupSize.Height - ScreenEdge);
            windowTop = Math.Clamp(windowTop, ScreenEdge, maxTop);
        }

        return [new CustomPopupPlacement(new Point(windowLeft - anchorX, windowTop - anchorY), PopupPrimaryAxis.Horizontal)];
    }

    private void OnContentCloseRequested() => Close(restoreFocus: true);

    private void OnApplyCompleted()
    {
        // Only the currently presented picker needs to close here; a pending model was already closed.
        if (sessionActive && viewModel is not null) Close(restoreFocus: true);
    }

    private void OnLeftPaneWidthCommitted(double width)
    {
        var target = store ?? ShellLayoutStore.Shared;
        if (!double.IsFinite(width) || width <= 0) return;
        _ = target?.SaveModelPickerLeftWidthAsync(Math.Round(width));
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(ModelPickerPopupViewModel.IsApplyingAll) or null or "")) return;
        if (!popup.IsOpen) return;
        popup.StaysOpen = viewModel?.IsApplyingAll == true;
    }

    private void OnHostDeactivated(object? sender, EventArgs args)
    {
        if (confirmOutstanding > 0) return;
        if (sessionActive) Close(restoreFocus: false);
    }

    private void OnHostPreviewMouseDown(object sender, MouseButtonEventArgs args)
    {
        if (!sessionActive || args.ChangedButton != MouseButton.Left) return;
        if (confirmOutstanding > 0) return;
        var source = args.OriginalSource as DependencyObject;
        if (IsWithin(content, source)) return;
        if (anchorToggles && anchor is { } toggle && IsWithin(toggle, source))
        {
            suppressNextAnchorClick = true;
            Close(restoreFocus: false);
            return;
        }
        Close(restoreFocus: false);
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

    private void CleanupActive()
    {
        if (!sessionActive) return;
        sessionActive = false;
        if (hostWindow is { } host)
        {
            host.Deactivated -= OnHostDeactivated;
            host.RemoveHandler(UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler(OnHostPreviewMouseDown));
            host.Closed -= OnHostClosed;
        }
        var model = viewModel;
        viewModel = null;
        content.DataContext = null;
        popup.StaysOpen = false;
        group = null;
        hostWindow = null;
        anchor = null;
        anchorToggles = false;
        if (model is not null)
        {
            model.SetPopupOpen(false);
            model.ApplyCompleted -= OnApplyCompleted;
            model.PropertyChanged -= OnViewModelPropertyChanged;
            if (model.IsApplyingAll)
            {
                pendingModels.Add(model);
                model.PropertyChanged += OnPendingModelPropertyChanged;
            }
            else
            {
                model.Dispose();
            }
        }
        Closed?.Invoke();
    }

    private void OnPendingModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is ModelPickerPopupViewModel model && args.PropertyName is (nameof(ModelPickerPopupViewModel.IsApplyingAll) or null or ""))
        {
            if (!model.IsApplyingAll) FinishPending(model);
        }
    }

    private void FinishPending(ModelPickerPopupViewModel model)
    {
        if (!pendingModels.Remove(model)) return;
        model.PropertyChanged -= OnPendingModelPropertyChanged;
        model.Dispose();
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
