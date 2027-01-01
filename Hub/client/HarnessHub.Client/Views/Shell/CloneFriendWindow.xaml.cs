using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Branches;

namespace HarnessHub.Client.Views.Shell;

public partial class CloneFriendWindow : PopupSurface
{
    private readonly GroupViewModel group;
    private readonly ConversationBranchesViewModel branches;
    private readonly Guid? branch;
    private readonly Dictionary<Guid, CloneFriendViewModel> drafts = [];
    private CloneFriendViewModel Current => (CloneFriendViewModel)DataContext;
    private bool narrow;
    private bool showDirectory;

    internal PopupCardPlacement Placement { get; }
    private readonly PopupPaneSplit paneSplit;

    private CloneFriendWindow(GroupViewModel group, CloneFriendViewModel model)
    {
        this.group = group;
        branches = group.Branches!;
        branch = branches.ViewedBranchId;
        InitializeComponent();
        paneSplit = new PopupPaneSplit(Panes, "clone_friend", .372, 262, 438);
        EditorPane.SizeChanged += (_, _) => UpdateEditorSpacing();
        ModelSettings.RefreshButton.SetBinding(ToolTipProperty, new Binding("[Member.0583]") { Source = AppLocalization.Current });
        ModelSettings.RefreshButton.SetBinding(AutomationProperties.NameProperty, new Binding("[Member.0584]") { Source = AppLocalization.Current });
        var layout = new PopupCardLayout(new Size(350, 336),
            () => new Size(Math.Clamp(ActualWidth * .75, 962, 1080), 576),
            () => ShellLayoutStore.Shared?.Current.CloneFriendPopup,
            bounds => _ = ShellLayoutStore.Shared?.UpdateAsync(state => state with { CloneFriendPopup = bounds }));
        Placement = new PopupCardPlacement(this, Workspace, Card, layout, DirectoryMove, EditorMove);
        Placement.EnableResetOnDoubleClick();
        model.Group = group;
        drafts.Add(model.SourceMember.MembershipId!.Value, model);
        // The directory tracks the requested friend. The editor only receives complete drafts.
        EditorScroll.DataContext = model;
        DataContext = model;
        model.Cloned += OnCloned;
        UpdateSources();
        group.PropertyChanged += OnContextChanged;
        branches.PropertyChanged += OnContextChanged;
        Closed += OnClosed;
    }

    public static CloneFriendWindow? Open(Window? owner, GroupViewModel group, MemberViewModel member)
    {
        if (group.CreateCloneFriendViewModel(member) is not { } model) return null;
        var dialog = new CloneFriendWindow(group, model);
        dialog.ShowSurface(owner);
        if (!dialog.IsOpen) return null;
        _ = dialog.LoadSourceAsync(model);
        return dialog;
    }

    private async Task LoadSourceAsync(CloneFriendViewModel model)
    {
        await model.LoadAsync();
        if (IsOpen && Current == model && !showDirectory) FocusEditor();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        group.PropertyChanged -= OnContextChanged;
        branches.PropertyChanged -= OnContextChanged;
        Current.Cloned -= OnCloned;
        Current.PropertyChanged -= OnSourceLoaded;
    }

    private void OnCloned(FriendCloneResult _) => Close();

