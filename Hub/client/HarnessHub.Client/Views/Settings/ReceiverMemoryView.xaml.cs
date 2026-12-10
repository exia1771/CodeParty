using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.Settings;

namespace HarnessHub.Client.Views.Settings;

public partial class ReceiverMemoryView : UserControl
{
    public ReceiverMemoryView()
    {
        InitializeComponent();
        SizeChanged += (_, args) => UpdateResponsiveToolbar(args.NewSize.Width);
    }

    internal void ApplyResponsivePadding(bool narrow)
    {
        RootPaddingHost.Margin = narrow
            ? new Thickness(16, 8, 16, 14)
            : new Thickness(24, 12, 24, 18);
        UpdateResponsiveToolbar(ActualWidth);
    }

    private void UpdateResponsiveToolbar(double width)
    {
        if (width <= 0) return;
        var compact = width < 680;
        if (compact)
        {
            Grid.SetRow(ToolbarActionsStrip, 1);
            Grid.SetColumn(ToolbarActionsStrip, 0);
            Grid.SetColumnSpan(ToolbarActionsStrip, 2);
            ToolbarActionsStrip.Margin = new Thickness(0, 4, 0, 2);
            Grid.SetColumnSpan(ToolbarFilterWrap, 2);
        }
        else
        {
            Grid.SetRow(ToolbarActionsStrip, 0);
            Grid.SetColumn(ToolbarActionsStrip, 1);
            Grid.SetColumnSpan(ToolbarActionsStrip, 1);
            ToolbarActionsStrip.Margin = new Thickness(8, 0, 0, 4);
            Grid.SetColumnSpan(ToolbarFilterWrap, 1);
        }

        if (DataContext is ReceiverMemoryViewModel vm)
            vm.IsCompactLayout = width < 560;
    }
}
