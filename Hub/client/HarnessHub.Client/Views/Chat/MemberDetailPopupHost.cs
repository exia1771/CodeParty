using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Members;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// Hosts <see cref="MemberDetailView"/> inside a lightweight in-place <see cref="Popup"/>
/// anchored beside the member's avatar/row in 「全部成员」.
/// Contains no close button and opens no independent window; closes automatically on blur
/// (keyboard focus leaving the popup, host window deactivation, clicking outside), Esc,
/// group/branch switch, or member removal.
/// </summary>
public sealed class MemberDetailPopupHost : IDisposable
{
    private const double CardMargin = 12;
    private const double ScreenEdge = 8;
    private const double AnchorGap = 6;
    private const double PreferredWidth = 408;
    private const double PreferredMaxHeight = 620;

    private static readonly List<MemberDetailPopupHost> ActiveHosts = [];

    private readonly Popup popup;
    private readonly MouseButtonEventHandler hostPreviewMouseDownHandler;
    private readonly KeyboardFocusChangedEventHandler hostGotKeyboardFocusHandler;
    private Window? hostWindow;
    private GroupViewModel? ownerGroup;
    private INotifyCollectionChanged? observedMembersCollection;
    private MemberViewModel? member;
    private bool wasInGroupMembers;
    private FrameworkElement? anchor;
    private FrameworkElement? toggleRegion;
    private Border? popupFrame;
    private Grid? cardRoot;
    private MemberDetailView? detailView;
    private MemberDetailPopupContext? detailContext;
    private MemberViewModel? suppressedAnchorMember;
    private DateTime suppressedAtUtc;
    private int sessionGeneration;
    private bool sessionActive;
    private bool opening;
    private bool focusReady;
    private bool closingInternally;
    private bool disposed;

    public MemberDetailPopupHost()
    {
        popup = new Popup
        {
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.None,
            Placement = PlacementMode.Custom,
            // Keep the mouse routed to the host so a second avatar click can still open the direct chat.
            // The host handlers dismiss the card on outside clicks and deactivation.
            StaysOpen = true
        };
        popup.Closed += OnPopupClosed;
        hostPreviewMouseDownHandler = OnHostPreviewMouseDown;
        hostGotKeyboardFocusHandler = OnHostGotKeyboardFocus;
    }

    public event Action? Closed;

    public bool IsOpen => sessionActive && popup.IsOpen;

    public MemberViewModel? Member => IsOpen ? member : null;

    public MemberDetailView? DetailContent => IsOpen ? detailView : null;

    public FrameworkElement? ContentElement => IsOpen ? popupFrame : null;

    public FrameworkElement? AnchorElement => IsOpen ? anchor : null;

    internal Popup PopupElement => popup;

    internal static int OpenCount => ActiveHosts.Count(host => host.IsOpen);

    internal static MemberDetailPopupHost? FindOpen(MemberViewModel target) =>
        ActiveHosts.FirstOrDefault(host => host.IsOpen && IsSameMember(host.member, target));

    internal static void CloseFor(GroupViewModel group, Window? hostWindow = null)
    {
        foreach (var host in ActiveHosts.Where(h =>
            ReferenceEquals(h.ownerGroup, group)
            && (hostWindow is null || ReferenceEquals(h.hostWindow, hostWindow))).ToArray())
            host.Close(restoreFocus: false);
    }

    public bool ConsumeAnchorCloseSuppression(MemberViewModel candidate)
    {
        if (suppressedAnchorMember is not { } suppressed) return false;
        suppressedAnchorMember = null;
        return IsSameMember(suppressed, candidate) && (DateTime.UtcNow - suppressedAtUtc).TotalMilliseconds < 350;
    }

