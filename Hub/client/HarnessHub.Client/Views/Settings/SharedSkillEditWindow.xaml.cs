using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.ViewModels;
using Microsoft.Win32;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Settings;

public partial class SharedSkillEditWindow : Window
{
    private readonly SharedSkillEditorViewModel model;

    public SharedSkillEditWindow(SharedSkillEditorViewModel model)
    {
        InitializeComponent();
        this.model = model;
        DataContext = model;
        model.CloseRequested += OnCloseRequested;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Loaded += (_, _) =>
        {
            if (model.IsEditing) _ = model.LoadExistingAsync();
            SkillNameBox.Focus();
        };
        Closed += (_, _) =>
        {
            model.CloseRequested -= OnCloseRequested;
            model.NotifyWindowClosed();
        };
    }

    private void OnCloseRequested() => Close();

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnImportFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = Loc.T("Settings.0517"),
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            model.ImportDirectory(dialog.FolderName);
        }
    }

    private void OnImportArchive(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("Settings.0575"),
            Filter = Loc.T("Settings.0584"),
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            model.ImportArchive(dialog.FileName);
        }
    }
}
