using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Shell;

public partial class InviteDialog : PopupSurface
{
    private const double SplitThreshold = 708;
    private readonly PopupPaneSplit split;
    private readonly DispatcherTimer noticeTimer = new() { Interval = TimeSpan.FromSeconds(2.3) };
    private InviteFriendsViewModel? form;
    private bool empty;
    private bool compact;
    private bool choosing;
    private bool refreshing;

    internal PopupCardPlacement Placement { get; }

    public InviteDialog()
    {
        InitializeComponent();
        Motion.AttachDialog(ConfirmPanel, OutsideRootConfirmationCard);
        ((CollectionViewSource)Resources["Selected"]).LiveFilteringProperties.Add(nameof(FriendChoice.IsSelected));
        ((INotifyCollectionChanged)WorkspaceList.Items).CollectionChanged += (_, _) => UpdateSelection();
        split = new PopupPaneSplit(Panes, "invite", .35, 234, 400);
        var layout = new PopupCardLayout(new Size(341, 280),
            () => empty ? new Size(462, 328) : Workspace.ActualWidth < SplitThreshold ? new Size(544, 704) : new Size(954, 584),
            () => empty ? ShellLayoutStore.Shared?.Current.InviteEmptyPopup : ShellLayoutStore.Shared?.Current.InviteFriendsPopup,
            bounds => _ = ShellLayoutStore.Shared?.UpdateAsync(state => empty
                ? state with { InviteEmptyPopup = bounds }
                : state with { InviteFriendsPopup = bounds }));
        Placement = new PopupCardPlacement(this, Workspace, Card, layout, LeftMove, RightMove, EmptyMove);
        Placement.EnableResetOnDoubleClick();
        noticeTimer.Tick += (_, _) => HideNotice();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    internal void Open(Window owner, MainWindowViewModel model)
    {
        empty = !model.InviteFriends.HasChoices;
        DataContext = model;
        ShowSurface(owner);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusFirst);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        form = Card.DataContext as InviteFriendsViewModel;
        if (form is not null) form.PropertyChanged += OnFormChanged;
        UpdateMode();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (form is not null) form.PropertyChanged -= OnFormChanged;
        form = null;
        HideNotice();
    }

