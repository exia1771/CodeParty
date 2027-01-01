using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Views.Members;

public partial class FriendModelSettingsPanel : UserControl
{
    public FriendModelSettingsPanel()
    {
        InitializeComponent();
        // The clone uses the same picker and effort editor, without receiver preferences or receipts.
        DataContextChanged += (_, args) =>
        {
            var profile = args.NewValue as FriendModelSettingsViewModel;
            InheritSpeed.DataContext = DeferredHint.DataContext = ConnectorArea.DataContext =
                ReceiverHint.DataContext = ReceiverFailure.DataContext = profile;
        };
    }

    private void OnHeaderSizeChanged(object sender, SizeChangedEventArgs args)
    {
        Tempo.Visibility = args.NewSize.Width < 380 ? Visibility.Collapsed : Visibility.Visible;
        Bpm.Visibility = args.NewSize.Width < 300 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal bool TryHandleEscape()
    {
        if (EffortPicker.CancelDrag()) return true;
        if (!ModelPicker.IsDropDownOpen && !ConnectorPicker.IsDropDownOpen) return false;
        ModelPicker.IsDropDownOpen = ConnectorPicker.IsDropDownOpen = false;
        return true;
    }
}
