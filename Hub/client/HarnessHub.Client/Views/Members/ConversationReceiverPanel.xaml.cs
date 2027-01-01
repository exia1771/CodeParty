using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Views.Members;

public partial class ConversationReceiverPanel : UserControl
{
    public ConversationReceiverPanel()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => BindPicker();
        DataContextChanged += (_, _) => BindPicker();
    }

    private ConversationReceiverPickerViewModel? activePicker;

    private void BindPicker()
    {
        if (activePicker is not null) activePicker.PickDirectoryRequested -= OnPickDirectoryRequested;
        activePicker = IsVisible ? DataContext as ConversationReceiverPickerViewModel : null;
        if (activePicker is not null) activePicker.PickDirectoryRequested += OnPickDirectoryRequested;
    }

    private void OnPickDirectoryRequested(ConversationReceiverPickerViewModel picker)
    {
        if (picker.SelectedConnectorOption is not { } option) return;
        var picked = ConversationReceiverWindow.PickConnectorDirectory(Window.GetWindow(this), picker.Gateway,
            option, picker.ConversationMember, picker.SelectedWorkspacePath);
        if (!string.IsNullOrWhiteSpace(picked))
            _ = picker.ApplyPickedDirectoryAsync(picked);
    }
}
