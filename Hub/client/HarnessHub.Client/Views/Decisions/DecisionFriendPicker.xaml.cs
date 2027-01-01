using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Decisions;

namespace HarnessHub.Client.Views.Decisions;

/// <summary>A filter only changes the visible candidates. Explicit picks keep their identity and selection order.</summary>
public partial class DecisionFriendPicker : UserControl
{
    private bool updating;

    public DecisionFriendPicker()
    {
        InitializeComponent();
        Unloaded += (_, _) => FriendPopup.IsOpen = false;
        DataContextChanged += (_, _) => FriendPopup.IsOpen = false;
    }

    private void OnOpened(object? sender, EventArgs args)
    {
        if (DataContext is not DecisionRuleEditRow row) return;
        PickerDropDown.Watch(Frame, FriendPopup, () => FriendPopup.IsOpen = false);
        if (row.IsUnboundFreeText) Search.Text = row.AgentInputText;
        else ShowMatches(row);
        Search.Focus();
        Search.SelectAll();
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        if (FriendPopup.IsOpen) return;
        Friends.ItemsSource = null;
        Search.Clear();
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs args)
    {
        if (FriendPopup.IsOpen && DataContext is DecisionRuleEditRow row) ShowMatches(row);
    }

    private void ShowMatches(DecisionRuleEditRow row)
    {
        // Replacing ItemsSource removes filtered selections from the ListBox. Keep those in the draft.
        updating = true;
        try
        {
            var filter = Search.Text.Trim();
            var matches = row.Options.Where(c => c.Label.Contains(filter, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            Friends.ItemsSource = matches;
            var selected = row.SelectedAgents.ToHashSet();
            foreach (var item in matches.Where(selected.Contains)) Friends.SelectedItems.Add(item);
            if (matches.Length > 0) Friends.ScrollIntoView(matches[0]);
            var canKeep = matches.Length == 0 && row.SupportsSuggestions && filter.Length > 0 && selected.Count == 0;
            KeepHint.Content = Loc.F("Decision.Multi.Hint", filter);
            KeepHint.Visibility = canKeep ? Visibility.Visible : Visibility.Collapsed;
            NoResults.Visibility = matches.Length == 0 && !canKeep ? Visibility.Visible : Visibility.Collapsed;
            Count.Text = Loc.F("Decision.Multi.Count", selected.Count);
        }
        finally { updating = false; }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || !FriendPopup.IsOpen || DataContext is not DecisionRuleEditRow row) return;
        foreach (DecisionAgentChoice choice in args.RemovedItems) row.SetSelected(choice, false);
        foreach (DecisionAgentChoice choice in args.AddedItems) row.SetSelected(choice, true);
        Count.Text = Loc.F("Decision.Multi.Count", row.SelectedAgents.Count);
    }

    private void OnKeepHint(object sender, RoutedEventArgs args)
    {
        if (DataContext is not DecisionRuleEditRow { SelectedAgents.Count: 0 } row || !KeepHint.IsVisible) return;
        row.AgentInputText = Search.Text.Trim();
        CloseList();
    }

    private void OnChipClick(object sender, MouseButtonEventArgs args)
    {
        args.Handled = true;
        FriendPopup.IsOpen = true;
    }

    private void OnRemove(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: DecisionAgentChoice choice } || DataContext is not DecisionRuleEditRow row) return;
        if (choice.AgentId == Guid.Empty) row.AgentInputText = string.Empty;
        else row.SetSelected(choice, false);
        CloseList();
    }

    private void OnToggleKeyDown(object sender, KeyEventArgs args)
    {
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        if (key is not (Key.Enter or Key.F4 or Key.Down)) return;
        args.Handled = true;
        FriendPopup.IsOpen = true;
    }

    private void OnPanelKeyDown(object sender, KeyEventArgs args)
    {
        switch (args.Key)
        {
            case Key.Escape or Key.F4 or Key.Tab:
                args.Handled = true;
                CloseList();
                if (args.Key == Key.Tab)
                    OpenButton.MoveFocus(new TraversalRequest(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                        ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next));
                break;
            case Key.Down when Search.IsKeyboardFocused:
                args.Handled = true;
                if (Friends.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem first) first.Focus();
                else if (KeepHint.IsVisible) KeepHint.Focus();
                break;
            case Key.Enter when Search.IsKeyboardFocused || Friends.IsKeyboardFocusWithin:
                args.Handled = true;
                if (KeepHint.IsVisible) OnKeepHint(KeepHint, args);
                else if (Keyboard.FocusedElement is ListBoxItem item) item.IsSelected = !item.IsSelected;
                else if (Friends.Items.Count == 1 && Friends.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem only)
                    only.IsSelected = !only.IsSelected;
                break;
        }
    }

    private void CloseList()
    {
        FriendPopup.IsOpen = false;
        OpenButton.Focus();
    }
}
