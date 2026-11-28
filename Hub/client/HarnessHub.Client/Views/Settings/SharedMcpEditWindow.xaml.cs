using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Settings;

public partial class SharedMcpEditWindow : Window
{
    private readonly SharedMcpEditorViewModel model;
    public SharedMcpEditWindow(SharedMcpEditorViewModel model)
    {
        InitializeComponent(); this.model = model; DataContext = model;
        Height = Math.Min(720, SystemParameters.WorkArea.Height - 48);
        Loaded += (_, _) => { if (model.IsJsonMode) JsonBox.Focus(); else NameBox.Focus(); };
        model.CloseRequested += Close;
        Closing += (_, args) => { if (!model.TryClose()) args.Cancel = true; };
        Closed += (_, _) => { model.CloseRequested -= Close; model.Closed(); };
        PreviewKeyDown += (_, args) => { if (args.Key == Key.Escape) { args.Handled = true; Close(); } };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    private void OnCancel(object sender, RoutedEventArgs args) => Close();
}
