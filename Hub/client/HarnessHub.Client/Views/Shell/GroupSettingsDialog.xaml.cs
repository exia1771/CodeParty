using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using Microsoft.Win32;

namespace HarnessHub.Client.Views.Shell;

public partial class GroupSettingsDialog : PopupSurface
{
    private const double SplitWidth = 708;
    private readonly PopupPaneSplit split;
    private MainWindowViewModel? shell;
    private GroupSettingsViewModel? form;
    private ContextMenu? memberMenu;
    private IInputElement? returnFocus;
    private Action? afterDiscard;
    private bool showMembers;

    internal PopupCardPlacement Placement { get; }
    internal Action<Window>? ApplyTitleBar { get; init; }

    public GroupSettingsDialog()
    {
        InitializeComponent();
        Motion.AttachDialog(Discard, DiscardDialog);
        split = new PopupPaneSplit(Panes, "group-management", .35, 234, 400);
        var layout = new PopupCardLayout(new Size(341, 330),
            () => Workspace.ActualWidth >= SplitWidth ? new Size(954, 548) : new Size(544, 704),
            () => ShellLayoutStore.Shared?.Current.GroupManagementPopup,
            bounds => _ = ShellLayoutStore.Shared?.UpdateAsync(state => state with { GroupManagementPopup = bounds }));
        Placement = new PopupCardPlacement(this, Workspace, Card, layout, MembersMove, ProfileMove);
        Placement.EnableResetOnDoubleClick();
        PreviewKeyDown += OnDialogKeyDown;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    internal void Open(Window owner, MainWindowViewModel model)
    {
        DataContext = model;
        ShowSurface(owner);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusFirst);
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        shell = DataContext as MainWindowViewModel;
        if (shell is not null) shell.AllSettings.DecisionApiEnabledChanged += UpdateRules;
        form = Panes.DataContext as GroupSettingsViewModel;
        if (form is not null) form.PropertyChanged += OnDraftChanged;
        ArrangePanes();
        UpdateDraft();
        UpdateRules();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (memberMenu is not null) memberMenu.IsOpen = false;
        memberMenu = null;
        if (shell is not null) shell.AllSettings.DecisionApiEnabledChanged -= UpdateRules;
        if (form is not null) form.PropertyChanged -= OnDraftChanged;
        shell = null;
        form = null;
        RulesHost.Content = null;
    }

    private void UpdateRules()
    {
        RulesHost.Content = form?.Conversation is { ProjectId: not null } group && shell?.CreateDecisionProjectRules(group) is { } rules
            ? new Decisions.DecisionProjectRulesPanel(rules, ApplyTitleBar)
            : null;
    }

    public void FocusFirst()
    {
        if (!IsVisible || !IsEnabled) return;
        if (Discard.IsVisible) Keep.Focus();
        else if (SearchField.IsVisible) SearchText.Focus();
        else if (!ProfilePane.IsVisible) SearchButton.Focus();
        else if (!NameBox.IsEnabled) CloseButton.Focus();
        else
        {
            NameBox.Focus();
            NameBox.SelectAll();
        }
    }

