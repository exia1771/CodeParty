using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels.Decisions;
using HarnessHub.Client.Views.Settings;

namespace HarnessHub.Client.Views.Decisions;

/// <summary>The rule-set editor shared by named presets and a group's own rules.</summary>
public partial class DecisionRuleSetEditWindow : SettingsEditorPopup
{
    public DecisionRuleSetEditWindow(DecisionRuleSetEditorViewModel model)
    {
        InitializeComponent();
        DataContext = model;
        Loaded += (_, _) =>
        {
            if (model.HasName) PresetNameBox.Focus();
            else FocusTask(model.Rows.FirstOrDefault());
        };
        model.CloseRequested += Close;
        model.RowAdded += OnRowAdded;
        model.RowRemoved += OnRowRemoved;
        Closing += (_, args) =>
        {
            if (!model.TryClose()) args.Cancel = true;
        };
        Closed += (_, _) =>
        {
            model.CloseRequested -= Close;
            model.RowAdded -= OnRowAdded;
            model.RowRemoved -= OnRowRemoved;
            model.Closed();
        };
    }

    private void OnTaskResizeDragDelta(object sender, DragDeltaEventArgs args)
    {
        if (sender is Thumb { Tag: TextBox box })
            box.Height = Math.Clamp(box.Height + args.VerticalChange, box.MinHeight, box.MaxHeight);
    }

    private void OnTaskResizeReset(object sender, MouseButtonEventArgs args)
    {
        if (sender is Thumb { Tag: TextBox box })
        {
            box.Height = box.MinHeight;
            args.Handled = true;
        }
    }

    // Suggestions have no visible toggle. Open them after focus, a click or text input, without replacing free text.
    private void OnFriendInput(object sender, RoutedEventArgs args)
    {
        if (sender is not ComboBox combo || !combo.HasItems || combo.IsDropDownOpen) return;
        if (args is MouseButtonEventArgs { ChangedButton: not MouseButton.Left }) return;
        if (args is KeyboardFocusChangedEventArgs focus && FindAncestor<ComboBox>(focus.OldFocus as DependencyObject) == combo) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (combo.IsLoaded && combo.IsEnabled && combo.IsKeyboardFocusWithin && combo.HasItems)
                combo.IsDropDownOpen = true;
        });
    }

    private void OnRowAdded(DecisionRuleEditRow row)
    {
        if (IsLoaded) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => FocusTask(row));
    }

    private void OnRowRemoved(DecisionRuleEditRow? next)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!IsOpen) return;
            if (next is null) AddRuleButton.Focus();
            else FocusTask(next);
        });
    }

    private void FocusTask(DecisionRuleEditRow? row)
    {
        if (row is null || RuleRows.ItemContainerGenerator.ContainerFromItem(row) is not DependencyObject container) return;
        if (FindTaskBox(container) is { } box)
        {
            box.Focus();
            box.BringIntoView();
        }
    }

    private static TextBox? FindTaskBox(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is TextBox box && box.Name == "TaskBox") return box;
            if (FindTaskBox(child) is { } nested) return nested;
        }

        return null;
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }
}
