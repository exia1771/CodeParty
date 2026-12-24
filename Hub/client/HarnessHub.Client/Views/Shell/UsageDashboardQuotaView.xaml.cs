using System.Windows;
using System.Windows.Controls;

namespace HarnessHub.Client.Views.Shell;

public partial class UsageDashboardQuotaView : UserControl
{
    public static readonly DependencyProperty IsNarrowProperty =
        DependencyProperty.Register(nameof(IsNarrow), typeof(bool), typeof(UsageDashboardQuotaView));

    public bool IsNarrow
    {
        get => (bool)GetValue(IsNarrowProperty);
        private set => SetValue(IsNarrowProperty, value);
    }

    public UsageDashboardQuotaView()
    {
        InitializeComponent();
        AboutButton.LostKeyboardFocus += (_, _) => CloseAbout();
        Unloaded += (_, _) => CloseAbout();
    }

    internal void ApplyResponsiveMode(bool compactKpi, bool narrow)
    {
        IsNarrow = narrow;
        QuotaSummary.Columns = compactKpi ? 2 : 4;
        QuotaSortSelector.Width = narrow ? 126 : 148;
    }

    internal bool SortOpen => QuotaSortSelector.IsDropDownOpen;

    private void OpenAbout(object sender, RoutedEventArgs e)
    {
        AboutButton.Focus();
        QuotaAbout.IsOpen = true;
    }

    internal bool CloseAbout(bool restoreFocus = false)
    {
        if (!QuotaAbout.IsOpen) return false;
        QuotaAbout.IsOpen = false;
        if (restoreFocus) AboutButton.Focus();
        return true;
    }
}
