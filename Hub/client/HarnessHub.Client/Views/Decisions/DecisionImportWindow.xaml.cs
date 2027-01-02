using HarnessHub.Client.ViewModels.Decisions;
using HarnessHub.Client.Views.Settings;

namespace HarnessHub.Client.Views.Decisions;

public partial class DecisionImportWindow : SettingsEditorPopup
{
    public DecisionImportWindow(DecisionImportViewModel model)
    {
        InitializeComponent();
        DataContext = model;
        Loaded += async (_, _) =>
        {
            await model.LoadAsync();
            if (IsOpen && ImportPresetPicker.IsVisible && !IsKeyboardFocusWithin)
                ImportPresetPicker.Focus();
        };
        Closed += (_, _) => model.Closed();
    }
}