    private void OnPaneSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var width = args.NewSize.Width;
        Panes.Clip = new RectangleGeometry(new Rect(args.NewSize), 22, 22);
        var compact = width < SplitWidth;
        if (compact && MembersPane.IsKeyboardFocusWithin) showMembers = true;
        var slim = width < 836;
        var pad = compact ? 16 : slim ? 18 : 26;
        MembersHeader.Height = ProfileHeader.Height = new GridLength(compact ? 58 : 66);
        MembersHeading.Margin = ProfileHeading.Margin = new Thickness(pad, 0, pad - 5, 0);
        ProfileBody.Margin = new Thickness(pad, compact ? 14 : 24, pad, 0);
        MemberTools.Margin = slim ? new Thickness(16, 11, 13, 7) : new Thickness(23, 14, 19, 7);
        MemberScroll.Padding = slim ? new Thickness(9, 2, 9, 12) : new Thickness(14, 2, 14, 12);
        Recent.Margin = new Thickness(slim ? 13 : 20, 0, slim ? 13 : 20, 0);
        Avatar.Size = compact ? 59 : 70;
        PickAvatarButton.Margin = new Thickness(0, 0, compact ? 13 : 18, 0);
        AvatarNote.Margin = new Thickness(width < 421 ? 0 : compact ? 74 : 90, 8, 0, 0);
        ArrangePanes();
    }

    private void ArrangePanes()
    {
        var group = form?.ShowsPolicies == true;
        var compact = Panes.ActualWidth < SplitWidth;
        if (!compact || !group) showMembers = false;
        var list = group && (!compact || showMembers);
        var profile = !showMembers;
        split.Apply(list, profile);
        MembersPane.Visibility = Visible(list);
        ProfilePane.Visibility = Visible(profile);
        BackButton.Visibility = MemberBar.Visibility = Visible(compact && group);
        ProfileTitle.Visibility = Visible(!compact);
        CompactTitle.Visibility = Visible(compact);
        Recent.Visibility = Visible(!compact && Panes.ActualHeight >= 445);
        CompactRecent.Visibility = Visible(group && Recent.Visibility != Visibility.Visible);
    }

    private static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private void OnShowMembers(object sender, RoutedEventArgs args)
    {
        showMembers = true;
        ArrangePanes();
        if (SearchField.IsVisible) SearchText.Focus();
        else SearchButton.Focus();
    }

    private void OnBack(object sender, RoutedEventArgs args)
    {
        EndSearch();
        showMembers = false;
        ArrangePanes();
        ShowMembersButton.Focus();
    }

    private void OnMemberMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: MemberViewModel member } } menu) return;
        if (form is not { Group.ProjectId: not null, Conversation: { } conversation } || !MemberList.Items.Contains(member))
        {
            menu.IsOpen = false;
            return;
        }
        // A detached branch uses the project's roster, but its own workspace and receiver actions.
        memberMenu = menu;
        Members.MemberMenu.Build(menu, conversation, member, shell?.OpenMemberCommand ?? conversation.OpenMemberCommand);
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs args)
    {
        var query = SearchText.Text.Trim();
        MemberList.Items.Filter = query.Length == 0 ? null : item => item is MemberViewModel friend
            && (friend.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || friend.Role.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || friend.HarnessText.Contains(query, StringComparison.CurrentCultureIgnoreCase));
        MemberScroll.ScrollToTop();
    }

    private void OnFind(object sender, RoutedEventArgs args)
    {
        if (form?.ShowsPolicies != true) return;
        if (!MembersPane.IsVisible) OnShowMembers(sender, args);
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

    private void OnClear(object sender, RoutedEventArgs args) => EndSearch();

    private bool EndSearch()
    {
        if (SearchField.Visibility != Visibility.Visible) return false;
        SearchField.BeginAnimation(WidthProperty, null);
        SearchText.Clear();
        SearchField.Visibility = Visibility.Collapsed;
        Heading.Visibility = Visibility.Visible;
        SearchButton.Focus();
        return true;
    }

    private bool HasChanges => form?.Group is { ProjectId: not null } group && form.BuildUpdateCommand(group)
        is not { Name: null, Repository: null, IdleCloseMinutes: null, AvatarRef: null };

    private void OnDraftChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(GroupSettingsViewModel.ShowsPolicies)) ArrangePanes();
        UpdateDraft();
    }

    private void UpdateDraft()
    {
        var editable = form?.Group?.ProjectId is not null;
        var ready = form is { IsBusy: false, IsImporting: false };
        SaveButton.Visibility = Visible(editable);
        CloseButton.IsEnabled = ready;
        ResetButton.Visibility = Visible(HasChanges);
        ResetButton.IsEnabled = ready;
        NameError.Visibility = Visible(editable && string.IsNullOrWhiteSpace(form?.Name));
        IdentityFields.IsEnabled = AvatarNote.IsEnabled = FolderChangeButton.IsEnabled = Policy.IsEnabled = editable && ready;
        DeleteArea.Visibility = Visible(editable && form?.ShowsPolicies == true);
        DeleteArea.IsEnabled = InviteButton.IsEnabled = CompactInviteButton.IsEnabled = editable && ready;
    }

    private void OnReset(object sender, RoutedEventArgs args)
    {
        if (form is not { Conversation: { } conversation, IsBusy: false, IsImporting: false } || !HasChanges) return;
        form.Load(conversation);
        FocusFirst();
    }

    private void OnClose(object sender, RoutedEventArgs args) => RequestClose();

    internal void RequestClose(Action? then = null)
    {
        if (shell?.CloseGroupSettingsCommand.CanExecute(null) != true) return;
        if (!HasChanges)
        {
            shell.CloseGroupSettingsCommand.Execute(null);
            then?.Invoke();
            return;
        }
        afterDiscard = then;
        returnFocus = Keyboard.FocusedElement;
        Discard.Visibility = Visibility.Visible;
        Workspace.IsEnabled = false;
        Keep.Focus();
    }

    private void OnKeep(object sender, RoutedEventArgs args)
    {
        afterDiscard = null;
        Discard.Visibility = Visibility.Collapsed;
        Workspace.IsEnabled = true;
        if (returnFocus is UIElement { IsVisible: true, IsEnabled: true } target) target.Focus();
        else FocusFirst();
        returnFocus = null;
    }

    private void OnDiscard(object sender, RoutedEventArgs args)
    {
        if (shell?.CloseGroupSettingsCommand.CanExecute(null) != true) return;
        var then = afterDiscard;
        afterDiscard = null;
        shell.CloseGroupSettingsCommand.Execute(null);
        then?.Invoke();
    }

    private void OnDialogKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            args.Handled = true;
            if (Placement.TryCancel() || split.TryCancel()) return;
            if (Discard.IsVisible) OnKeep(sender, args);
            else if (IdleClosePicker.IsDropDownOpen) IdleClosePicker.IsDropDownOpen = false;
            else if (EndSearch()) return;
            else if (showMembers) OnBack(sender, args);
            else OnClose(sender, args);
            return;
        }
        if (Discard.IsVisible || args.ImeProcessedKey != Key.None) return;
        if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            args.Handled = true;
            OnFind(sender, args);
        }
        else if (args.Key == Key.Enter && (Keyboard.Modifiers == ModifierKeys.Control
            || (Keyboard.Modifiers == ModifierKeys.None && NameBox.IsKeyboardFocused)))
        {
            args.Handled = true;
            if (showMembers) OnBack(sender, args);
            else if (form is { Group.ProjectId: not null } && form.SubmitCommand.CanExecute(null))
                form.SubmitCommand.Execute(null);
            else if (NameError.IsVisible) NameBox.Focus();
        }
    }

    private async void OnPickAvatar(object sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainWindowViewModel { GroupSettings: { Group.ProjectId: not null, CanPickAvatar: true, IsBusy: false, IsImporting: false } form })
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = Loc.T("Settings.0522"),
            Filter = Loc.T("Member.0610"),
            Multiselect = false,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        await form.PickAvatarAsync(dialog.FileName);
        PickAvatarButton.Focus();
    }

    private void OnRecover(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: WorkspaceFailureRow row } &&
            DataContext is MainWindowViewModel { GroupSettings.Conversation: { ProjectId: not null } group } main)
        {
            row.OpenPrimaryRecovery(Window.GetWindow(this), () => IsLoaded && main.GroupSettings.Conversation == group
                && group.WorkspaceFailures.Contains(row));
        }
    }

    private async void OnChooseFolder(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MainWindowViewModel { GroupSettings: { Conversation: { ProjectId: not null, ViewedFolderLockReason: null } group } form }) return;
        var branch = group.ViewedWorkspaceBranch;
        var picker = new OpenFolderDialog
        {
            Title = Loc.T(branch is null ? "Work.0193" : "Work.0191"),
            Multiselect = false
        };
        var initial = group.Resources.IsRemote ? null : branch is null ? form.Folder : group.ResourceFolder;
        if (System.IO.Directory.Exists(initial)) picker.InitialDirectory = initial;
        if (picker.ShowDialog(Window.GetWindow(this)) != true || !IsLoaded || form.Conversation != group
            || branch != group.ViewedWorkspaceBranch || group.ViewedFolderLockReason is not null) return;
        if (branch is null)
            form.Folder = picker.FolderName;
        else if (group.WorkspaceSessions is { CanChangeFolder: true } workspace)
            await workspace.ChangeFolderAsync(picker.FolderName);
    }
}
