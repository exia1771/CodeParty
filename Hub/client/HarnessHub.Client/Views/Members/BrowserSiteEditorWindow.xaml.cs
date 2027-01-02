using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Settings;

namespace HarnessHub.Client.Views.Members;

public partial class BrowserSiteEditorWindow : SettingsEditorPopup
{
    internal BrowserSiteEditorWindow(BrowserSiteEditorViewModel model)
    {
        InitializeComponent();
        DataContext = model;
        Loaded += (_, _) => FocusDefaultField();
        model.CloseRequested += Close;
        Closing += (_, args) => args.Cancel = model.IsSaving;
        Closed += (_, _) =>
        {
            model.CloseRequested -= Close;
            model.RequestCancel();
        };
    }

    internal void FocusDefaultField()
    {
        if (OriginBox.IsVisible && OriginBox.IsEnabled)
        {
            OriginBox.Focus();
            OriginBox.CaretIndex = OriginBox.Text.Length;
        }
        else if (FriendComboBox.IsVisible && FriendComboBox.IsEnabled)
        {
            FriendComboBox.Focus();
        }
    }
}
