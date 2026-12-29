using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Shell;

public partial class UsageQuotaGrid : UserControl
{
    private ToggleButton? activePeriod;
    private Window? owner;

    public UsageQuotaGrid()
    {
        InitializeComponent();
        Unloaded += (_, _) => ClosePopup();
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && ClosePopup()) args.Handled = true;
        };
    }

    private void FitColumns(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        ClosePopup();
        var width = e.NewSize.Width;
        Pools.AlternationCount = width >= 800 ? 3 : width >= 530 ? 2 : 1;
        ((WrapPanel)sender).ItemWidth = width / Pools.AlternationCount;
    }

    private void ShowOrder(object sender, RoutedEventArgs e)
    {
        ClosePopup();
        SortButton.ContextMenu.PlacementTarget = SortButton;
        SortButton.ContextMenu.IsOpen = true;
    }

    private void OrderOpened(object sender, RoutedEventArgs e)
    {
        if (DataContext is UsageDashboardViewModel vm)
            foreach (MenuItem item in SortButton.ContextMenu.Items)
                item.IsChecked = Equals(item.Tag, vm.QuotaGridOrder);
    }

    private void SelectOrder(object sender, RoutedEventArgs e)
    {
        if (DataContext is UsageDashboardViewModel vm && e.OriginalSource is MenuItem { Tag: UsageQuotaGridOrder order })
            vm.QuotaGridOrder = order;
    }

    private void ToggleReset(object sender, RoutedEventArgs e)
    {
        var button = (ToggleButton)sender;
        ClosePopup();
        if (button.IsChecked != true || button.DataContext is not UsageQuotaPeriod { HasReset: true } period) return;
        var group = (FrameworkElement)ItemsControl.ContainerFromElement(Pools, button);
        owner = Window.GetWindow(this);
        owner.PreviewMouseDown += OutsideClick;
        activePeriod = button;
        button.Focus();
        button.LostKeyboardFocus += DismissReset;
        button.Unloaded += DismissReset;
        var x = button.IsMouseOver ? Mouse.GetPosition(group).X : group.ActualWidth / 2;
        var above = group.TranslatePoint(new Point(), owner).Y > 58;
        Tip.VerticalAlignment = above ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        Tip.Margin = above ? new Thickness(0, 0, 0, -5) : new Thickness(0, -5, 0, 0);
        Tip.LayoutTransform = new ScaleTransform(1, above ? 1 : -1);
        ResetPopup.PlacementTarget = group;
        ResetPopup.DataContext = period;
        ResetPopup.CustomPopupPlacementCallback = (size, target, _) =>
            [new(new Point(x - size.Width / 2, above ? -size.Height + 7 : target.Height - 7), PopupPrimaryAxis.Horizontal)];
        ResetPopup.IsOpen = true;
    }

    private void DismissReset(object sender, RoutedEventArgs e) => ClosePopup();

    private void OutsideClick(object sender, MouseButtonEventArgs e)
    {
        if (activePeriod?.IsMouseOver != true) ClosePopup();
    }

    public bool ClosePopup()
    {
        if (SortButton.ContextMenu.IsOpen)
        {
            SortButton.ContextMenu.IsOpen = false;
            return true;
        }
        if (activePeriod is null) return false;
        owner!.PreviewMouseDown -= OutsideClick;
        owner = null;
        activePeriod.LostKeyboardFocus -= DismissReset;
        activePeriod.Unloaded -= DismissReset;
        var button = activePeriod;
        activePeriod = null;
        button.IsChecked = false;
        ResetPopup.IsOpen = false;
        ResetPopup.PlacementTarget = null;
        return true;
    }
}
