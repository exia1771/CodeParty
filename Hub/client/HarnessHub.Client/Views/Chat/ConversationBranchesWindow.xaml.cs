using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Shell;

namespace HarnessHub.Client.Views.Chat;

/// <summary>The main chat and its pop-out share a manager. A pinned chat owns a separate model.</summary>
public partial class ConversationBranchesWindow : PopupSurface
{
    private static readonly Dictionary<ConversationBranchesViewModel, ConversationBranchesWindow> windows = [];
    private readonly ListCollectionView rows;
    private ContextMenu? memberMenu;
    private bool compact;
    private bool showDetails;
    private Guid? shown;

    public ConversationBranchesViewModel Model { get; }
    internal PopupCardPlacement Placement { get; }
    private readonly PopupPaneSplit paneSplit;

    private ConversationBranchesWindow(ConversationBranchesViewModel model)
    {
        Model = model;
        InitializeComponent();
        paneSplit = new PopupPaneSplit(Panes, "branch_manager", .372, 264, 440);
        BranchCard.SizeChanged += (_, _) => UpdatePaneSpacing();
        DetailsPane.SizeChanged += (_, _) => UpdatePaneSpacing();
        DataContext = model;
        rows = new ListCollectionView(model.Branches)
        {
            Filter = Matches,
            LiveFilteringProperties = { nameof(ConversationBranchItemViewModel.Title) },
            IsLiveFiltering = true
        };
        BranchList.ItemsSource = rows;
        UpdateCloneButton();
        var layout = new PopupCardLayout(new Size(350, 336),
            () => new Size(Math.Clamp(ActualWidth * .786, 1020, 1160), 634),
            () => ShellLayoutStore.Shared?.Current.BranchManagerPopup,
            bounds => _ = ShellLayoutStore.Shared?.UpdateAsync(state => state with { BranchManagerPopup = bounds }));
        Placement = new PopupCardPlacement(this, Workspace, Card, layout, BranchMove, DetailsMove);
        Placement.EnableResetOnDoubleClick();

        Model.Confirm = AskDeleteAsync;
        Model.PropertyChanged += OnModelChanged;
        Model.Group.PropertyChanged += OnGroupChanged;
        PreviewKeyDown += OnWindowKeyDown;
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusFirst);
        Closed += (_, _) =>
        {
            windows.Remove(model);
            CancelForms();
            CloseMemberMenu();
            Model.PropertyChanged -= OnModelChanged;
            Model.Group.PropertyChanged -= OnGroupChanged;
            Model.IsWindowOpen = false;
            Model.Confirm = null;
            BranchList.ItemsSource = null;
            rows.DetachFromSourceCollection();
        };
    }

    public static ConversationBranchesWindow Open(ConversationBranchesViewModel model, string conversationName, Window? owner)
    {
        if (!windows.TryGetValue(model, out var window))
        {
            window = new ConversationBranchesWindow(model);
            windows.Add(model, window);
            model.IsWindowOpen = true;
        }
        window.ConversationName.Text = conversationName;
        window.ShowSurface(owner);
        return window;
    }

    public static void CloseFor(ConversationBranchesViewModel? model, Window? owner)
    {
        if (model is not null && windows.TryGetValue(model, out var window)
            && (owner is null || ReferenceEquals(window.Owner, owner))) window.Close();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(Model.PreviewBranch) or nameof(Model.ViewedBranchId) or nameof(Model.IsSelecting))) return;
        UpdateCloneButton();
        if (!InViewedBranch || shown != Model.PreviewBranch?.BranchId) CloseMemberMenu();
        if (args.PropertyName == nameof(Model.IsSelecting))
        {
            if (Model.IsSelecting)
            {
                // Keep the selection toolbar reachable if the owner narrows during selection.
                showDetails = false;
                ArrangePanes();
                EndSearch();
            }
            Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusFirst);
        }
        if (shown == Model.PreviewBranch?.BranchId) return;
        shown = Model.PreviewBranch?.BranchId;
        MemberScroll.ScrollToTop();
        if (shown is null) ShowList();
    }

    private void OnPaneSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var width = args.NewSize.Width;
        Panes.Clip = new RectangleGeometry(new Rect(args.NewSize), 22, 22);
        compact = width < 758;
        ArrangePanes();
        UpdatePaneSpacing();
        if (Keyboard.FocusedElement is UIElement { IsVisible: false })
            Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusFirst);
    }

    private void UpdatePaneSpacing()
    {
        var slimList = compact || BranchCard.ActualWidth < 344;
        var slim = compact || DetailsPane.ActualWidth < 580;
        var tiny = (compact ? Panes.ActualWidth : DetailsPane.ActualWidth) < 485;
        var pad = tiny ? 14 : slim ? 17 : 26;
        BranchHeader.Height = DetailsHeader.Height = new GridLength(tiny ? 57 : slim ? 60 : 66);
        BranchHeaderContent.Margin = new Thickness(tiny ? 14 : slimList ? 17 : 26, 0, slimList ? 13 : 20, 0);
        DetailsHeaderContent.Margin = new Thickness(compact ? 10 : pad, 0, tiny ? 9 : slim ? 13 : 20, 0);
        Details.Margin = new Thickness(pad, tiny ? 16 : 22, pad, 24);
        Toolbar.Margin = slimList ? new Thickness(18, 7, 12, 4) : new Thickness(24, 7, 19, 4);
        BranchList.Margin = slimList ? new Thickness(9, 1, 9, 12) : new Thickness(14, 1, 14, 12);
        ConversationName.Visibility = slimList ? Visibility.Collapsed : Visibility.Visible;
        PreviewTag.Visibility = slim ? Visibility.Collapsed : Visibility.Visible;
        ViewedTag.Visibility = SwitchIcon.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        SwitchButton.Padding = tiny ? new Thickness(7, 4, 7, 4) : new Thickness(11, 5, 11, 5);
        SwitchButton.FontSize = tiny ? 12 : 13;
        SwitchLabel.MaxWidth = tiny ? 86 : double.PositiveInfinity;
        SwitchButton.Margin = tiny ? new Thickness(0) : new Thickness(8, 0, 0, 0);
        ActionDivider.Margin = slim ? new Thickness(4, 0, 4, 0) : new Thickness(12, 0, 10, 0);
        BranchTitle.FontSize = tiny ? 15 : 17;
    }

    private void ArrangePanes()
    {
        var list = !compact || !showDetails;
        var details = !compact || showDetails;
        paneSplit.Apply(list, details);
        BranchCard.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        DetailsPane.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = DirectoryClose.Visibility = ListFeedback.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FocusFirst()
    {
        if (!IsVisible || !IsEnabled || FormOpen
            || (IsKeyboardFocusWithin && Keyboard.FocusedElement is UIElement { IsVisible: true })) return;
        if (!BranchCard.IsVisible) BackButton.Focus();
        else if (Model.IsSelecting) SelectAllButton.Focus();
        else if (SearchField.IsVisible) SearchText.Focus();
        else
        {
            SearchButton.Focus();
            RevealPreview();
        }
    }

    private void OnClose(object sender, RoutedEventArgs args)
    {
        if (!FormOpen) Close();
    }

    private void OnBack(object sender, RoutedEventArgs args) => ShowList();

    private void ShowList()
    {
        showDetails = false;
        ArrangePanes();
        RevealPreview(focus: true);
    }

    private void RevealPreview(bool focus = false)
    {
        if (Model.PreviewBranch is { } item && rows.Contains(item)) Reveal(item, focus);
        else if (focus) FocusFirst();
    }

    private void Reveal(ConversationBranchItemViewModel item, bool focus)
    {
        BranchList.ScrollIntoView(item);
        if (!focus) return;
        BranchList.UpdateLayout();
        if (BranchList.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem container)
            container.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void OnPreview(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: ConversationBranchItemViewModel item })
            Preview(item, openDetails: true);
    }

    // A newly created branch must be reachable even if the old search excludes its name.
    internal void ShowPreview(ConversationBranchItemViewModel item)
    {
        EndSearch();
        Preview(item, openDetails: true);
    }

    private void Preview(ConversationBranchItemViewModel item, bool openDetails)
    {
        if (Model.IsSelecting || FormOpen || !rows.Contains(item)) return;
        Model.Preview(item);
        showDetails = openDetails;
        ArrangePanes();
        if (compact && showDetails) BackButton.Focus();
        else Reveal(item, focus: true);
    }

    private void OnSwitch(object sender, RoutedEventArgs args)
    {
        // The command runs after Click. Its successful completion removes the focused button.
        if (Model.IsPinned || Model.PreviewBranch is not { } target) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsVisible || !IsEnabled || FormOpen || Model.ViewedBranchId != target.BranchId) return;
            if (CloneButton.IsVisible) CloneButton.Focus();
            else if (RenameButton.IsEnabled) RenameButton.Focus();
            else CloseButton.Focus();
        });
    }

    private void OnCreate(object sender, RoutedEventArgs args)
    {
        if (Model.CanCreate && !Model.IsSelecting && !FormOpen) ShowCreateForm();
    }

    private void OnRename(object sender, RoutedEventArgs args)
    {
        if (Model.CanChange && !Model.IsSelecting && !FormOpen && Model.PreviewBranch is { IsSaving: false } item)
            ShowRenameForm(item);
    }

    private bool Matches(object item) => item is ConversationBranchItemViewModel { IsSideQuestion: false } branch
        && branch.Title.Contains(SearchText.Text.Trim(), StringComparison.CurrentCultureIgnoreCase);

    private void OnSearchChanged(object sender, TextChangedEventArgs args) => rows.Refresh();
    private void OnFind(object sender, RoutedEventArgs args) => StartSearch();
    private void OnClear(object sender, RoutedEventArgs args) => EndSearch();

    private void StartSearch()
    {
        if (Model.IsSelecting && Model.IsBusy) return;
        Model.IsSelecting = false;
        if (showDetails) ShowList();
        if (!SearchField.IsVisible)
        {
            Heading.Visibility = Visibility.Hidden;
            SearchField.Visibility = Visibility.Visible;
            if (!Motion.IsReduced && SearchSlot.ActualWidth > 32)
            {
                SearchField.BeginAnimation(WidthProperty, new DoubleAnimation(32, SearchSlot.ActualWidth, Motion.Expand)
                    { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop });
            }
        }
        SearchText.Focus();
        SearchText.SelectAll();
    }

    private bool EndSearch()
    {
        if (SearchField.Visibility != Visibility.Visible) return false;
        SearchField.BeginAnimation(WidthProperty, null);
        SearchText.Clear();
        SearchField.Visibility = Visibility.Collapsed;
        Heading.Visibility = Visibility.Visible;
        SearchButton.Focus();
        RevealPreview();
        return true;
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            args.Handled = true;
            if (args.IsRepeat || paneSplit.TryCancel() || Placement.TryCancel() || DismissForm()) return;
            if (Model.IsSelecting) { if (!Model.IsBusy) Model.IsSelecting = false; return; }
            if (compact && showDetails) { ShowList(); return; }
            if (!EndSearch()) Close();
            return;
        }
        if (FormOpen || args.ImeProcessedKey != Key.None) return;
        if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            args.Handled = true;
            StartSearch();
        }
        else if (SearchText.IsKeyboardFocused && args.Key is Key.Enter or Key.Down)
        {
            args.Handled = true;
            if (!rows.IsEmpty) Preview((ConversationBranchItemViewModel)rows.GetItemAt(0), args.Key == Key.Enter);
        }
        else if (BranchList.IsKeyboardFocusWithin && Keyboard.Modifiers == ModifierKeys.None
            && args.OriginalSource is FrameworkElement { DataContext: ConversationBranchItemViewModel item })
        {
            if (args.Key == Key.Delete && !Model.IsSelecting && Model.RequestDeleteCommand.CanExecute(item))
            {
                args.Handled = true;
                Model.RequestDeleteCommand.Execute(item);
            }
            else if (args.Key is Key.Up or Key.Down or Key.Home or Key.End)
            {
                args.Handled = true;
                NavigateRows(item, args.Key);
            }
        }
    }

    private void NavigateRows(ConversationBranchItemViewModel item, Key key)
    {
        var delta = key is Key.Up or Key.End ? -1 : 1;
        var index = key switch { Key.Home => -1, Key.End => rows.Count, _ => rows.IndexOf(item) };
        for (var count = 0; count < rows.Count; count++)
        {
            index = (index + rows.Count + delta) % rows.Count;
            var next = (ConversationBranchItemViewModel)rows.GetItemAt(index);
            if (!Model.IsSelecting) Preview(next, openDetails: false);
            else if (next.IsSelectable) Reveal(next, focus: true);
            else continue;
            break;
        }
    }

    // Member actions are scoped to the live chat. A branch preview only owns read-only projections.
    private bool InViewedBranch => !Model.IsSelecting && Model.Group.Branches == Model
        && Model.PreviewBranch is { } preview && preview.BranchId == Model.ViewedBranchId;

    private MemberViewModel? CloneSource() =>
        InViewedBranch ? Model.Group.Members.FirstOrDefault(Model.Group.CanCloneMember) : null;

    private void OnGroupChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(Model.Group.CanSend) or nameof(Model.Group.Members) or nameof(Model.Group.Branches))
            UpdateCloneButton();
    }

    private void UpdateCloneButton() =>
        CloneButton.Visibility = CloneSource() is null ? Visibility.Collapsed : Visibility.Visible;

    private void OnClone(object sender, RoutedEventArgs args)
    {
        if (!FormOpen && CloneSource() is { } member) CloneFriendWindow.Open(Owner, Model.Group, member);
    }

    private void OnActivityPreviewLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not MemberActivityView { Parent: Border preview } view) return;
        view.UseDetailLayout();
        // The shared row may retain the last finished operation. Only show work confirmed for this branch.
        Binding FromPreview(string property, string? converter = null) => new($"DataContext.{property}")
        {
            Source = preview,
            Converter = converter is null ? null : (IValueConverter)FindResource(converter)
        };
        view.StepButton.SetBinding(VisibilityProperty, FromPreview(nameof(BranchMemberActivity.HasStep), "VisibleWhen"));
        view.OverflowStateFallback.SetBinding(VisibilityProperty, FromPreview(nameof(BranchMemberActivity.HasStep), "CollapsedWhen"));
        view.CurrentSummary.SetBinding(VisibilityProperty, FromPreview(nameof(BranchMemberActivity.HasOperation), "VisibleWhen"));
        view.MemberStatusBar.SetBinding(DataContextProperty, FromPreview(nameof(BranchMemberActivity.Tools)));
    }

    private void CloseMemberMenu()
    {
        if (memberMenu is not null) memberMenu.IsOpen = false;
        memberMenu = null;
    }

    private void OnMemberRowMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: BranchMemberStatusViewModel row } } menu)
            return;
        if (InViewedBranch && Model.PreviewMembers.Contains(row)
            && Model.Group.FindCurrentMember(Model.FindMember(row.MembershipId)) is { } member)
        {
            memberMenu = menu;
            Members.MemberMenu.Build(menu, Model.Group, member, Model.Group.OpenMemberCommand, allowRemoval: false);
            return;
        }
        menu.Items.Clear();
        menu.IsOpen = false;
    }
}
