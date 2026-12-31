using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Views.Shell;

/// <summary>One main-window surface. The directory and the shared editor keep their own team scopes.</summary>
public partial class FriendsPopup : UserControl
{
    private readonly MainWindow owner;
    private readonly MainWindowViewModel shell;
    private bool narrow;
    private bool showDetails;
    private bool refreshing;
    private Guid? selected;
    private Action? onDiscard;
    private IInputElement? returnFocus;
    private bool HasEdits => shell.EditFriend.HasProfileEdits || shell.FriendModelSettings.HasDraft;

    internal FriendsPopup(MainWindow owner, MainWindowViewModel viewModel)
    {
        this.owner = owner;
        shell = viewModel;
        InitializeComponent();
        DirectoryView.EditRequested += Select;
        Editor.ReceiverSettings.PairingRequested += OpenPairing;
        PairingCard.CloseRequested += (_, _) => ClosePairing();
        ResizeEdges.BoundsCommitted += (_, _) => RememberBounds();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    internal bool HasDirectory { get; private set; }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        shell.EditFriend.PropertyChanged += OnDraftChanged;
        shell.FriendModelSettings.PropertyChanged += OnDraftChanged;
        shell.FriendReceivers.PropertyChanged += OnReceiverChanged;
        RestoreBounds();
        Sync();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusFirst);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        shell.EditFriend.PropertyChanged -= OnDraftChanged;
        shell.FriendModelSettings.PropertyChanged -= OnDraftChanged;
        shell.FriendReceivers.PropertyChanged -= OnReceiverChanged;
    }

    private void OpenPairing(ReceiverPairingViewModel pairing)
    {
        if (PairingCard.DataContext is null)
        {
            PairingCard.DataContext = pairing;
            pairing.PropertyChanged += OnPairingChanged;
            Workspace.IsEnabled = false;
            PairingLayer.Visibility = Visibility.Visible;
        }
        PairingCard.FocusFirst();
    }

    // A theme swap can unload and reload the visual tree. The editor owns the
    // pairing lifetime and disposes it when closing or changing friends.
    private void OnPairingChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is ReceiverPairingViewModel { IsDisposed: true }) ClosePairing();
    }

    private void ClosePairing()
    {
        if (PairingCard.DataContext is not ReceiverPairingViewModel pairing ||
            (!pairing.IsDisposed && pairing.IsBusy)) return;
        pairing.PropertyChanged -= OnPairingChanged;
        PairingLayer.Visibility = Visibility.Collapsed;
        PairingCard.DataContext = null;
        Workspace.IsEnabled = true;
        if (pairing.IsDisposed) return;
        _ = shell.FriendReceivers.PairingClosedAsync(pairing);
        if (Editor.ReceiverSettings.OpenPairingButton.IsVisible)
            Editor.ReceiverSettings.OpenPairingButton.Focus();
    }

    private void OnReceiverChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!refreshing && args.PropertyName == nameof(FriendReceiversViewModel.IsLoading) && !shell.FriendReceivers.IsLoading)
            Editor.ReceiverSettings.ContentCard.MinHeight = 0;
    }

    private void OnDraftChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!IsLoaded || refreshing) return;
        if (args.PropertyName == nameof(FriendModelSettingsViewModel.IsLoading) && !shell.FriendModelSettings.IsLoading)
            Editor.ModelSettings.ContentCard.MinHeight = 0;
        Editor.HasChanges = HasEdits;
        if (args.PropertyName == nameof(shell.EditFriend.IsBusy) && !shell.EditFriend.IsBusy && !shell.IsEditFriendOpen)
            Sync();
    }

    private void OnPaneSizeChanged(object sender, SizeChangedEventArgs args)
    {
        Panes.Clip = new RectangleGeometry(new Rect(args.NewSize), 22, 22);
        var compact = args.NewSize.Width < 816;
        if (narrow == compact) return;
        narrow = compact;
        if (narrow) showDetails = shell.IsEditFriendOpen && (HasEdits || shell.EditFriend.IsExtraPromptExpanded);
        Sync();
    }

    private Point? dragOffset;
    private Point dragStart;

    private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs args) => RestoreBounds();

    private void RestoreBounds()
    {
        if (Workspace.ActualWidth <= 0 || Workspace.ActualHeight <= 0) return;
        var saved = ShellLayoutStore.Shared?.Current.FriendsPopup;
        var wide = shell.IsFriendsOpen && !owner.HasDetachedFriendEditor;
        var width = wide && Workspace.ActualWidth >= 816 ? 948 : 596;
        Card.MinWidth = Math.Min(400, Workspace.ActualWidth);
        Card.MinHeight = Math.Min(376, Workspace.ActualHeight);
        Card.Width = Math.Clamp(saved?.Width ?? width, Card.MinWidth, Workspace.ActualWidth);
        Card.Height = Math.Clamp(saved?.Height ?? 616, Card.MinHeight, Workspace.ActualHeight);
        var freeX = Workspace.ActualWidth - Card.Width;
        var freeY = Workspace.ActualHeight - Card.Height;
        MoveCard(new Point(saved?.Left ?? freeX / 2, saved?.Top ?? freeY / 2));
    }

    private void MoveCard(Point origin)
    {
        Canvas.SetLeft(Card, Math.Clamp(origin.X, 0, Math.Max(0, Workspace.ActualWidth - Card.Width)));
        Canvas.SetTop(Card, Math.Clamp(origin.Y, 0, Math.Max(0, Workspace.ActualHeight - Card.Height)));
    }

    private void RememberBounds()
    {
        var bounds = new ShellLayoutStore.PopupBounds(Canvas.GetLeft(Card), Canvas.GetTop(Card), Card.Width, Card.Height);
        _ = ShellLayoutStore.Shared?.UpdateAsync(state => state with { FriendsPopup = bounds });
    }

    private void OnHeaderDown(object sender, MouseButtonEventArgs args)
    {
        args.Handled = BeginHeaderDrag(args.GetPosition(Card));
    }

    internal bool BeginHeaderDrag(Point point)
    {
        if (point.Y >= 66 || shell.EditFriend.IsExtraPromptExpanded || !Card.CaptureMouse()) return false;
        dragStart = new Point(Canvas.GetLeft(Card), Canvas.GetTop(Card));
        dragOffset = point;
        return true;
    }

    private void OnHeaderMove(object sender, MouseEventArgs args)
    {
        if (dragOffset is null) return;
        DragHeader(args.GetPosition(Workspace), args.LeftButton == MouseButtonState.Released);
        args.Handled = true;
    }

    private void OnHeaderUp(object sender, MouseButtonEventArgs args)
    {
        if (dragOffset is null) return;
        DragHeader(args.GetPosition(Workspace), true);
        args.Handled = true;
    }

    private void OnCaptureLost(object sender, MouseEventArgs args)
    {
        if (args.OriginalSource == Card) dragOffset = null;
    }

    internal void DragHeader(Point pointer, bool finished)
    {
        if (dragOffset is not { } offset) return;
        MoveCard(new Point(pointer.X - offset.X, pointer.Y - offset.Y));
        if (!finished) return;
        dragOffset = null;
        Card.ReleaseMouseCapture();
        if (dragStart != new Point(Canvas.GetLeft(Card), Canvas.GetTop(Card))) RememberBounds();
    }

    internal void Sync()
    {
        if (refreshing || !IsLoaded) return;
        HasDirectory = shell.IsFriendsOpen;
        if (shell.IsEditFriendOpen) selected = shell.EditFriend.AgentId;
        else if (!shell.EditFriend.IsBusy) showDetails = false;

        // A detached chat can already own the singleton editor. Never reparent or retarget its draft.
        var split = HasDirectory && !narrow && !owner.HasDetachedFriendEditor;
        var list = HasDirectory && (owner.HasDetachedFriendEditor || !narrow || !showDetails);
        var edit = split || !list;
        DirectoryColumn.Width = list ? new GridLength(372, GridUnitType.Star) : new GridLength(0);
        EditorColumn.Width = edit ? new GridLength(628, GridUnitType.Star) : new GridLength(0);
        DirectoryPane.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        EditorPane.Visibility = edit ? Visibility.Visible : Visibility.Collapsed;
        Divider.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        DirectoryClose.Visibility = split ? Visibility.Collapsed : Visibility.Visible;
        Editor.ShowBackButton = HasDirectory && narrow;

        // PropertyChanged is raised before cleanup of the old form finishes. Defer loading its successor.
        if (split && !shell.IsEditFriendOpen && !shell.IsDeleteConfirmOpen && !shell.EditFriend.IsBusy)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, EnsureSelection);
        Editor.Visibility = shell.IsEditFriendOpen ? Visibility.Visible : Visibility.Collapsed;
        EmptyEditor.Visibility = shell.IsEditFriendOpen ? Visibility.Collapsed : Visibility.Visible;
        DirectoryView.EditingId = shell.IsEditFriendOpen ? selected : null;
        Editor.HasChanges = shell.IsEditFriendOpen && HasEdits;
        if (IsKeyboardFocusWithin && Keyboard.FocusedElement is UIElement { IsVisible: false })
            Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusFirst);
    }

    private void EnsureSelection()
    {
        if (!IsLoaded || !shell.IsFriendsOpen || narrow || owner.HasDetachedFriendEditor || shell.IsEditFriendOpen || shell.IsDeleteConfirmOpen || shell.EditFriend.IsBusy) return;
        var items = shell.FriendsDialogFriends;
        var friend = items.FirstOrDefault(item => item.AgentId == selected)
            ?? items.FirstOrDefault(item => item.AgentId == shell.SelectedFriend?.AgentId)
            ?? items.FirstOrDefault(item => shell.OpenContextFriendEditorCommand.CanExecute(item));
        if (friend is not null && shell.OpenContextFriendEditorCommand.CanExecute(friend))
            shell.OpenContextFriendEditorCommand.Execute(friend);
    }

    private void Select(MemberViewModel friend, bool focusName)
    {
        if (owner.HasDetachedFriendEditor)
        {
            shell.OpenContextFriendEditorCommand.Execute(friend);
            return;
        }
        if (shell.EditFriend.IsExtraPromptExpanded) { Editor.FocusFirst(); return; }
        if (!shell.IsEditFriendOpen || shell.EditFriend.AgentId != friend.AgentId)
        {
            if (shell.IsEditFriendOpen && HasEdits)
            {
                ConfirmDiscard(() => SwitchTo(friend, focusName));
                return;
            }
            SwitchTo(friend, focusName);
            return;
        }
        showDetails = true;
        Sync();
        if (focusName || narrow) Editor.FocusFirst();
    }

    private void SwitchTo(MemberViewModel friend, bool focusName)
    {
        if (!shell.OpenContextFriendEditorCommand.CanExecute(friend) || !shell.CloseEditFriendCommand.CanExecute(null)) return;
        refreshing = true;
        try
        {
            // Hold the two independently loaded slots while the previous friend's data is cleared.
            // Never leave another friend's controls actionable during the read.
            shell.SwitchFriendEditor(friend);
            Editor.ModelSettings.ContentCard.MinHeight = shell.FriendModelSettings.IsLoading ? Editor.ModelSettings.ContentCard.ActualHeight : 0;
            Editor.ReceiverSettings.ContentCard.MinHeight = shell.FriendReceivers.IsLoading ? Editor.ReceiverSettings.ContentCard.ActualHeight : 0;
            showDetails = shell.IsEditFriendOpen;
        }
        finally { refreshing = false; }
        Sync();
        if (focusName || narrow) Editor.FocusFirst();
    }

    private void ConfirmDiscard(Action action)
    {
        returnFocus = Keyboard.FocusedElement;
        onDiscard = action;
        Discard.Visibility = Visibility.Visible;
        Card.IsEnabled = false;
        Keep.Focus();
    }

    private void OnKeep(object? sender, EventArgs args)
    {
        onDiscard = null;
        Discard.Visibility = Visibility.Collapsed;
        Card.IsEnabled = true;
        if (returnFocus is UIElement { IsVisible: true } target) target.Focus();
        else FocusFirst();
        returnFocus = null;
    }

    private void OnDiscard(object sender, RoutedEventArgs args)
    {
        var action = onDiscard;
        OnKeep(sender, args);
        action?.Invoke();
    }

    private void OnReset(object? sender, EventArgs args)
    {
        var friend = shell.FriendsDialogFriends.FirstOrDefault(item => item.AgentId == shell.EditFriend.AgentId);
        if (friend is not null) ConfirmDiscard(() => SwitchTo(friend, true));
    }

    private void OnBack(object? sender, EventArgs args)
    {
        showDetails = false;
        Sync();
        DirectoryView.FocusFirst();
    }

    internal void FocusFirst()
    {
        if (!IsVisible) return;
        if (PairingLayer.IsVisible) PairingCard.FocusFirst();
        else if (AddPopup.IsVisible) AddPopup.FocusFirst();
        else if (Discard.IsVisible) Keep.Focus();
        else if (DirectoryPane.IsVisible) DirectoryView.FocusFirst();
        else Editor.FocusFirst();
    }

    internal void Search()
    {
        if (!HasDirectory || PairingLayer.IsVisible || AddPopup.IsVisible || Discard.IsVisible || shell.EditFriend.IsExtraPromptExpanded) return;
        if (!DirectoryPane.IsVisible) OnBack(this, EventArgs.Empty);
        DirectoryView.StartSearch();
    }

    internal void Escape()
    {
        if (PairingLayer.IsVisible) ClosePairing();
        else if (AddPopup.IsVisible) AddPopup.Dismiss();
        else if (Discard.IsVisible) OnKeep(this, EventArgs.Empty);
        else if (Editor.IsVisible && Editor.TryHandleEscape()) return;
        else if (DirectoryPane.IsVisible && DirectoryView.CloseSubform()) return;
        else if (HasDirectory && narrow && showDetails) OnBack(this, EventArgs.Empty);
        else OnClose(this, EventArgs.Empty);
    }

    private void OnClose(object? sender, EventArgs args)
    {
        if (shell.IsFriendsOpen && !shell.CloseFriendsCommand.CanExecute(null)) return;
        if (shell.IsEditFriendOpen && !owner.HasDetachedFriendEditor)
        {
            if (!shell.CloseEditFriendCommand.CanExecute(null)) return;
            shell.CloseEditFriendCommand.Execute(null);
        }
        if (shell.IsFriendsOpen) shell.CloseFriendsCommand.Execute(null);
    }
}