    public bool Open(
        Window? host,
        object? chatHost,
        GroupViewModel? group,
        MemberViewModel targetMember,
        FrameworkElement anchorElement,
        bool allowToggleClose = true,
        FrameworkElement? toggleRegionElement = null)
    {
        ArgumentNullException.ThrowIfNull(targetMember);
        ArgumentNullException.ThrowIfNull(anchorElement);
        if (disposed) return false;

        var resolved = group?.FindCurrentMember(targetMember) ?? targetMember;

        if (allowToggleClose && ConsumeAnchorCloseSuppression(resolved))
            return false;

        if (allowToggleClose && sessionActive && popup.IsOpen
            && IsSameMember(member, resolved)
            && ReferenceEquals(anchor, anchorElement))
        {
            Close(restoreFocus: true);
            return false;
        }

        if (sessionActive) Close(restoreFocus: false);

        if (anchorElement.ToolTip is ToolTip { IsOpen: true } hoverTip)
        {
            hoverTip.IsOpen = false;
        }

        hostWindow = host ?? Window.GetWindow(anchorElement);
        ownerGroup = group;
        member = resolved;
        wasInGroupMembers = group?.Members.Contains(resolved) == true;
        anchor = anchorElement;
        toggleRegion = toggleRegionElement;

        var openingGeneration = ++sessionGeneration;
        var workArea = ResolveWorkArea(hostWindow, anchorElement);
        var cardWidth = Math.Min(PreferredWidth, Math.Max(340, workArea.Width - 40));
        var cardMaxHeight = Math.Min(PreferredMaxHeight, Math.Max(340, workArea.Height - 40));

        detailContext = new MemberDetailPopupContext(resolved, group, chatHost,
            restoreFocus =>
            {
                if (sessionActive && sessionGeneration == openingGeneration)
                    Close(restoreFocus);
            });
        detailView = new MemberDetailView { DataContext = detailContext };

        var clipHost = new Grid { ClipToBounds = true };
        clipHost.Children.Add(detailView);
        clipHost.SizeChanged += (_, _) =>
        {
            if (clipHost.ActualWidth > 0 && clipHost.ActualHeight > 0)
            {
                clipHost.Clip = new RectangleGeometry(new Rect(0, 0, clipHost.ActualWidth, clipHost.ActualHeight), 15, 15);
            }
        };

        var surface = new LiquidBorder
        {
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(1),
            Child = clipHost
        };
        surface.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.ReadingSolid");
        surface.SetResourceReference(Border.BorderBrushProperty, "Brush.Liquid.Rim");

        var underlay = new Border
        {
            CornerRadius = new CornerRadius(16),
            IsHitTestVisible = false
        };
        underlay.SetResourceReference(Border.BackgroundProperty, "Brush.Card.Underlay");
        underlay.SetResourceReference(UIElement.EffectProperty, "Effect.Floating");

        cardRoot = new Grid
        {
            Name = "MemberDetailPopupCard",
            Width = cardWidth,
            MinWidth = 320,
            MaxHeight = cardMaxHeight,
            Focusable = true,
            FocusVisualStyle = null
        };
        KeyboardNavigation.SetTabNavigation(cardRoot, KeyboardNavigationMode.Cycle);
        AutomationProperties.SetName(cardRoot, Loc.T("Shell.0119"));
        cardRoot.Children.Add(underlay);
        cardRoot.Children.Add(surface);
        cardRoot.IsKeyboardFocusWithinChanged += OnContentKeyboardFocusWithinChanged;

        popupFrame = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(CardMargin),
            Child = cardRoot
        };
        popupFrame.PreviewKeyDown += OnCardPreviewKeyDown;

        anchor.IsVisibleChanged += OnAnchorVisibilityChanged;
        if (ownerGroup is not null)
        {
            PropertyChangedEventManager.AddHandler(ownerGroup, OnOwnerGroupPropertyChanged, nameof(GroupViewModel.Members));
            AttachMembersCollection(ownerGroup.Members as INotifyCollectionChanged);
        }

        if (hostWindow is { } window)
        {
            window.Deactivated += OnHostDeactivated;
            window.Closed += OnHostClosed;
            window.AddHandler(UIElement.PreviewMouseDownEvent, hostPreviewMouseDownHandler, true);
            window.AddHandler(Keyboard.GotKeyboardFocusEvent, hostGotKeyboardFocusHandler, true);
        }

