using System.Windows.Controls;

namespace HarnessHub.Client.Views.Members;

public partial class FriendModelSettingsPanel : UserControl
{
    public FriendModelSettingsPanel() => InitializeComponent();

    internal bool TryHandleEscape()
    {
        if (EffortPicker.CancelDrag()) return true;
        if (!ModelPicker.IsDropDownOpen && !ConnectorPicker.IsDropDownOpen) return false;
        ModelPicker.IsDropDownOpen = ConnectorPicker.IsDropDownOpen = false;
        return true;
    }
}
