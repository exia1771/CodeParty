using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Client.Views.Chat;
using Microsoft.Win32;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Overview;

public partial class OverviewPanel : UserControl
{
    /// <summary>Use floating glass backdrop when hosted in a standalone dialog window.</summary>
    public static readonly DependencyProperty IsFloatingProperty = DependencyProperty.Register(
        nameof(IsFloating), typeof(bool), typeof(OverviewPanel), new PropertyMetadata(false));

    private bool storeAssignedExplicitly;
    private ConversationWorkViewModel? watchedWork;
    private INotifyPropertyChanged? observedTileHost;
    private bool hasOverflowCutout;
    private Rect cachedHostBounds;
    private Rect cachedOverflowBounds;

    public OverviewPanel()
    {
        InitializeComponent();
        WorkspaceFilesTile.HeaderElement = FolderSection;
        FriendsList.ConfigureOverviewTile();
        FriendsList.CloseRequested += () => HideTile(host => host.HideMembersTile());
        IsVisibleChanged += OnVisibleChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += (_, _) => SyncFriendsHost();
        GroupHost.DataContextChanged += (_, _) => UpdateWorkWatch();
    }

    /// <summary>Host window owning this overlay so hidden-tiles search reveal can resolve priority and owner.</summary>
    public Window? HostWindow
    {
        get => FriendsList.FallbackHostWindow;
        set => FriendsList.FallbackHostWindow = value;
    }

    /// <summary>Callback to show the floating tiles overlay before switching the member tile to 「后台任务」.</summary>
    public Action? EnsureHostVisible
    {
        get => FriendsList.EnsureHostVisible;
        set => FriendsList.EnsureHostVisible = value;
    }

    /// <summary>Conversation-scoped message jump callback forwarded to subagent activity windows.</summary>
    public Func<GroupViewModel, Guid, CancellationToken, Task>? NavigateToMessage
    {
        get => FriendsList.NavigateToMessage;
        set => FriendsList.NavigateToMessage = value;
    }

    /// <summary>
    /// Raised when the overlay tiles are hidden while keyboard focus was inside them (e.g. in the floating
    /// friend list). The host moves focus back to its chat composer so keyboard focus is not stranded.
    /// </summary>
    public event EventHandler? FocusStranded;

    public bool IsFloating
    {
        get => (bool)GetValue(IsFloatingProperty);
        set => SetValue(IsFloatingProperty, value);
    }

    /// <summary>
    /// Independent tile layout store (<c>overview-tiles.json</c>). When left unset in the running app,
    /// <see cref="OverviewTileLayoutStore.Shared"/> is attached on load; tests can inject a temp-dir store.
    /// </summary>
    public OverviewTileLayoutStore? TileLayoutStore
    {
        get => Tiles.Store;
        set
        {
            storeAssignedExplicitly = true;
            Tiles.Store = value;
        }
    }

    public void FocusFirst() => MoveFocus(new TraversalRequest(FocusNavigationDirection.First));

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (!storeAssignedExplicitly && Tiles.Store is null && OverviewTileLayoutStore.Shared is { } shared)
        {
            Tiles.Store = shared;
        }

