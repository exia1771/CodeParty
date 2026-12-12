using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Views.Chat;

namespace HarnessHub.Client.Views.Shell;

/// <summary>
/// Second-level rail content. It is a pure content host: no width, clipping or animation logic. Group rows show
/// branches and "新建会话" for groups and direct chats, with the same rows and the identity's header/profile action. Task conversations stay reachable in a
/// historical compatibility section.
/// </summary>
public partial class GroupRailDetails : UserControl
{
    /// <summary>The content StackPanel's top 2 + bottom 10 margins inside the viewport.</summary>
    private const double BranchListChrome = 12d;

    private MainWindowViewModel? observedShell;

    public GroupRailDetails()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Observe(DataContext as MainWindowViewModel);
            UpdateBranchCapacity();
        };
        DataContextChanged += (_, _) => Observe(DataContext as MainWindowViewModel);
        IsVisibleChanged += (_, eventArgs) =>
        {
            Group?.ResetRailExpansion();
            if (eventArgs.NewValue is true)
            {
                // The host becomes visible before its new size is arranged; measure after layout.
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => UpdateBranchCapacity());
            }
        };
        BranchItems.SizeChanged += (_, _) => UpdateBranchCapacity();
        DetailScroll.SizeChanged += (_, _) => UpdateBranchCapacity();
        DetailScroll.ScrollChanged += (_, args) =>
        {
            // SizeChanged can precede ScrollInfo publishing its new viewport.
            if (args.ViewportHeightChange != 0) UpdateBranchCapacity();
        };
    }

    private MainWindowViewModel? Shell => DataContext as MainWindowViewModel;
    private GroupViewModel? Group => Shell?.SelectedRailEntry?.Conversation;

    private void Observe(MainWindowViewModel? shell)
    {
        if (ReferenceEquals(observedShell, shell)) return;
        if (observedShell is not null) observedShell.PropertyChanged -= OnShellPropertyChanged;
        observedShell = shell;
        if (shell is not null) shell.PropertyChanged += OnShellPropertyChanged;
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is not (nameof(MainWindowViewModel.SelectedGroup) or nameof(MainWindowViewModel.SelectedRailEntry))) return;
        // A different identity starts from what its own viewport can show; 显示更多 is per opening, not remembered.
        Group?.ResetRailExpansion();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => UpdateBranchCapacity());
    }

    /// <summary>
    /// Use the measured row pitch so changing menu fonts also updates the visible branch count. Keep one row of
    /// room for 显示更多 when some rows are still hidden, so the button never pushes the list past the viewport.
    /// </summary>
    private void UpdateBranchCapacity()
    {
        if (Group is not { } group) return;
        var viewport = DetailScroll.ViewportHeight;
        if (viewport <= 0 || BranchItems.ItemContainerGenerator.ContainerFromIndex(0) is not FrameworkElement { ActualHeight: > 0 } first) return;
        var rows = (int)Math.Floor(Math.Max(0, viewport - BranchListChrome) / first.ActualHeight);
        group.SetRailVisibleCapacity(Math.Max(1, rows));
    }

    /// <summary>
    /// The group that owns a branch row. Rename is driven by the row, not by whatever the rail has selected:
    /// switching the second-level list can remove this row while it still has keyboard focus.
    /// </summary>
    private GroupViewModel? OwnerGroup(ConversationBranchItemViewModel item)
    {
        if (Shell is not { } shell) return null;
        foreach (var group in shell.Groups)
        {
            if (group.Branches?.Branches.Contains(item) == true) return group;
        }

        // A standalone rail read (the live list is not loaded) still belongs to the identity whose rows are shown.
        return shell.SelectedRailEntry?.Conversation is { } selected && selected.RailBranchesShown.Contains(item) ? selected : null;
    }

    private bool TryBranch(object sender, out MainWindowViewModel shell, out GroupViewModel group, out ConversationBranchItemViewModel item)
    {
        shell = null!;
        group = null!;
        item = null!;
        if (sender is not FrameworkElement { DataContext: ConversationBranchItemViewModel row } || Shell is not { } main) return false;
        if (OwnerGroup(row) is not { } owner) return false;
        shell = main;
        group = owner;
        item = row;
        return true;
    }

    private bool TryRenameTarget(object sender, out ConversationBranchesViewModel branches, out ConversationBranchItemViewModel item)
    {
        branches = null!;
        item = null!;
        if (sender is not TextBox { DataContext: ConversationBranchItemViewModel row } || OwnerGroup(row)?.Branches is not { } owner) return false;
        branches = owner;
        item = row;
        return true;
    }

    private void OnRailBranchClick(object sender, RoutedEventArgs e)
    {
        if (TryBranch(sender, out var shell, out var group, out var item)) shell.OpenRailBranch(group, item);
    }

    private void OnRailBranchPopOut(object sender, RoutedEventArgs e)
    {
        if (TryBranch(sender, out var shell, out var group, out var item)) shell.OpenRailBranchWindow(group, item);
    }

    private void OnRailBranchDelete(object sender, RoutedEventArgs e)
    {
        if (TryBranch(sender, out var shell, out var group, out var item)) shell.DeleteRailBranch(group, item, Confirm);
    }

    private void OnCollapseDetails(object sender, RoutedEventArgs e)
    {
        if (Shell is { } shell) shell.IsRailExpanded = false;
    }

    private async void OnCreateBranch(object sender, RoutedEventArgs e)
    {
        if (Group is not { } group || Shell is not { } shell) return;
        var created = await shell.CreateRailBranchAsync(group);
        FocusComposerAfterCreate(created, group);
    }

    /// <summary>Only a created branch in the conversation still selected after the await may take focus.</summary>
    internal void FocusComposerAfterCreate(bool created, GroupViewModel target)
    {
        if (!created || !ReferenceEquals(Shell?.SelectedRailEntry?.Conversation, target)) return;
        if (Window.GetWindow(this)?.FindName("ChatView") is ChatView chat) chat.FocusComposer();
    }

    /// <summary>Reveal one more batch of rows; the rest stays reachable by scrolling.</summary>
    private void OnShowMoreBranches(object sender, RoutedEventArgs e) => Group?.ShowMoreRailBranches();

    private void OnOpenDirect(object sender, RoutedEventArgs e)
    {
        if (Shell is { } shell && shell.SelectedRailEntry is { } entry) shell.OpenRailEntry(entry);
    }

    private void OnOpenTaskConversation(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: GroupViewModel group } && Shell is { } shell) shell.OpenConversation(group);
    }

    // ---- 分支树右键与重命名（沿用原 GroupRail 的行为） ----

    private void OnRailBranchMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement target } menu || !TryBranch(target, out var shell, out var group, out var item)) return;
        menu.Items.Clear();
        menu.Items.Add(MenuItemFor(Loc.T("Background.0051"), "Edit", () => shell.RenameRailBranch(group, item)));
        menu.Items.Add(MenuItemFor(Loc.T("Chat.0574"), "PopOut", () => shell.OpenRailBranchWindow(group, item)));
        menu.Items.Add(MenuItemFor(Loc.T("Shell.0204"), "Branch", () => shell.ForkRailBranch(group, item)));
        var delete = MenuItemFor(Loc.T("Shell.0205"), "Trash", () => shell.DeleteRailBranch(group, item, Confirm));
        delete.SetResourceReference(Control.ForegroundProperty, "Brush.Danger");
        menu.Items.Add(delete);
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItemFor(Loc.T("Chat.0707"), "Settings", () =>
            _ = shell.WithRailBranchesAsync(group, branches =>
            {
                Chat.ConversationBranchesWindow.Open(branches, group.Name, Window.GetWindow(this));
                return Task.CompletedTask;
            })));
    }

    private static MenuItem MenuItemFor(string header, string icon, Action action, bool enabled = true)
    {
        var menuItem = new MenuItem { Header = header, IsEnabled = enabled, Icon = new Controls.HubIcon { Kind = icon, Width = 14, Height = 14 } };
        menuItem.Click += (_, _) => action();
        return menuItem;
    }

    private Task<bool> Confirm(ConfirmRequest request) => ConfirmWindow.AskAsync(Window.GetWindow(this), request);

    private void OnRailRenameShown(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || sender is not TextBox box) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            box.Focus();
            box.SelectAll();
        });
    }

    private void OnRailRenameKeyDown(object sender, KeyEventArgs e)
    {
        if (!TryRenameTarget(sender, out var branches, out var item)) return;
        if (e.Key == Key.Enter)
        {
            if (e.ImeProcessedKey != Key.None) return;
            if (branches.SaveRenameCommand.CanExecute(item)) branches.SaveRenameCommand.Execute(item);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            branches.CancelRenameCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void OnRailRenameLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox { DataContext: ConversationBranchItemViewModel { IsEditing: true, IsSaving: false } item }
            && OwnerGroup(item)?.Branches is { } branches && branches.SaveRenameCommand.CanExecute(item))
        {
            branches.SaveRenameCommand.Execute(item);
        }
    }
}
