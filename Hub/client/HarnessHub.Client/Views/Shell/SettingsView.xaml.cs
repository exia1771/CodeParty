using System.Windows.Controls;

namespace HarnessHub.Client.Views.Shell;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    public void FocusClose() => CloseButton.Focus();
}
