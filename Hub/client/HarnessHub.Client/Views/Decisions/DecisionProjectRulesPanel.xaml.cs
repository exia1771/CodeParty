using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.Decisions;

namespace HarnessHub.Client.Views.Decisions;

public partial class DecisionProjectRulesPanel : UserControl
{
    private readonly Action<Window>? applyTitleBar;
    private Window? editorWindow;
    private Window? importWindow;
    private Window owner = null!;

    public DecisionProjectRulesPanel(DecisionProjectRulesViewModel model, Action<Window>? applyTitleBar)
    {
        InitializeComponent();
        this.applyTitleBar = applyTitleBar;
        DataContext = model;
        Loaded += (_, _) =>
        {
            owner = Window.GetWindow(this);
            owner.Activated += OnActivated;
            model.EditorRequested += ShowEditor;
            model.ImportRequested += ShowImport;
            _ = model.RefreshAsync();
        };
        Unloaded += (_, _) =>
        {
            owner.Activated -= OnActivated;
            model.EditorRequested -= ShowEditor;
            model.ImportRequested -= ShowImport;
            editorWindow?.Close();
            importWindow?.Close();
            model.Closed();
        };
    }

    private void OnActivated(object? sender, EventArgs args)
    {
        if (editorWindow is null && importWindow is null)
            _ = ((DecisionProjectRulesViewModel)DataContext).RefreshAsync();
    }

    private void ShowEditor(DecisionRuleSetEditorViewModel editor)
    {
        if (editorWindow is not null)
        {
            Restore(editorWindow);
            return;
        }

        var window = new DecisionRuleSetEditWindow(editor) { Owner = owner, ShowActivated = owner.ShowActivated };
        window.SourceInitialized += (_, _) => applyTitleBar?.Invoke(window);
        window.Closed += (_, _) => editorWindow = null;
        editorWindow = window;
        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, owner);
    }

    private void ShowImport(DecisionImportViewModel import)
    {
        if (importWindow is not null)
        {
            Restore(importWindow);
            return;
        }

        var window = new DecisionImportWindow(import) { Owner = owner, ShowActivated = owner.ShowActivated };
        window.SourceInitialized += (_, _) => applyTitleBar?.Invoke(window);
        window.Closed += (_, _) => importWindow = null;
        importWindow = window;
        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, owner);
    }

    private void Restore(Window window) => OwnedWindowFocus.ActivateAndFocus(window, owner);
}
