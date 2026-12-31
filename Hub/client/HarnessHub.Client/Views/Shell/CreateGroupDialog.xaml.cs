using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using HarnessHub.Client.Appearance;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using Microsoft.Win32;

namespace HarnessHub.Client.Views.Shell;

public partial class CreateGroupDialog : UserControl
{
    private readonly AppearanceManager? appearance;
    private readonly CreateGroupPlacement placement;
    private CreateGroupViewModel? observedForm;
    private bool compact;
    private bool choosing;
    private CreateGroupViewModel? Form => Card.DataContext as CreateGroupViewModel;

    public CreateGroupDialog() : this(null) { }

    internal CreateGroupDialog(AppearanceManager? appearance)
    {
        this.appearance = appearance;
        InitializeComponent();
        ((CollectionViewSource)Resources["Selected"]).LiveFilteringProperties.Add(nameof(FriendChoice.IsSelected));
        placement = new CreateGroupPlacement(this, Card, LeftMove, RightMove);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (appearance is not null) appearance.Applied += ApplyTheme;
        observedForm = Form;
        if (observedForm is not null) observedForm.PropertyChanged += OnFormChanged;
        ApplyTheme(this, EventArgs.Empty);
        UpdateSelection();
        if (appearance is not null) Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusFirst);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (appearance is not null) appearance.Applied -= ApplyTheme;
        if (observedForm is not null) observedForm.PropertyChanged -= OnFormChanged;
        observedForm = null;
    }

    private void OnFormChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(CreateGroupViewModel.SelectedCount) or nameof(CreateGroupViewModel.HasChoices))
            UpdateSelection();
    }

    private void OnPaneSize(object sender, SizeChangedEventArgs e)
    {
        Panes.Clip = new RectangleGeometry(new Rect(e.NewSize), 22, 22);
        var small = e.NewSize.Width < 650;
        if (small != compact)
        {
            compact = small;
            choosing = compact && RosterPane.IsKeyboardFocusWithin;
        }
        LayoutPanes();
    }

    private void LayoutPanes()
    {
        var list = !compact || choosing;
        var details = !compact || !choosing;
        RosterColumn.Width = list ? new GridLength(35, GridUnitType.Star) : new GridLength(0);
        FormColumn.Width = details ? new GridLength(65, GridUnitType.Star) : new GridLength(0);
        RosterPane.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        FormPane.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        if (IsLoaded && Keyboard.FocusedElement is UIElement { IsVisible: false } target && IsAncestorOf(target))
            Dispatcher.BeginInvoke(DispatcherPriority.Input, FocusFirst);
        Details.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactGlyph.Visibility = CompactTitle.Visibility = ChooseButton.Visibility = DoneChoosing.Visibility =
            compact ? Visibility.Visible : Visibility.Collapsed;
        ThemeRight.Visibility = compact && !SystemParameters.HighContrast ? Visibility.Visible : Visibility.Collapsed;
        var pad = Panes.ActualWidth < 830 ? 16 : 26;
        HeadingBar.Margin = new Thickness(pad, 0, pad - 5, 0);
        Body.Margin = new Thickness(pad, compact ? 14 : 22, pad, 20);
        Grid.SetColumnSpan(NameField, compact ? 2 : 1);
        Grid.SetColumnSpan(FolderField, compact ? 2 : 1);
        Grid.SetColumn(FolderField, compact ? 0 : 1);
        Grid.SetRow(FolderField, compact ? 1 : 0);
        NameField.Margin = compact ? default : new Thickness(0, 0, 8, 0);
        FolderField.Margin = compact ? new Thickness(0, 12, 0, 0) : new Thickness(8, 0, 0, 0);
    }

    private void ApplyTheme(object? sender, EventArgs e)
    {
        ThemeLeft.Visibility = SystemParameters.HighContrast ? Visibility.Collapsed : Visibility.Visible;
        ThemeRight.Visibility = compact && !SystemParameters.HighContrast ? Visibility.Visible : Visibility.Collapsed;
        LeftGlyph.Kind = RightGlyph.Kind = appearance?.IsDark == true ? "Sun" : "Moon";
    }

    private void OnTheme(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel main)
            main.Settings.Theme = appearance?.IsDark == true ? ThemeChoice.Light : ThemeChoice.Dark;
    }

    public void FocusFirst()
    {
        if (!IsVisible) return;
        if (ConfirmPanel.IsVisible) CancelOutside.Focus();
        else if (SearchFrame.IsVisible) SearchBox.Focus();
        else if (choosing) Find.Focus();
        else { NameBox.Focus(); NameBox.SelectAll(); }
    }

    internal void Escape()
    {
        if (placement.TryCancel()) return;
        if (Form is not { IsBusy: false } form) return;
        if (form.HasPendingOutsideRootConfirmation) form.ClearOutsideRootConfirmation();
        else if (SearchFrame.IsVisible) EndSearch();
        else if (compact && choosing) OnDone(this, new RoutedEventArgs());
        else OnClose(this, new RoutedEventArgs());
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel main && main.CloseCreateGroupCommand.CanExecute(null))
            main.CloseCreateGroupCommand.Execute(null);
    }

    private void OnPreviewKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || e.Key != Key.Enter || Form is not { } form) return;
        e.Handled = true;
        if (e.IsRepeat) return;
        if (choosing) OnDone(sender, e);
        else if (form.SubmitCommand.CanExecute(null)) form.SubmitCommand.Execute(null);
    }

    private void OnConfirmationChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (IsVisible)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (ConfirmPanel.IsVisible) CancelOutside.Focus();
                else if (IsVisible) CreateSubmitButton.Focus();
            });
    }

    private void OnChooseCompact(object sender, RoutedEventArgs e)
    {
        choosing = true;
        LayoutPanes();
        FocusFirst();
    }

    private void OnDone(object sender, RoutedEventArgs e)
    {
        if (SearchFrame.IsVisible) EndSearch();
        choosing = false;
        LayoutPanes();
        ChooseButton.Focus();
    }

    private void OnFind(object sender, RoutedEventArgs e) => Search();

    internal void Search()
    {
        if (Form is not { IsBusy: false, HasPendingOutsideRootConfirmation: false }) return;
        if (compact && !choosing) OnChooseCompact(this, new RoutedEventArgs());
        if (!SearchFrame.IsVisible)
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
        SearchBox.Clear();
        SearchFrame.BeginAnimation(WidthProperty, null);
        SearchFrame.Visibility = Visibility.Collapsed;
        Heading.Visibility = Visibility.Visible;
        Find.Focus();
    }

    private void OnFilter(object sender, FilterEventArgs e)
    {
        var query = SearchBox?.Text.Trim();
        if (string.IsNullOrEmpty(query) || e.Item is not FriendChoice row) return;
        bool Match(string? input) => input?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true;
        e.Accepted = Match(row.Friend.Name) || row.Connectors.Any(c => Match(c.Label) || Match(c.Connector.HarnessName)
            || Match(c.Connector.HarnessVersion) || Match(c.LocationBadge));
    }

    private void OnSelected(object sender, FilterEventArgs e) => e.Accepted = e.Item is FriendChoice { IsSelected: true };

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        ((CollectionViewSource)Resources["Roster"]).View?.Refresh();
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var empty = FriendChoicesList.Items.Count == 0;
        EmptyRoster.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        EmptyRoster.Text = Loc.T(Form?.HasChoices == true ? "Member.Discovery.NoMatches" : "Shell.0170");
        ToggleAll.IsEnabled = !empty;
        var clear = !empty && FriendChoicesList.Items.Cast<FriendChoice>().All(row => row.IsSelected);
        AllGlyph.Kind = clear ? "ClearSelection" : "SelectAll";
        var action = Loc.T(clear ? "Shell.CreateGroup.None" : "Shell.CreateGroup.All");
        ToggleAll.ToolTip = action;
        AutomationProperties.SetName(ToggleAll, action);
    }

    private void OnToggleAll(object sender, RoutedEventArgs e)
    {
        var rows = FriendChoicesList.Items.Cast<FriendChoice>().ToArray();
        var select = rows.Any(row => !row.IsSelected);
        foreach (var row in rows) row.IsSelected = select;
    }

    private void OnChoose(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: FriendChoice { IsSelected: true } row }) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (WorkspaceList.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement current && current.IsVisible)
                current.BringIntoView();
        });
    }

    private void OnResetFolder(object sender, RoutedEventArgs e) => DefaultFolderBox.Clear();

    private void OnResetWorkspace(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: FriendChoice row }) row.ResetWorkspace();
    }

    private void OnDeviceLabelLoaded(object sender, RoutedEventArgs e)
    {
        // The flyout includes the connector ID to disambiguate two installations on one host.
        if (sender is TextBlock label)
            label.Visibility = ItemsControl.ContainerFromElement(null, label) is ComboBoxItem ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnBrowseFolder(object sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainWindowViewModel { CreateGroup: { } form })
        {
            return;
        }

        var dialog = new OpenFolderDialog { Title = Loc.T("Shell.0168"), Multiselect = false };
        if (!string.IsNullOrWhiteSpace(form.Folder) && Directory.Exists(form.Folder))
        {
            dialog.InitialDirectory = form.Folder;
        }

        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            form.Folder = dialog.FolderName;
        }
    }

    private void OnBrowseMemberWorkspace(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is not FrameworkElement { DataContext: FriendChoice { CanBrowseWorkspace: true, SelectedConnector: { } connector } choice })
        {
            return;
        }

        if (connector.IsLocalWindows)
        {
            var dialog = new OpenFolderDialog { Title = Loc.F("Shell.0173", choice.Friend.Name), Multiselect = false };
            if (!string.IsNullOrWhiteSpace(choice.WorkspacePath) && Directory.Exists(choice.WorkspacePath))
            {
                dialog.InitialDirectory = choice.WorkspacePath;
            }
            else if (!string.IsNullOrWhiteSpace(connector.DefaultWorkspace) && Directory.Exists(connector.DefaultWorkspace))
            {
                dialog.InitialDirectory = connector.DefaultWorkspace;
            }

            if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            {
                choice.WorkspacePath = dialog.FolderName;
            }

            return;
        }

        if (DataContext is not MainWindowViewModel main)
        {
            return;
        }

        var picker = main.CreateRemoteDirectoryPicker(connector, choice.WorkspacePath);
        var window = new RemoteDirectoryPickerWindow(Window.GetWindow(this), picker);
        if (window.ShowDialog() == true && !string.IsNullOrWhiteSpace(window.SelectedPath)
            && choice.SelectedConnector == connector && main.CreateGroup.Choices.Contains(choice))
        {
            choice.ApplyRemotePickedWorkspace(connector.ConnectorId, window.SelectedPath);
        }
    }
}