        popup.Child = popupFrame;
        popup.PlacementTarget = anchor;
        popup.Placement = PlacementMode.Custom;
        popup.CustomPopupPlacementCallback = PlacePopup;
        popup.HorizontalOffset = 0;
        popup.VerticalOffset = 0;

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
        var openedContent = cardRoot;
        if (openedContent.IsKeyboardFocusWithin)
        {
            focusReady = true;
        }
        else
        {
            _ = openedContent.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (!sessionActive || sessionGeneration != openingGeneration || !popup.IsOpen || !ReferenceEquals(cardRoot, openedContent)) return;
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
        if (!sessionActive) return;

        closingInternally = true;
        var restoreTarget = restoreFocus ? anchor : null;
        var restoreHost = hostWindow;
        try
        {
            detailView?.SnapshotPopup.Close();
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

    private void FocusContent()
    {
        if (cardRoot is null) return;
        detailView?.FocusFirst();
        if (!cardRoot.IsKeyboardFocusWithin)
        {
            cardRoot.Focus();
        }
    }

    private CustomPopupPlacement[] PlacePopup(Size popupSize, Size targetSize, Point offset)
    {
        if (anchor is not { } target || PresentationSource.FromVisual(target) is null)
            return [new CustomPopupPlacement(new Point(0, 0), PopupPrimaryAxis.Horizontal)];

        var dpi = VisualTreeHelper.GetDpi(target);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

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

    private void OnCardPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || !sessionActive) return;
        if (detailView?.SnapshotPopup.DismissAndFocus() != true) Close(restoreFocus: true);
        args.Handled = true;
    }

    private void OnAnchorVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is false && sessionActive)
            Close(restoreFocus: false);
    }

    private void OnOwnerGroupPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!sessionActive || ownerGroup is null) return;
        AttachMembersCollection(ownerGroup.Members as INotifyCollectionChanged);
        CheckCurrentMemberMembership();
    }

    private void OnGroupMembersChanged(object? sender, NotifyCollectionChangedEventArgs args) =>
        CheckCurrentMemberMembership();

    private void CheckCurrentMemberMembership()
    {
        if (!sessionActive || ownerGroup is null || member is null) return;
        if (wasInGroupMembers && ownerGroup.FindCurrentMember(member) is null)
        {
            Close(restoreFocus: false);
            return;
        }
        detailContext?.RefreshCanRemove();
    }

    private void AttachMembersCollection(INotifyCollectionChanged? next)
    {
        if (ReferenceEquals(observedMembersCollection, next)) return;
        if (observedMembersCollection is not null)
            CollectionChangedEventManager.RemoveHandler(observedMembersCollection, OnGroupMembersChanged);
        observedMembersCollection = next;
        if (observedMembersCollection is not null)
            CollectionChangedEventManager.AddHandler(observedMembersCollection, OnGroupMembersChanged);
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
        if (args.ChangedButton == MouseButton.Left && member is { } current && IsToggleHit(source))
        {
            suppressedAnchorMember = current;
            suppressedAtUtc = DateTime.UtcNow;
        }
        Close(restoreFocus: false);
    }

    private bool IsToggleHit(DependencyObject? source)
    {
        if (anchor is { } target && IsWithin(target, source)) return true;
        if (toggleRegion is not { } region || !IsWithin(region, source)) return false;
        for (var current = source; current is not null && !ReferenceEquals(current, region); current = GetTreeParent(current))
        {
            if (current is ButtonBase) return false;
        }
        return true;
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
        if (sessionActive) CleanupActive();
    }

    private void CleanupActive()
    {
        if (!sessionActive) return;
        sessionActive = false;
        sessionGeneration++;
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

        if (ownerGroup is not null)
            PropertyChangedEventManager.RemoveHandler(ownerGroup, OnOwnerGroupPropertyChanged, nameof(GroupViewModel.Members));
        AttachMembersCollection(null);

        if (popupFrame is not null)
        {
            popupFrame.PreviewKeyDown -= OnCardPreviewKeyDown;
        }

        if (cardRoot is not null)
        {
            cardRoot.IsKeyboardFocusWithinChanged -= OnContentKeyboardFocusWithinChanged;
        }

        popup.Child = null;
        popup.PlacementTarget = null;
        popup.CustomPopupPlacementCallback = null;

        detailView = null;
        detailContext = null;
        popupFrame = null;
        cardRoot = null;
        anchor = null;
        toggleRegion = null;
        member = null;
        wasInGroupMembers = false;
        ownerGroup = null;
        hostWindow = null;

        Closed?.Invoke();
    }

    private bool IsInsideContentOrOwnedMenu(DependencyObject? node)
    {
        if (cardRoot is null || node is null) return false;
        if (detailView?.SnapshotPopup.Current is { IsOpen: true, Child: { } child } && IsWithin(child, node)) return true;
        if (IsWithin(cardRoot, node)) return true;

        for (var current = node; current is not null; current = GetTreeParent(current))
        {
            if (current is ContextMenu { PlacementTarget: DependencyObject target } && IsWithin(cardRoot, target))
                return true;
        }
        return false;
    }

    private static bool IsSameMember(MemberViewModel? left, MemberViewModel? right)
    {
        if (ReferenceEquals(left, right)) return left is not null;
        if (left is null || right is null) return false;
        if (left.MembershipId is { } leftMembership && right.MembershipId is { } rightMembership)
            return leftMembership == rightMembership;
        if (left.AgentId is { } leftAgent && right.AgentId is { } rightAgent)
            return leftAgent == rightAgent;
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

    private sealed class MemberDetailPopupContext : ObservableObject
    {
        private readonly GroupViewModel? group;
        private readonly Action<bool> closePopup;
        private readonly ICommand? hostEditCommand;
        private string? detailError;
        private bool removing;

        public MemberDetailPopupContext(MemberViewModel detailMember, GroupViewModel? group, object? chatHost, Action<bool> closePopup)
        {
            DetailMember = detailMember;
            this.group = group;
            this.closePopup = closePopup;
            hostEditCommand = ResolveEditCommand(chatHost);

            OpenContextFriendEditorCommand = new RelayCommand(
                parameter =>
                {
                    var target = parameter ?? DetailMember;
                    if (hostEditCommand?.CanExecute(target) != true) return;
                    closePopup(false);
                    hostEditCommand.Execute(target);
                },
                parameter => hostEditCommand?.CanExecute(parameter ?? DetailMember) == true);

            RemoveFromGroupCommand = new RelayCommand(
                parameter =>
                {
                    var target = parameter as MemberViewModel ?? DetailMember;
                    if (!CanRemove(target) || removing) return;
                    _ = RemoveMemberAsync(target);
                },
                parameter => !removing && CanRemove(parameter as MemberViewModel ?? DetailMember));
        }

        public MemberViewModel DetailMember { get; }

        public GroupViewModel? DetailGroup => group;

        public ICommand OpenContextFriendEditorCommand { get; }

        public ICommand RemoveFromGroupCommand { get; }

        public bool CanRemoveDetailMember => CanRemove(DetailMember);

        public string? DetailError
        {
            get => detailError;
            private set => SetProperty(ref detailError, value);
        }

        public void RefreshCanRemove()
        {
            OnPropertyChanged(nameof(CanRemoveDetailMember));
            CommandManager.InvalidateRequerySuggested();
        }

        private bool CanRemove(MemberViewModel? candidate)
        {
            if (candidate is null || group is null || group.IsBranchView) return false;
            return group.CanRemoveMember(candidate);
        }

        private async Task RemoveMemberAsync(MemberViewModel target)
        {
            if (group is null) return;
            removing = true;
            DetailError = null;
            CommandManager.InvalidateRequerySuggested();
            try
            {
                var error = await group.RemoveMemberAsync(target);
                DetailError = error;
                if (error is null)
                {
                    closePopup(false);
                }
            }
            finally
            {
                removing = false;
                RefreshCanRemove();
            }
        }

        private static ICommand? ResolveEditCommand(object? host) => host switch
        {
            MainWindowViewModel main => main.OpenContextFriendEditorCommand,
            ChatWindowViewModel chat => chat.OpenContextFriendEditorCommand,
            { } other => TypeDescriptor.GetProperties(other)[nameof(MainWindowViewModel.OpenContextFriendEditorCommand)]?.GetValue(other) as ICommand,
            _ => null
        };
    }
}
