using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Shell;

public partial class UsageDashboardWindow : Window
{
    private readonly UsageDashboardViewModel viewModel;
    private readonly GridLength[] wideColumns;
    private bool? compact;
    private bool syncingMetric;

    public UsageDashboardWindow(UsageDashboardViewModel viewModel, Action<Window>? applyTitleBar = null)
    {
        this.viewModel = viewModel;
        InitializeComponent();
        HubWindowChrome.EnableEscapeClose(this);
        wideColumns = LedgerHeader.ColumnDefinitions.Select(column => column.Width).ToArray();
        DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        ChartHover.AddHoverChangedHandler(RootLayoutGrid, OnChartHoverChanged);
        DashboardScroll.ScrollChanged += OnDashboardScrollChanged;
        MouseLeave += OnWindowMouseLeave;
        Deactivated += OnWindowDeactivated;
        if (applyTitleBar is not null)
            SourceInitialized += (_, _) => applyTitleBar(this);
        Loaded += (_, _) =>
        {
            ApplyResponsiveLayout(ActualWidth);
            SyncLedgerControls();
            if (viewModel.SelectedTeam is not null) RefreshQuotas();
            _ = viewModel.EnsureLoadedAsync();
        };
        Closed += (_, _) =>
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ChartHover.RemoveHoverChangedHandler(RootLayoutGrid, OnChartHoverChanged);
            DashboardScroll.ScrollChanged -= OnDashboardScrollChanged;
            MouseLeave -= OnWindowMouseLeave;
            Deactivated -= OnWindowDeactivated;
            if (viewModel.HasLedgerDay) viewModel.SelectLedgerDay(null);
        };
        SizeChanged += (_, args) =>
        {
            HideOverlays();
            ApplyResponsiveLayout(args.NewSize.Width);
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    private void OnChartHoverChanged(object? sender, ChartHoverEventArgs e)
    {
        if (e.Tooltip is null)
        {
            ChartTooltipOverlay.Hide(e.AnchorElement);
            return;
        }
        var topSafe = FilterCard.ActualHeight + 6d;
        ChartTooltipOverlay.Show(e.Tooltip, e.AnchorElement, e.Anchor, TooltipOverlayCanvas, topSafe, e.Placement);
    }

    private void OnDashboardScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.VerticalChange) > 0.1 || Math.Abs(e.HorizontalChange) > 0.1)
            HideOverlays();
    }

    private void OnWindowMouseLeave(object sender, MouseEventArgs e) => ChartTooltipOverlay.Hide();
    private void OnWindowDeactivated(object? sender, EventArgs e) => HideOverlays();

    private void HideOverlays()
    {
        ChartTooltipOverlay.Hide();
        QuotaGrid.ClosePopup();
    }

    private void RefreshQuotas()
    {
        if (IsLoaded && viewModel.SelectedTeam is not null && !viewModel.IsQuotasLoading && !viewModel.IsRequestsTab)
            _ = viewModel.RefreshQuotasAsync();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.F5)
        {
            e.Handled = true;
            if (!e.IsRepeat && viewModel.RefreshCommand.CanExecute(null))
            {
                RefreshQuotas();
                viewModel.RefreshCommand.Execute(null);
            }
            return;
        }
        if (e.Key != Key.Escape) return;
        if (QuotaGrid.ClosePopup()) e.Handled = true;
        else if (DatePopup.IsOpen)
        {
            DatePopup.IsOpen = false;
            e.Handled = true;
        }
        else if (viewModel.HasLedgerDay && Keyboard.FocusedElement is not ComboBox { IsDropDownOpen: true }
            && !TimePresetSelector.IsDropDownOpen && !ModelSelector.IsDropDownOpen
            && !FriendSelector.IsDropDownOpen && !CurrencySelector.IsDropDownOpen)
        {
            viewModel.SelectLedgerDay(null);
            e.Handled = true;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UsageDashboardViewModel.TimePresetOptions))
        {
            // Localization replaces all three lists. Restore the selected records after WPF
            // has finished resetting the item collections, including translated “All” rows.
            Dispatcher.InvokeAsync(() =>
            {
                TimePresetSelector.SelectedIndex = TimePresetSelector.Items.IndexOf(viewModel.SelectedTimePresetOption);
                FriendSelector.SelectedIndex = FriendSelector.Items.IndexOf(viewModel.SelectedFriend);
                ModelSelector.SelectedIndex = ModelSelector.Items.IndexOf(viewModel.SelectedModelOption);
            }, System.Windows.Threading.DispatcherPriority.DataBind);
        }
        else if (e.PropertyName == nameof(UsageDashboardViewModel.SelectedTeam))
        {
            // Let the team setter clear the preceding receiver cache first.
            Dispatcher.InvokeAsync(RefreshQuotas);
        }
        else if (e.PropertyName is nameof(UsageDashboardViewModel.LedgerMetric) or nameof(UsageDashboardViewModel.LedgerSort))
        {
            SyncLedgerControls();
        }
        else if (e.PropertyName is nameof(UsageDashboardViewModel.ActiveTab)
            or nameof(UsageDashboardViewModel.CurrentView) or nameof(UsageDashboardViewModel.IsLoading))
        {
            HideOverlays();
        }
    }

    private void OnMetricChecked(object sender, RoutedEventArgs e)
    {
        if (!syncingMetric && sender is RadioButton { Tag: string key })
            viewModel.LedgerMetric = key;
    }

    private void OnSortLedger(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key }) viewModel.SortLedger(key);
    }

    private void OnClearDay(object sender, RoutedEventArgs e) => viewModel.SelectLedgerDay(null);

    private void SyncLedgerControls()
    {
        syncingMetric = true;
        try
        {
            foreach (RadioButton button in LedgerMetrics.Children)
                button.IsChecked = Equals(button.Tag, viewModel.LedgerMetric);
        }
        finally { syncingMetric = false; }

        foreach (Button button in LedgerHeader.Children)
        {
            var sorted = Equals(button.Tag, viewModel.LedgerSort);
            button.SetResourceReference(ForegroundProperty, sorted ? "Brush.AccentStrong" : "Brush.TextMuted");
            button.FontWeight = sorted ? FontWeights.SemiBold : FontWeights.Normal;
            button.ContentStringFormat = sorted ? (viewModel.LedgerDescending ? "{0} ↓" : "{0} ↑") : null;
        }
    }

    private void ApplyResponsiveLayout(double width)
    {
        var narrow = width < 860;
        RequestsViewHost.ApplyResponsiveMode(width < 900, width < 760);
        var inline = width >= 1040;
        var stacked = width < 750;
        Grid.SetRow(ToolbarGrid, inline ? 0 : 1);
        ToolbarGrid.Margin = inline ? new Thickness(166, 10, 155, 10)
            : new Thickness(stacked ? 10 : 18, 0, stacked ? 10 : 18, 7);
        WindowTitleBadge.Margin = new Thickness(inline ? 23 : 14, 0, 12, 0);
        WindowTitleBadge.LayoutTransform = inline ? new System.Windows.Media.ScaleTransform(1.23, 1.23)
            : System.Windows.Media.Transform.Identity;
        Grid.SetRow(FilterWrapPanel, stacked ? 1 : 0);
        Grid.SetColumn(FilterWrapPanel, stacked ? 0 : 1);
        Grid.SetColumnSpan(FilterWrapPanel, stacked ? 3 : 1);
        FilterWrapPanel.HorizontalAlignment = stacked ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        FilterWrapPanel.Width = stacked ? double.NaN : Math.Min(510, width - (inline ? 590 : 330));
        FilterWrapPanel.Margin = stacked ? new Thickness(0, 5, 0, 0) : default;
        var inset = stacked ? 10 : Math.Clamp(width * .0225, 16, 34);
        ScrollContentHost.Margin = new Thickness(inset, 12, inset, 14);
        LedgerMetrics.Columns = width < 805 ? 2 : 4;
        MetricDividers.Visibility = width < 805 ? Visibility.Collapsed : Visibility.Visible;
        if (compact == narrow) return;
        compact = narrow;
        var template = (DataTemplate)FindResource(narrow ? "CompactLedgerRow" : "WideLedgerRow");
        LedgerTable.ItemTemplate = LedgerTotalRow.ContentTemplate = template;
        LedgerHeader.ColumnDefinitions.Clear();
        LedgerHeader.RowDefinitions.Clear();
        var count = narrow ? 4 : wideColumns.Length;
        for (int i = 0; i < count; i++)
            LedgerHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = narrow ? new GridLength(1, GridUnitType.Star) : wideColumns[i] });
        if (narrow)
        {
            LedgerHeader.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            LedgerHeader.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        for (int i = 0; i < LedgerHeader.Children.Count; i++)
        {
            var button = (Button)LedgerHeader.Children[i];
            Grid.SetColumn(button, i % count);
            Grid.SetRow(button, i / count);
            button.HorizontalContentAlignment = narrow ? HorizontalAlignment.Center
                : i < 2 ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            button.Padding = new Thickness(narrow ? 1 : 6, 5, narrow ? 1 : 6, 5);
            button.FontSize = narrow ? 11 : 12;
        }
    }

    private void OnPickDate(object sender, RoutedEventArgs e)
    {
        DatePopup.IsOpen = false;
        var box = sender == PickFromButton ? CustomFromBox : CustomToBox;
        DatePopup.PlacementTarget = box;
        RangeCalendar.DisplayMode = CalendarMode.Month;
        RangeCalendar.SelectedDate = DateTime.TryParseExact(box.Text.Trim(), "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
        RangeCalendar.DisplayDate = RangeCalendar.SelectedDate ?? DateTime.UtcNow.Date;
        DatePopup.IsOpen = true;
    }

    private void OnDatePicked(object sender, SelectionChangedEventArgs e)
    {
        if (!DatePopup.IsOpen || RangeCalendar.SelectedDate is not { } date) return;
        var text = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (DatePopup.PlacementTarget == CustomFromBox) viewModel.CustomFromText = text;
        else viewModel.CustomToText = text;
        DatePopup.IsOpen = false;
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