        SyncFriendsHost();
        FriendsList.SetHostBackgroundAttachment(true);
        UpdateWorkWatch();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        ClearOverflowCutout();
        FriendsList.SetHostBackgroundAttachment(false);
        UpdateWorkWatch(forceRelease: true);
        if (!storeAssignedExplicitly)
        {
            Tiles.Store = null;
        }
    }

    private void SyncFriendsHost()
    {
        if (observedTileHost is not null)
        {
            PropertyChangedEventManager.RemoveHandler(observedTileHost, OnTileVisibilityChanged, nameof(IChatHost.IsWorkspaceTileVisible));
            PropertyChangedEventManager.RemoveHandler(observedTileHost, OnTileVisibilityChanged, nameof(IChatHost.IsMembersTileVisible));
        }
        observedTileHost = DataContext as INotifyPropertyChanged;
        if (observedTileHost is not null)
        {
            PropertyChangedEventManager.AddHandler(observedTileHost, OnTileVisibilityChanged, nameof(IChatHost.IsWorkspaceTileVisible));
            PropertyChangedEventManager.AddHandler(observedTileHost, OnTileVisibilityChanged, nameof(IChatHost.IsMembersTileVisible));
        }
        if (DataContext is IChatHost host) FriendsList.Host = host;
        SyncTileVisibility();
    }

    private void OnTileVisibilityChanged(object? sender, PropertyChangedEventArgs args) => SyncTileVisibility();

    private void SyncTileVisibility()
    {
        if (DataContext is IChatHost { ShowsTilesToggle: true } host)
        {
            var stranded = !host.IsWorkspaceTileVisible && WorkspaceFilesTile.IsKeyboardFocusWithin
                || !host.IsMembersTileVisible && FriendsTile.IsKeyboardFocusWithin;
            WorkspaceFilesTile.Visibility = host.IsWorkspaceTileVisible ? Visibility.Visible : Visibility.Collapsed;
            FriendsTile.Visibility = host.IsMembersTileVisible ? Visibility.Visible : Visibility.Collapsed;
            if (stranded) Dispatcher.BeginInvoke(DispatcherPriority.Input, () => FocusStranded?.Invoke(this, EventArgs.Empty));
        }
        else
        {
            WorkspaceFilesTile.Visibility = FriendsTile.Visibility = Visibility.Visible;
        }
    }

    private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is false) ClearOverflowCutout();
        UpdateWorkWatch();
        if (args.NewValue is not false || Keyboard.FocusedElement is not DependencyObject focused || !IsAncestorOf(focused)) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsVisible && Keyboard.FocusedElement is DependencyObject still && IsAncestorOf(still)) FocusStranded?.Invoke(this, EventArgs.Empty);
        });
    }

    /// <summary>
    /// Aligns the floating tiles overlay below <paramref name="chat"/>'s header while keeping its bottom edge
    /// at the window bottom so both tiles share the full draggable area (including over the composer).
    /// Only when a visible tile overlaps the compact +N button is that local button circle excluded.
    /// </summary>
    public void SyncChatOverlay(ChatView chat)
    {
        chat.BodyInsetRight = 0;
        var top = chat.IsVisible && chat.Header.IsVisible
            ? chat.Header.ActualHeight + chat.Header.Margin.Top + chat.Header.Margin.Bottom
            : 0;
        if (Math.Abs(Margin.Top - top) > 0.25 || Math.Abs(Margin.Bottom) > 0.25)
        {
            Margin = new Thickness(0, top, 0, 0);
        }

        UpdateOverflowCutout(chat);
    }

    private void UpdateOverflowCutout(ChatView chat)
    {
        if (!IsVisible || ActualWidth <= 0 || ActualHeight <= 0
            || !chat.TryGetExposedActivityOverflowBounds(this, out var overflowBounds))
        {
            ClearOverflowCutout();
            return;
        }

        var hostBounds = new Rect(0, 0, ActualWidth, ActualHeight);
        if (!hostBounds.IntersectsWith(overflowBounds)
            || (!OverlapsTile(WorkspaceFilesTile, overflowBounds) && !OverlapsTile(FriendsTile, overflowBounds)))
        {
            ClearOverflowCutout();
            return;
        }

        if (hasOverflowCutout
            && CloseRect(cachedHostBounds, hostBounds)
            && CloseRect(cachedOverflowBounds, overflowBounds))
        {
            return;
        }

        // Inflate the outer rect so tile drop shadows and outer resize thumbs are never trimmed when cutting out +N.
        var outerRect = Rect.Inflate(hostBounds, 48, 48);
        var radiusX = overflowBounds.Width / 2;
        var radiusY = overflowBounds.Height / 2;
        var center = new Point(overflowBounds.X + radiusX, overflowBounds.Y + radiusY);
        var cutout = new CombinedGeometry(
            GeometryCombineMode.Exclude,
            new RectangleGeometry(outerRect),
            new EllipseGeometry(center, radiusX, radiusY));
        cutout.Freeze();
        Clip = cutout;
        hasOverflowCutout = true;
        cachedHostBounds = hostBounds;
        cachedOverflowBounds = overflowBounds;
    }

    private bool OverlapsTile(FloatingTile tile, Rect targetInOverlay)
    {
        if (tile is not { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 }) return false;
        var bounds = tile.TransformToVisual(this).TransformBounds(new Rect(0, 0, tile.ActualWidth, tile.ActualHeight));
        // Account for the 4-DIP outer resize thumb overhang around each tile.
        return Rect.Inflate(bounds, 4, 4).IntersectsWith(targetInOverlay);
    }

    private void ClearOverflowCutout()
    {
        if (!hasOverflowCutout && Clip is null) return;
        Clip = null;
        hasOverflowCutout = false;
        cachedHostBounds = Rect.Empty;
        cachedOverflowBounds = Rect.Empty;
    }

    private static bool CloseRect(Rect a, Rect b) =>
        Math.Abs(a.X - b.X) <= 0.25
        && Math.Abs(a.Y - b.Y) <= 0.25
        && Math.Abs(a.Width - b.Width) <= 0.25
        && Math.Abs(a.Height - b.Height) <= 0.25;

    /// <summary>
    /// Keeps <see cref="GroupViewModel.Work"/> watched while the floating tiles overlay is visible, even when
    /// changed-files count is 0 (so <c>WorkView</c> is collapsed) and activity pills are disabled in <c>ChatView</c>.
    /// Releases the watch on conversation switch, overlay hide, or unload.
    /// </summary>
    private void UpdateWorkWatch(bool forceRelease = false)
    {
        var next = !forceRelease && IsLoaded && IsVisible && GroupHost.DataContext is GroupViewModel group ? group.Work : null;
        if (ReferenceEquals(watchedWork, next))
        {
            watchedWork?.SetWatched(this, true);
            return;
        }

        watchedWork?.SetWatched(this, false);
        watchedWork = next;
        watchedWork?.SetWatched(this, true);
    }

    /// <summary>The shared hover projection also used by the vertical chat member dock.</summary>
    public static MemberRuntimeCardViewModel BuildHoverCard(GroupViewModel group, MemberViewModel member, Guid agentId) =>
        new(member, member.ChatRuntime, ProjectOverviewViewModel.FromSessions(member.Name, group.Members, agentId), group.Work.FindPlan(agentId));

    private void OnHideWorkspaceTile(object sender, RoutedEventArgs args) => HideTile(host => host.HideWorkspaceTile());

    private void HideTile(Action<IChatHost> hide)
    {
        if (DataContext is not IChatHost host) return;
        hide(host);
    }

    private void OnOpenFolder(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton == MouseButton.Left && args.ClickCount == 2 &&
            sender is FrameworkElement { DataContext: GroupResourcesViewModel resources } &&
            resources.OpenFolderCommand.CanExecute(null))
        {
            resources.OpenFolderCommand.Execute(null);
        }
        // Preserve TextBox selection and Ctrl+C; an ordinary drag never opens the folder.
    }

    private void OnFolderStatusBadgeClick(object sender, MouseButtonEventArgs args)
    {
        if (args.ChangedButton == MouseButton.Left
            && sender is FrameworkElement { Tag: GroupViewModel { Resources: { TreeError: not null, RefreshTreeCommand: var refresh } } }
            && refresh.CanExecute(null))
        {
            refresh.Execute(null);
            args.Handled = true;
        }
    }

    private async void OnChooseFolder(object sender, RoutedEventArgs args)
    {
        // Main window or pop-out (2026-11-06): both hosts expose the shown group.
        if (DataContext is not IChatHost { SelectedGroup: { WorkspaceSessions: { CanChangeFolder: true } workspace } group })
            return;
        var branchId = group.Branches?.ViewedBranchId;
        var picker = new OpenFolderDialog
        {
            Title = group.ViewedWorkspaceBranch is not null ? Loc.T("Work.0191")
                : group.IsDirect ? Loc.T("Work.0192") : Loc.T("Work.0193"),
            Multiselect = false
        };
        var initial = group.Resources.IsRemote ? null
            : group.ResourceFolder ?? (group.ViewedWorkspacePath is null ? group.Repository : null);
        if (!string.IsNullOrWhiteSpace(initial) && System.IO.Directory.Exists(initial))
            picker.InitialDirectory = initial;
        if (picker.ShowDialog(Window.GetWindow(this)) == true && ReferenceEquals((DataContext as IChatHost)?.SelectedGroup, group)
            && group.Branches?.ViewedBranchId == branchId)
            await workspace.ChangeFolderAsync(picker.FolderName);
    }
}
