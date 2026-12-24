using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// One branch window per conversation (shared by the main window and its pop-out, like the status window). While it
/// is open the list stays fresh; closing it drops a pending, unconfirmed switch.
/// </summary>
public partial class ConversationBranchesWindow : Window
{
    private static readonly Dictionary<ConversationBranchesViewModel, ConversationBranchesWindow> windows = [];

    public ConversationBranchesViewModel Model { get; }

    private ConversationBranchesWindow(ConversationBranchesViewModel model, string conversationName, Window? owner)
    {
        InitializeComponent();
        Model = model;
        DataContext = model;
        BranchList.ItemsSource = new System.Windows.Data.ListCollectionView(model.Branches)
        {
            Filter = item => item is ConversationBranchItemViewModel { IsSideQuestion: false }
        };
        ConversationName.Text = conversationName;
        Title = conversationName + Loc.T("Branch.0198");
        if (owner is not null) { Owner = owner; ShowActivated = owner.ShowActivated; }
        // Deleting (one row or the selected ones) asks in a popup window over this one (2026-11-06 user rule).
        model.Confirm = request => Shell.ConfirmWindow.AskAsync(this, request);
        Closed += (_, _) =>
        {
            windows.Remove(model);
            model.IsWindowOpen = false;
            model.Confirm = null;
        };
        PreviewKeyDown += OnWindowKeyDown;
    }

    protected override void OnClosing(CancelEventArgs args)
    {
        base.OnClosing(args);
        if (!args.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    public static ConversationBranchesWindow Open(ConversationBranchesViewModel model, string conversationName, Window? owner)
    {
        if (windows.TryGetValue(model, out var existing))
        {
            OwnedWindowFocus.ActivateAndFocus(existing, owner);
            return existing;
        }

        var window = new ConversationBranchesWindow(model, conversationName, owner);
        windows.Add(model, window);
        model.IsWindowOpen = true;
        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, owner);
        return window;
    }

    /// <summary>Closes the window of this conversation, if any (e.g. the chat view switched to another conversation).</summary>
    public static void CloseFor(ConversationBranchesViewModel? model, Window? owner)
    {
        if (model is not null && windows.TryGetValue(model, out var window) && (owner is null || ReferenceEquals(window.Owner, owner))) window.Close();
    }

    /// <summary>Esc cancels a rename, or closes the window; an already-sent switch continues.</summary>
    private void OnWindowKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        args.Handled = true;
        if (Model.Branches.FirstOrDefault(item => item.IsEditing) is { } editing) { Model.CancelRenameCommand.Execute(editing); return; }
        if (Model.IsSelecting) { if (!Model.IsBusy) Model.IsSelecting = false; return; }
        Close();
    }

    /// <summary>Enter saves the title — never while an IME composition owns the key (ImeProcessed).</summary>
    private void OnTitleKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || args.ImeProcessedKey != Key.None || sender is not FrameworkElement { DataContext: ConversationBranchItemViewModel item }) return;
        args.Handled = true;
        if (Model.SaveRenameCommand.CanExecute(item)) Model.SaveRenameCommand.Execute(item);
    }

    private void OnListsSizeChanged(object sender, SizeChangedEventArgs args) => ArrangeLists();

    private void OnMembersVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => ArrangeLists();

    private void ArrangeLists()
    {
        // Keep room for the row actions and the member status. At narrow widths each list scrolls in its own row.
        var split = MemberScroll.IsVisible && Lists.ActualWidth >= 700;
        DockPanel.SetDock(BranchCard, split ? Dock.Left : Dock.Top);
        BranchCard.Width = split ? Lists.ActualWidth * 0.56 : double.NaN;
        BranchCard.MaxHeight = !split && MemberScroll.IsVisible ? Lists.ActualHeight * 0.6 : double.PositiveInfinity;
        MemberScroll.Margin = split ? new Thickness(16, 0, 0, 0) : new Thickness(0, 12, 0, 0);
    }

    private void OnMemberGridSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.WidthChanged && sender is UniformGrid grid)
            grid.Columns = args.NewSize.Width >= 428 ? 2 : 1;
    }

    private void OnMemberRowMenuOpened(object sender, RoutedEventArgs args)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: BranchMemberStatusViewModel row } } menu)
            return;
        if (Model.FindMember(row.MembershipId) is { } member)
        {
            Members.MemberMenu.Build(menu, Model.Group, member, Model.Group.OpenMemberCommand);
            return;
        }
        menu.Items.Clear();
        menu.IsOpen = false;
    }

    private void OnEditorVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is true && sender is TextBox box)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { box.Focus(); box.SelectAll(); });
    }
}