    private void OnContextChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(GroupViewModel.Members) or nameof(GroupViewModel.CanSend)
            or nameof(GroupViewModel.Branches) or nameof(branches.ViewedBranchId) or nameof(branches.BranchRevision))) return;
        UpdateSources();
        Current.RecheckTarget();
    }

    private void UpdateSources()
    {
        var items = group.Branches?.ViewedBranchId == branch
            ? group.Members.Where(group.CanCloneMember).ToArray() : [];
        if (Sources.ItemsSource is not MemberViewModel[] previous || !previous.SequenceEqual(items))
            Sources.ItemsSource = items;
    }

    private void OnSource(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: MemberViewModel { MembershipId: { } id } member }
            || Current.IsCreating || group.Branches?.ViewedBranchId != branch || !group.CanCloneMember(member)) return;

        // Each membership owns its preview task and idempotency key. A late response can
        // update its own draft, never the currently displayed friend's fields.
        var isNew = !drafts.TryGetValue(id, out var next);
        if (isNew)
        {
            next = group.CreateCloneFriendViewModel(member);
            if (next is null || next.SourceMember.MembershipId != id) return;
            next.Group = group;
            drafts.Add(id, next);
        }
        if (Current != next)
        {
            Current.Cloned -= OnCloned;
            Current.PropertyChanged -= OnSourceLoaded;
            ModelSettings.TryHandleEscape();
            RoleBox.IsDropDownOpen = false;
            DataContext = next;
            Current.Cloned += OnCloned;
            Current.RecheckTarget();

            // Keep the existing controls in place while the profile, roles and model arrive.
            // The requested draft owns the submit button; the previous fields are read-only.
            if (Current.IsLoading)
            {
                EditorScroll.IsEnabled = false;
                Current.PropertyChanged += OnSourceLoaded;
                if (isNew) _ = Current.LoadAsync();
            }
            else BindEditor(Current);
        }
        if (showDirectory)
        {
            showDirectory = false;
            UpdatePanes();
            if (!Current.IsLoading) FocusEditor();
        }
    }

    private void OnSourceLoaded(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(CloneFriendViewModel.IsLoading)
            || !IsOpen || sender != Current || Current.IsLoading) return;
        Current.PropertyChanged -= OnSourceLoaded;
        BindEditor(Current);
        if (narrow && !showDirectory) FocusEditor();
    }

    private void BindEditor(CloneFriendViewModel draft)
    {
        if (EditorScroll.DataContext != draft)
        {
            // Do not expose the previous draft via undo. Preserve the outer scroll position
            // and the expanded state; only the new prompt starts at its first line.
            NameBox.IsUndoEnabled = PromptBox.IsUndoEnabled = false;
            EditorScroll.DataContext = draft;
            NameBox.IsUndoEnabled = PromptBox.IsUndoEnabled = true;
            PromptBox.ScrollToHome();
            PreviewScroll.ScrollToTop();
        }
        EditorScroll.IsEnabled = true;
    }

    private void OnPaneSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var width = args.NewSize.Width;
        Panes.Clip = new RectangleGeometry(new Rect(args.NewSize), 22, 22);
        narrow = width < 758;
        if (!narrow) showDirectory = false;
        UpdatePanes();
        UpdateEditorSpacing();
        if (IsKeyboardFocusWithin && Keyboard.FocusedElement is UIElement { IsVisible: false }) FocusEditor();
    }

    private void UpdateEditorSpacing()
    {
        var width = EditorPane.ActualWidth;
        var slim = narrow || width < 580;
        var margin = width < 485 ? 14 : slim ? 17 : 26;
        Actions.Margin = new Thickness(narrow ? 10 : margin, 0, slim ? 13 : 20, 0);
        EditorScroll.Padding = new Thickness(margin, narrow ? 14 : 23, margin, 12);
        SourceAvatar.Visibility = width < 358 ? Visibility.Collapsed : Visibility.Visible;
        SourceAvatar.Size = width < 485 ? 47 : slim ? 54 : 66;
        FieldGap.Width = new GridLength(width < 485 ? 9 : slim ? 11 : 17);
        SourceAvatar.Margin = new Thickness(0, 0, FieldGap.Width.Value, 0);
    }

    private void UpdatePanes()
    {
        paneSplit.Apply(!narrow || showDirectory, !showDirectory);
        DirectoryPane.Visibility = !narrow || showDirectory ? Visibility.Visible : Visibility.Collapsed;
        DirectoryClose.Visibility = BackButton.Visibility = BranchTarget.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        EditorPane.Visibility = showDirectory ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        showDirectory = true;
        UpdatePanes();
        DirectoryClose.Focus();
    }

    private void FocusEditor()
    {
        var draft = Current;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsOpen || draft != Current || !EditorPane.IsVisible || !EditorPane.IsEnabled || !EditorScroll.IsEnabled) return;
            var target = NameBox.IsEnabled ? (Control)NameBox : CloseButton;
            target.Focus();
        });
    }

    private void OnErrorVisibility(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is true) EditorScroll.ScrollToTop();
    }

    private void OnEditorSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var padding = EditorScroll.Padding;
        var available = EditorScroll.ActualHeight - padding.Top - padding.Bottom - EditorFields.ActualHeight;
        // At very short heights, let the form scroll just enough to reach a usable preview.
        PromptPreview.MaxHeight = available < 42 ? 96 : Math.Min(130, Math.Floor(available));
    }

    private void OnPromptToggled(object sender, RoutedEventArgs args)
    {
        var expanded = ShowPrompt.IsChecked == true;
        PromptChevron.Kind = expanded ? "ChevronUp" : "ChevronDown";
        PromptBox.Height = expanded ? 60 : 83;
        PromptPreview.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (!expanded) return;
        PreviewScroll.ScrollToTop();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (PromptPreview.IsVisible && EditorScroll.ScrollableHeight > 0) EditorScroll.ScrollToEnd();
        });
    }

    private void OnExpandPrompt(object sender, RoutedEventArgs args)
    {
        ExpandedPromptBox.IsUndoEnabled = false;
        ExpandedPromptBox.Text = Current.Prompt;
        ExpandedPromptBox.IsUndoEnabled = true;
        ExpandedPromptBox.Select(PromptBox.SelectionStart, PromptBox.SelectionLength);
        paneSplit.IsEnabled = DirectoryPane.IsEnabled = EditorPane.IsEnabled = false;
        PromptSheet.Visibility = Visibility.Visible;
        ExpandedPromptBox.Focus();
    }

    private void OnApplyPrompt(object sender, RoutedEventArgs args) => ClosePrompt(apply: true);
    private void OnCancelPrompt(object sender, RoutedEventArgs args) => ClosePrompt(apply: false);

    private void ClosePrompt(bool apply)
    {
        if (apply && Current.PromptOverrideAllowed) Current.Prompt = ExpandedPromptBox.Text;
        PromptSheet.Visibility = Visibility.Collapsed;
        paneSplit.IsEnabled = DirectoryPane.IsEnabled = EditorPane.IsEnabled = true;
        PromptBox.Focus();
        if (apply) PromptBox.Select(ExpandedPromptBox.SelectionStart, ExpandedPromptBox.SelectionLength);
    }

    private void OnEditorKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            args.Handled = true;
            if (args.IsRepeat || paneSplit.TryCancel() || Placement.TryCancel() || ModelSettings.TryHandleEscape()) return;
            if (RoleBox.IsDropDownOpen) RoleBox.IsDropDownOpen = false;
            else if (PromptSheet.IsVisible) ClosePrompt(apply: false);
            else Close();
        }
        else if (args.Key == Key.Enter && !showDirectory && (Keyboard.Modifiers == ModifierKeys.Control
            || Keyboard.Modifiers == ModifierKeys.None && NameBox.IsKeyboardFocused))
        {
            args.Handled = true;
            if (args.IsRepeat) return;
            if (PromptSheet.IsVisible) ClosePrompt(apply: true);
            else if (Current.CanCreate && EditorScroll.IsEnabled) Current.CreateCommand.Execute(null);
            else if (NameBox.IsEnabled) NameBox.Focus();
        }
    }

    private void OnClose(object sender, RoutedEventArgs args) => Close();
}
