using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.Decisions;

namespace HarnessHub.Client.Views.Decisions;

public partial class DecisionProjectRulesPanel : UserControl
{
    private DecisionRuleSetEditWindow? editorWindow;
    private DecisionImportWindow? importWindow;
    private Window owner = null!;

    public DecisionProjectRulesPanel(DecisionProjectRulesViewModel model)
    {
        InitializeComponent();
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
        if (editorWindow is null)
        {
            editorWindow = new DecisionRuleSetEditWindow(editor);
            editorWindow.Closed += (_, _) => editorWindow = null;
        }
        editorWindow.Show(owner);
    }

    private void ShowImport(DecisionImportViewModel import)
    {
        if (importWindow is null)
        {
            importWindow = new DecisionImportWindow(import);
            importWindow.Closed += (_, _) => importWindow = null;
        }
        importWindow.Show(owner);
    }
}
