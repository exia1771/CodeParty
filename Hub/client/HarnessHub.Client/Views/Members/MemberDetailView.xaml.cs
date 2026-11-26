using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Views.Members;

public partial class MemberDetailView : UserControl
{
    public MemberDetailView()
    {
        InitializeComponent();

        // Switching between runs of the same member slides the detail in place.
        RunDetail.DataContextChanged += (_, eventArgs) =>
        {
            if (eventArgs.OldValue is not null && eventArgs.NewValue is not null)
            {
                Motion.Enter(RunDetail, offsetX: 12, offsetY: 0);
            }
        };
    }

    public void FocusFirst() => MoveFocus(new TraversalRequest(FocusNavigationDirection.First));

    /// <summary>
    /// Helper rows: Enter / Space toggle the row's own helpers, Right expands, Left collapses — the
    /// toggle button inside the row is not a Tab stop, so this is the keyboard path.
    /// </summary>
    private void OnHelperKeyDown(object sender, KeyEventArgs eventArgs)
    {
        if (eventArgs.OriginalSource != sender
            || sender is not ListBoxItem { DataContext: HelperRow { HasChildren: true } row } item
            || ItemsControl.ItemsControlFromItemContainer(item)?.DataContext is not RunViewModel run)
        {
            return;
        }

        var toggle = eventArgs.Key switch
        {
            Key.Enter or Key.Space => true,
            Key.Right => !row.IsExpanded,
            Key.Left => row.IsExpanded,
            _ => false
        };
        if (toggle)
        {
            run.HelperTree.ToggleCommand.Execute(row);
            eventArgs.Handled = true;
        }
    }
}
