using System.Windows;
using System.Windows.Controls;

namespace HarnessHub.Client.Views.Settings;

public partial class ReceiverMemoryView : UserControl
{
    public ReceiverMemoryView()
    {
        InitializeComponent();
    }

    internal void ApplyResponsivePadding(bool narrow)
    {
        RootPaddingHost.Margin = narrow
            ? new Thickness(16, 8, 16, 14)
            : new Thickness(24, 12, 24, 18);
    }
}
