using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;

namespace HarnessHub.Client.Views.Shell;

/// <summary>
/// Persistent 72 px avatar rail. It owns identity selection, bottom actions, and the interactive
/// recent-branches hover card on group and direct avatars.
/// </summary>
public partial class GroupRail : UserControl
{
    internal static readonly TimeSpan HoverOpenDelay = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan HoverSwitchDelay = TimeSpan.FromMilliseconds(120);
    internal static readonly TimeSpan HoverCloseGrace = TimeSpan.FromMilliseconds(180);

    private readonly DispatcherTimer hoverOpenTimer;
    private readonly DispatcherTimer hoverCloseTimer;
    private FrameworkElement? pendingHoverTarget;
    private RailEntryViewModel? pendingHoverEntry;
    private FrameworkElement? activeHoverTarget;
    private RailEntryViewModel? activeHoverEntry;
    private GroupViewModel? preparedTipGroup;
    private bool isPointerInAnchor;
    private bool isPointerInPopup;
    private Window? observedWindow;

    public GroupRail()
    {
        InitializeComponent();
        hoverOpenTimer = new DispatcherTimer { Interval = HoverOpenDelay };
        hoverOpenTimer.Tick += OnHoverOpenTick;
        hoverCloseTimer = new DispatcherTimer { Interval = HoverCloseGrace };
        hoverCloseTimer.Tick += OnHoverCloseTick;

        RailList.KeyDown += OnRailListKeyDown;
        RailList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnRailScrollChanged), handledEventsToo: true);
        Loaded += OnRailLoaded;
        Unloaded += OnRailUnloaded;
        IsVisibleChanged += OnRailIsVisibleChanged;
        DataContextChanged += OnRailDataContextChanged;
    }

    internal Popup HoverPopup => RailHoverPopup;
    internal bool IsHoverCardOpen => RailHoverPopup.IsOpen;

    /// <summary>Closes any active hover card and cancels pending hover timers/reads.</summary>
    internal void CloseHoverCard(bool restoreFocus = false)
    {
        hoverOpenTimer.Stop();
        hoverCloseTimer.Stop();
        pendingHoverTarget = null;
        pendingHoverEntry = null;
        isPointerInAnchor = false;
        isPointerInPopup = false;

        var hadFocusInPopup = restoreFocus && RailHoverPopupRoot.IsKeyboardFocusWithin;
        var focusTarget = hadFocusInPopup ? FindParentListBoxItem(activeHoverTarget) : null;

        activeHoverTarget = null;
        activeHoverEntry = null;
        CancelPreparedTip();

        if (RailHoverPopup.IsOpen) RailHoverPopup.IsOpen = false;
        RailHoverPopup.DataContext = null;
        RailHoverPopup.PlacementTarget = null;

        if (hadFocusInPopup) focusTarget?.Focus();
    }

    /// <summary>Right-click opens the row menu without selecting or switching the open chat.</summary>
    private void OnRailItemRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        CloseHoverCard();
        e.Handled = true;
    }

    /// <summary>Left-click opens the identity; clicking the current identity again still re-opens it.</summary>
    private void OnRailItemClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        CloseHoverCard();
        if (sender is not ListBoxItem { DataContext: RailEntryViewModel entry }) return;
        if (DataContext is not MainWindowViewModel shell) return;
        // A newly selected row opens through SelectedRailEntry's binding. Re-clicking the selected
        // row needs an explicit open, but must not create a second request on every ordinary click.
        if (ReferenceEquals(RailList.SelectedItem, entry)) shell.OpenRailEntry(entry);
    }

    private void OnRailItemMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement target || target.DataContext is not RailEntryViewModel entry) return;

        hoverCloseTimer.Stop();
        isPointerInAnchor = true;

        if (RailHoverPopup.IsOpen && ReferenceEquals(activeHoverEntry, entry))
        {
            hoverOpenTimer.Stop();
            pendingHoverTarget = null;
            pendingHoverEntry = null;
            activeHoverTarget = target;
            PrepareEntryBranchTip(entry);
            return;
        }

        if (!ReferenceEquals(pendingHoverTarget, target) || !ReferenceEquals(pendingHoverEntry, entry))
        {
            pendingHoverTarget = target;
            pendingHoverEntry = entry;
            hoverOpenTimer.Interval = RailHoverPopup.IsOpen ? HoverSwitchDelay : HoverOpenDelay;
            hoverOpenTimer.Stop();
            hoverOpenTimer.Start();
        }
    }

    private void OnRailItemMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement target) return;

        if (ReferenceEquals(target, pendingHoverTarget))
        {
            hoverOpenTimer.Stop();
            pendingHoverTarget = null;
            pendingHoverEntry = null;
        }

        var pointerMovedToOtherPending = pendingHoverTarget is not null && !ReferenceEquals(pendingHoverTarget, target);
        if (!pointerMovedToOtherPending && (ReferenceEquals(target, activeHoverTarget) || pendingHoverTarget is null))
        {
            isPointerInAnchor = false;
        }

        if (RailHoverPopup.IsOpen)
        {
            if (!isPointerInAnchor && !isPointerInPopup)
            {
                hoverCloseTimer.Stop();
                hoverCloseTimer.Start();
            }
        }
        else if (!pointerMovedToOtherPending)
        {
            CancelPreparedTip();
        }
    }

    private void OnPopupMouseEnter(object sender, MouseEventArgs e)
    {
        isPointerInPopup = true;
        hoverCloseTimer.Stop();
        if (pendingHoverEntry is not null && !ReferenceEquals(pendingHoverEntry, activeHoverEntry))
        {
            hoverOpenTimer.Stop();
            pendingHoverTarget = null;
            pendingHoverEntry = null;
        }
    }

    private void OnPopupMouseLeave(object sender, MouseEventArgs e)
    {
        isPointerInPopup = false;
        if (!isPointerInAnchor && RailHoverPopup.IsOpen)
        {
            hoverCloseTimer.Stop();
            hoverCloseTimer.Start();
        }
    }

    private void OnHoverOpenTick(object? sender, EventArgs e)
    {
        hoverOpenTimer.Stop();
        if (pendingHoverTarget is not { } target || pendingHoverEntry is not { } entry) return;
        if (!isPointerInAnchor && !isPointerInPopup)
        {
            pendingHoverTarget = null;
            pendingHoverEntry = null;
            return;
        }
        if (PresentationSource.FromVisual(target) is null || !target.IsVisible)
        {
            pendingHoverTarget = null;
            pendingHoverEntry = null;
            return;
        }

        OpenHoverCard(target, entry);
    }

    private void OnHoverCloseTick(object? sender, EventArgs e)
    {
        hoverCloseTimer.Stop();
        if (!isPointerInAnchor && !isPointerInPopup) CloseHoverCard();
    }

    private void OpenHoverCard(FrameworkElement target, RailEntryViewModel entry)
    {
        hoverOpenTimer.Stop();
        hoverCloseTimer.Stop();
        pendingHoverTarget = null;
        pendingHoverEntry = null;

        if (!ReferenceEquals(activeHoverEntry?.Conversation, entry.Conversation)) CancelPreparedTip();

        activeHoverTarget = target;
        activeHoverEntry = entry;
        RailHoverPopup.PlacementTarget = target;
        RailHoverPopup.DataContext = entry;
        PrepareEntryBranchTip(entry);
        RailHoverPopup.IsOpen = true;
    }

    private void PrepareEntryBranchTip(RailEntryViewModel entry)
    {
        if (DataContext is not MainWindowViewModel shell || entry.Conversation is not { } group)
        {
            CancelPreparedTip();
            return;
        }

        preparedTipGroup = group;
        shell.PrepareRailBranchTip(group);
    }

    private void CancelPreparedTip()
    {
        if (preparedTipGroup is { } group && DataContext is MainWindowViewModel shell)
        {
            shell.CancelRailBranchTip(group);
        }
        preparedTipGroup = null;
    }

    private void OnHoverBranchClick(object sender, RoutedEventArgs e) => OpenHoverBranch(sender, e, popOut: false);

    private void OnHoverBranchPopOut(object sender, RoutedEventArgs e) => OpenHoverBranch(sender, e, popOut: true);

    private void OpenHoverBranch(object sender, RoutedEventArgs e, bool popOut)
    {
        var entry = activeHoverEntry ?? RailHoverPopup.DataContext as RailEntryViewModel;
        var item = (sender as FrameworkElement)?.DataContext as ConversationBranchItemViewModel;
        var group = entry?.Conversation;
        var shell = DataContext as MainWindowViewModel;
        CloseHoverCard();
        if (shell is not null && group is not null && item is not null)
        {
            if (popOut) shell.OpenRailBranchWindow(group, item);
            else shell.OpenRailBranch(group, item);
        }
        e.Handled = true;
    }

    private void OnHoverPopupPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        CloseHoverCard(restoreFocus: true);
        e.Handled = true;
    }

    private void OnRailHoverPopupClosed(object? sender, EventArgs e)
    {
        if (RailHoverPopup.IsOpen) return;
        hoverCloseTimer.Stop();
        isPointerInPopup = false;
        // Never cancel pendingHoverTarget / hoverOpenTimer here: Close() is queued asynchronously by WPF and may run after the pointer moved onto a new avatar.
        if (activeHoverEntry is not null || activeHoverTarget is not null || preparedTipGroup is not null)
        {
            activeHoverTarget = null;
            activeHoverEntry = null;
            CancelPreparedTip();
            RailHoverPopup.DataContext = null;
            RailHoverPopup.PlacementTarget = null;
        }
    }

    private void OnRailListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && RailHoverPopup.IsOpen)
        {
            CloseHoverCard(restoreFocus: true);
            e.Handled = true;
            return;
        }
        if (e.Key is not (Key.Enter or Key.Space)) return;
        CloseHoverCard();
        if (RailList.SelectedItem is not RailEntryViewModel entry || DataContext is not MainWindowViewModel shell) return;
        shell.OpenRailEntry(entry);
        e.Handled = true;
    }

    private void OnRailScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange == 0 && e.HorizontalChange == 0) return;
        if (RailHoverPopup.IsOpen || pendingHoverTarget is not null) CloseHoverCard();
    }

    private void OnRailLoaded(object sender, RoutedEventArgs e)
    {
        AttachWindow(Window.GetWindow(this));
    }

    private void OnRailUnloaded(object sender, RoutedEventArgs e)
    {
        AttachWindow(null);
        CloseHoverCard();
    }

    private void OnRailIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false) CloseHoverCard();
    }

    private void OnRailDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MainWindowViewModel oldShell && preparedTipGroup is { } group)
        {
            oldShell.CancelRailBranchTip(group);
            preparedTipGroup = null;
        }
        CloseHoverCard();
    }

    private void AttachWindow(Window? window)
    {
        if (ReferenceEquals(observedWindow, window)) return;
        if (observedWindow is not null)
        {
            observedWindow.Deactivated -= OnOwnerWindowDismiss;
            observedWindow.LocationChanged -= OnOwnerWindowDismiss;
            observedWindow.SizeChanged -= OnOwnerWindowDismiss;
            observedWindow.PreviewMouseDown -= OnOwnerWindowPreviewMouseDown;
        }
        observedWindow = window;
        if (observedWindow is not null)
        {
            observedWindow.Deactivated += OnOwnerWindowDismiss;
            observedWindow.LocationChanged += OnOwnerWindowDismiss;
            observedWindow.SizeChanged += OnOwnerWindowDismiss;
            observedWindow.PreviewMouseDown += OnOwnerWindowPreviewMouseDown;
        }
    }

    private void OnOwnerWindowDismiss(object? sender, EventArgs e) => CloseHoverCard();

    private void OnOwnerWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!RailHoverPopup.IsOpen) return;
        if (e.OriginalSource is DependencyObject source)
        {
            if (IsDescendantOf(source, activeHoverTarget) || IsDescendantOf(source, RailHoverPopupRoot)) return;
        }
        CloseHoverCard();
    }

    private static ListBoxItem? FindParentListBoxItem(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is ListBoxItem item) return item;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject? ancestor)
    {
        if (ancestor is null) return false;
        while (node is not null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }
}
