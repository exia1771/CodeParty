using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels.Decisions;

namespace HarnessHub.Client.Views.Decisions;

/// <summary>The rule-set edit window shared by named presets and a group's own rules.</summary>
public partial class DecisionRuleSetEditWindow : Window
{
    private readonly DecisionRuleSetEditorViewModel model;

    public DecisionRuleSetEditWindow(DecisionRuleSetEditorViewModel model)
    {
        InitializeComponent();
        this.model = model;
        DataContext = model;
        Height = Math.Min(640, SystemParameters.WorkArea.Height - 48);
        Loaded += (_, _) =>
        {
            if (model.HasName) PresetNameBox.Focus();
            else FocusTask(model.Rows.FirstOrDefault());
        };
        model.CloseRequested += Close;
        model.RowAdded += OnRowAdded;
        Closing += (_, args) =>
        {
            if (!model.TryClose()) args.Cancel = true;
        };
        Closed += (_, _) =>
        {
            model.CloseRequested -= Close;
            model.RowAdded -= OnRowAdded;
            model.Closed();
        };
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                args.Handled = true;
                Close();
            }
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    private void OnCancel(object sender, RoutedEventArgs args) => Close();

    private void OnRowAdded(DecisionRuleEditRow row)
    {
        if (IsLoaded) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => FocusTask(row));
    }

    private void FocusTask(DecisionRuleEditRow? row)
    {
        if (row is null || RuleRows.ItemContainerGenerator.ContainerFromItem(row) is not DependencyObject container) return;
        if (Find<TextBox>(container) is { } box)
        {
            box.Focus();
            box.BringIntoView();
        }
    }

    private static T? Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) return match;
            if (Find<T>(child) is { } nested) return nested;
        }

        return null;
    }
}
