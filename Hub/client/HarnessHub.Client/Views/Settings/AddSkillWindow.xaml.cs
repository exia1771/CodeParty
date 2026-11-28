using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Settings;

public partial class AddSkillWindow : Window
{
    private readonly AddSkillViewModel model;
    public AddSkillWindow(AddSkillViewModel model)
    {
        InitializeComponent();
        this.model = model;
        DataContext = model;
        Height = Math.Min(660, SystemParameters.WorkArea.Height - 48);
        Loaded += async (_, _) =>
        {
            PathBox.Focus();
            await model.LoadAsync();
        };
        PreviewKeyDown += (_, args) => { if (args.Key == Key.Escape) { args.Handled = true; Close(); } };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    private void OnClose(object sender, RoutedEventArgs args) => Close();
}
