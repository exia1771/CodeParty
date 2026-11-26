using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.ViewModels.Decisions;

namespace HarnessHub.Client.Views.Decisions;

/// <summary>
/// The group's Decision rules window. It re-reads the rules when opened and whenever it is activated again (other
/// windows or another computer may have changed them), and opens the editor / import windows it owns.
/// </summary>
public partial class DecisionProjectRulesWindow : Window
{
    private readonly DecisionProjectRulesViewModel model;
    private readonly Action<Window> applyTitleBar;
    private Window? editorWindow;
    private Window? importWindow;

    public DecisionProjectRulesWindow(DecisionProjectRulesViewModel model, Action<Window> applyTitleBar)
    {
        InitializeComponent();
        this.model = model;
        this.applyTitleBar = applyTitleBar;
        DataContext = model;
        Height = Math.Min(600, SystemParameters.WorkArea.Height - 48);
        model.EditorRequested += ShowEditor;
        model.ImportRequested += ShowImport;
        Loaded += (_, _) =>
        {
            _ = model.RefreshAsync();
            EditRulesButton.Focus();
        };
        var firstActivation = true;
        Activated += (_, _) =>
        {
            if (!firstActivation && editorWindow is null && importWindow is null) _ = model.RefreshAsync();
            firstActivation = false;
        };
        Closed += (_, _) =>
        {
            model.EditorRequested -= ShowEditor;
            model.ImportRequested -= ShowImport;
            editorWindow?.Close();
            importWindow?.Close();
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

    private void OnClose(object sender, RoutedEventArgs args) => Close();

    private void ShowEditor(DecisionRuleSetEditorViewModel editor)
    {
        if (editorWindow is not null)
        {
            Restore(editorWindow);
            return;
        }

        var window = new DecisionRuleSetEditWindow(editor) { Owner = this };
        window.SourceInitialized += (_, _) => applyTitleBar(window);
        window.Closed += (_, _) =>
        {
            editorWindow = null;
            if (IsVisible) Activate();
        };
        editorWindow = window;
        window.Show();
    }

    private void ShowImport(DecisionImportViewModel import)
    {
        if (importWindow is not null)
        {
            Restore(importWindow);
            return;
        }

        var window = new DecisionImportWindow(import) { Owner = this };
        window.SourceInitialized += (_, _) => applyTitleBar(window);
        window.Closed += (_, _) =>
        {
            importWindow = null;
            if (IsVisible) Activate();
        };
        importWindow = window;
        window.Show();
    }

    private static void Restore(Window window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }
}
