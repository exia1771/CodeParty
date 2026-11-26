using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Shell;

/// <summary>
/// Persistent 72 px avatar rail. It only owns identity selection and the bottom actions; the second-level list
/// (<see cref="GroupRailDetails"/>) and the width/clip animation are hosted by the main window.
/// </summary>
public partial class GroupRail : UserControl
{
    public GroupRail()
    {
        InitializeComponent();
        RailList.KeyDown += OnRailListKeyDown;
    }

    /// <summary>Right-click opens the row menu without selecting or switching the open chat.</summary>
    private void OnRailItemRightButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    /// <summary>Left-click opens the identity; clicking the current identity again still re-opens it.</summary>
    private void OnRailItemClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (sender is not ListBoxItem { DataContext: RailEntryViewModel entry }) return;
        if (DataContext is not MainWindowViewModel shell) return;
        // A newly selected row opens through SelectedRailEntry's binding. Re-clicking the selected
        // row needs an explicit open, but must not create a second request on every ordinary click.
        if (ReferenceEquals(RailList.SelectedItem, entry)) shell.OpenRailEntry(entry);
    }

    private void OnConversationTipOpening(object sender, ToolTipEventArgs e)
    {
        if (DataContext is not MainWindowViewModel shell || sender is not FrameworkElement element) return;
        var group = element.DataContext is RailEntryViewModel entry ? entry.Group : element.DataContext as GroupViewModel;
        if (group is not null) shell.PrepareRailTip(group);
    }

    private void OnRailListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space)) return;
        if (RailList.SelectedItem is not RailEntryViewModel entry || DataContext is not MainWindowViewModel shell) return;
        shell.OpenRailEntry(entry);
        e.Handled = true;
    }
}
