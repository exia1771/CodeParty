using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.ViewModels.Decisions;

namespace HarnessHub.Client.Views.Decisions;

/// <summary>「从预设导入」 window: loads the team's presets on open; Esc / 取消 / 完成 close it.</summary>
public partial class DecisionImportWindow : Window
{
    public DecisionImportWindow(DecisionImportViewModel model)
    {
        InitializeComponent();
        DataContext = model;
        Height = Math.Min(600, SystemParameters.WorkArea.Height - 48);
        Loaded += (_, _) =>
        {
            _ = model.LoadAsync();
            ImportPresetPicker.Focus();
        };
        Closed += (_, _) => model.Closed();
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

    private void OnClose(object sender, RoutedEventArgs args) => Close();
}