    private void OnFormChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(InviteFriendsViewModel.HasChoices)) UpdateMode();
        if (e.PropertyName == nameof(InviteFriendsViewModel.Error)) HideNotice();
    }

    private void UpdateMode()
    {
        // Offer replaces the collection during a refresh. Wait for its final HasChoices
        // notification before switching between the two independently saved card sizes.
        if (form is null) return;
        if (empty != !form.HasChoices)
        {
            split.TryCancel();
            empty = !form.HasChoices;
            choosing = false;
            EndSearch();
            Placement.Restore();
            LayoutPanes();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusFirst);
        }
        UpdateSelection();
    }

    private void OnPaneSize(object sender, SizeChangedEventArgs e)
    {
        Panes.Clip = new RectangleGeometry(new Rect(e.NewSize), 22, 22);
        var small = e.NewSize.Width < SplitThreshold;
        if (small != compact)
        {
            compact = small;
            choosing = compact && RosterPane.IsKeyboardFocusWithin;
        }
        LayoutPanes();
    }

    private void LayoutPanes()
    {
        var roster = !compact || choosing;
        var details = !compact || !choosing;
        split.Apply(roster, details);
        RosterPane.Visibility = roster ? Visibility.Visible : Visibility.Collapsed;
        FormPane.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        ChooseButton.Visibility = DoneChoosing.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        if (IsLoaded && Keyboard.FocusedElement is UIElement { IsVisible: false } target && IsAncestorOf(target))
            Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusFirst);
    }

    private void OnFormSize(object sender, SizeChangedEventArgs e)
    {
        var pad = e.NewSize.Width < 530 ? 16 : 26;
        HeadingBar.Margin = new Thickness(pad, 0, pad - 5, 0);
        Body.Margin = new Thickness(pad, compact ? 14 : 22, pad, 20);
        ContextFooter.Margin = new Thickness(pad, 0, pad, 0);
        SubmitText.Visibility = e.NewSize.Width < 420 ? Visibility.Collapsed : Visibility.Visible;
    }

    public void FocusFirst()
    {
        if (!IsVisible || !IsEnabled) return;
        if (ConfirmPanel.IsVisible) CancelOutside.Focus();
        else if (empty) EmptyRefresh.Focus();
        else if (SearchFrame.IsVisible) SearchBox.Focus();
        else if (RosterPane.IsVisible) SearchButton.Focus();
        else ChooseButton.Focus();
    }

    private void OnConfirmationChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        HideNotice();
        if (!IsVisible) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsVisible || !IsEnabled) return;
            if (ConfirmPanel.IsVisible) CancelOutside.Focus();
            else if (!InviteSubmitButton.Focus()) FocusFirst();
        });
    }

    private static ComboBox? OpenPicker() => Keyboard.FocusedElement switch
    {
        ComboBox { IsDropDownOpen: true } combo => combo,
        ComboBoxItem item when ItemsControl.ItemsControlFromItemContainer(item) is ComboBox { IsDropDownOpen: true } combo => combo,
        _ => null
    };

    internal void Escape()
    {
        if (split.TryCancel() || Placement.TryCancel()) return;
        if (OpenPicker() is { } combo) { combo.IsDropDownOpen = false; return; }
        if (form is not { IsBusy: false }) return;
        if (form.HasPendingOutsideRootConfirmation) form.ClearOutsideRootConfirmation();
        else if (SearchFrame.IsVisible) EndSearch();
        else if (choosing) OnDone(this, new RoutedEventArgs());
        else if (DataContext is MainWindowViewModel main && main.CloseInviteCommand.CanExecute(null))
            main.CloseInviteCommand.Execute(null);
    }

    private void OnPreviewKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (!e.IsRepeat) Escape();
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control || e.Key is not (Key.F or Key.Enter)) return;
        e.Handled = true;
        if (e.IsRepeat || form is not { IsBusy: false, HasChoices: true, HasPendingOutsideRootConfirmation: false }) return;
        if (OpenPicker() is { } combo) { combo.IsDropDownOpen = false; return; }
        if (e.Key == Key.F) Search();
        else if (choosing) OnDone(sender, e);
        else if (!refreshing && form.SubmitCommand.CanExecute(null)) form.SubmitCommand.Execute(null);
    }

    private void OnChooseFriends(object sender, RoutedEventArgs e)
    {
        if (SearchFrame.IsVisible) EndSearch();
        choosing = compact;
        LayoutPanes();
        if (compact) SearchButton.Focus();
        else FriendChoicesList.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void OnDone(object sender, RoutedEventArgs e)
    {
        EndSearch();
        choosing = false;
        LayoutPanes();
        ChooseButton.Focus();
    }

    private void OnFind(object sender, RoutedEventArgs e) => Search();

    internal void Search()
    {
        if (form is not { IsBusy: false, HasChoices: true, HasPendingOutsideRootConfirmation: false }) return;
        if (compact && !choosing) OnChooseFriends(this, new RoutedEventArgs());
        if (SearchFrame.Visibility != Visibility.Visible)
        {
            Heading.Visibility = Visibility.Hidden;
            SearchFrame.Visibility = Visibility.Visible;
            if (!Motion.IsReduced && SearchSlot.ActualWidth > 32)
                SearchFrame.BeginAnimation(WidthProperty, new DoubleAnimation(32, SearchSlot.ActualWidth, Motion.Expand)
                    { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop });
        }
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void OnClearSearch(object sender, RoutedEventArgs e) => EndSearch();

    private void EndSearch()
    {
        if (SearchFrame.Visibility != Visibility.Visible) return;
        SearchBox.Clear();
        SearchFrame.BeginAnimation(WidthProperty, null);
        SearchFrame.Visibility = Visibility.Collapsed;
        Heading.Visibility = Visibility.Visible;
        if (SearchButton.IsVisible) SearchButton.Focus();
    }

    private void OnFilter(object sender, FilterEventArgs e)
    {
        var query = SearchBox?.Text.Trim();
        if (string.IsNullOrEmpty(query) || e.Item is not FriendChoice row) return;
        bool Match(string? value) => value?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true;
        e.Accepted = Match(row.Friend.Name) || row.Connectors.Any(c => Match(c.DeviceName) || Match(c.Label)
            || Match(c.Connector.HarnessName) || Match(c.Connector.HarnessVersion) || Match(c.LocationBadge));
    }

    private void OnSelected(object sender, FilterEventArgs e) => e.Accepted = e.Item is FriendChoice { IsSelected: true };

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        ((CollectionViewSource)Resources["Roster"]).View?.Refresh();
        RosterScroll.ScrollToTop();
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var visible = FriendChoicesList.Items;
        ToggleAll.IsEnabled = visible.Count > 0;
        var clear = visible.Count > 0 && visible.Cast<FriendChoice>().All(row => row.IsSelected);
        AllGlyph.Kind = clear ? "ClearSelection" : "SelectAll";
        var action = Loc.T(clear ? "Shell.CreateGroup.None" : "Shell.CreateGroup.All");
        ToggleAll.ToolTip = action;
        AutomationProperties.SetName(ToggleAll, action);
        AvatarPreview.ItemsSource = WorkspaceList.Items.Cast<FriendChoice>().Take(4).Select(row => row.Friend).ToArray();
    }

    private void OnToggleAll(object sender, RoutedEventArgs e)
    {
        var rows = FriendChoicesList.Items.Cast<FriendChoice>().ToArray();
        var select = rows.Any(row => !row.IsSelected);
        foreach (var row in rows) row.IsSelected = select;
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
    {
        if (refreshing || !IsOpen || DataContext is not MainWindowViewModel main || !main.RefreshInviteCommand.CanExecute(null)) return;
        var key = main.InviteFriends.Key;
        var wasEmpty = empty;
        var fallback = empty ? EmptyCancelButton : choosing ? DoneChoosing : CancelButton;
        if (sender is Button { IsKeyboardFocused: true }) fallback.Focus();
        HideNotice();
        SetRefreshing(true);
        try { await main.RefreshInviteAsync(); }
        finally { SetRefreshing(false); }
        if (!IsOpen || main.InviteFriends.Key != key || !main.IsInviteOpen || form is null) return;
        if (wasEmpty == empty && fallback.IsKeyboardFocused && sender is Button { IsVisible: true } button) button.Focus();
        if (!string.IsNullOrEmpty(form.Error)) return;
        RefreshText.Text = empty ? Loc.T("Shell.Invite.RefreshedEmpty") : Loc.F("Shell.Invite.Refreshed", form.Choices.Count);
        RefreshNotice.Visibility = Visibility.Visible;
        noticeTimer.Start();
    }

    private void SetRefreshing(bool value)
    {
        refreshing = value;
        RefreshButton.IsEnabled = EmptyRefresh.IsEnabled = InviteSubmitButton.IsEnabled = !value;
        WorkMotion.SetSpin(RefreshIcon, value);
        WorkMotion.SetSpin(EmptyRefreshIcon, value);
    }

    private void HideNotice()
    {
        noticeTimer.Stop();
        RefreshNotice.Visibility = Visibility.Collapsed;
    }
}
