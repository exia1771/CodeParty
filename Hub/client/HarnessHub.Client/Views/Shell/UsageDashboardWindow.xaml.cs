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
    public static readonly DependencyProperty ShowTableBarsProperty = DependencyProperty.Register(
        nameof(ShowTableBars), typeof(bool), typeof(UsageDashboardWindow));

    public bool ShowTableBars
    {
        get => (bool)GetValue(ShowTableBarsProperty);
        private set => SetValue(ShowTableBarsProperty, value);
    }

    private readonly UsageDashboardViewModel viewModel;
    private int currentHeaderMode = -1;
    private int currentTrendsMode = -1;
    private bool forceShowExtraTableColumns;

    public UsageDashboardWindow(UsageDashboardViewModel viewModel, Action<Window>? applyTitleBar = null)
    {
        InitializeComponent();
        HubWindowChrome.EnableEscapeClose(this);
        this.viewModel = viewModel;
        DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        ChartHover.AddHoverChangedHandler(RootLayoutGrid, OnChartHoverChanged);
        DashboardScroll.ScrollChanged += OnDashboardScrollChanged;
        MouseLeave += OnWindowMouseLeave;
        Deactivated += OnWindowDeactivated;
        var itemsSourceDesc = DependencyPropertyDescriptor.FromProperty(ItemsControl.ItemsSourceProperty, typeof(DataGrid));
        itemsSourceDesc?.AddValueChanged(DetailsTable, OnDetailsTableItemsSourceChanged);
        if (applyTitleBar is not null)
            SourceInitialized += (_, _) => applyTitleBar(this);
        Loaded += (_, _) =>
        {
            ApplyResponsiveLayout(ActualWidth);
            SyncTableSortIndicators();
            SyncCostColumnHeader();
            _ = viewModel.EnsureLoadedAsync();
        };
        Closed += (_, _) =>
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ChartHover.RemoveHoverChangedHandler(RootLayoutGrid, OnChartHoverChanged);
            DashboardScroll.ScrollChanged -= OnDashboardScrollChanged;
            MouseLeave -= OnWindowMouseLeave;
            Deactivated -= OnWindowDeactivated;
            itemsSourceDesc?.RemoveValueChanged(DetailsTable, OnDetailsTableItemsSourceChanged);
        };
        SizeChanged += (_, args) =>
        {
            ChartTooltipOverlay.Hide();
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
            ChartTooltipOverlay.Hide();
    }

    private void OnWindowMouseLeave(object sender, MouseEventArgs e) => ChartTooltipOverlay.Hide();

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        ChartTooltipOverlay.Hide();
        QuotasViewHost.CloseAbout();
    }

    private void OnClearQuotaSearch(object sender, RoutedEventArgs e) => QuotaSearchBox.Focus();

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || QuotasTabButton.IsChecked != true || Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Escape && QuotasViewHost.CloseAbout(restoreFocus: true))
            e.Handled = true;
        else if (e.Key is Key.OemQuestion or Key.Divide && !QuotaSearchBox.IsKeyboardFocusWithin
                 && !QuotaHarnessSelector.IsDropDownOpen && !QuotaTeamSelector.IsDropDownOpen && !QuotasViewHost.SortOpen)
        {
            QuotasViewHost.CloseAbout();
            QuotaSearchBox.Focus();
            QuotaSearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void OnDetailsTableItemsSourceChanged(object? sender, EventArgs e) => SyncTableSortIndicators();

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
        else if (e.PropertyName is nameof(UsageDashboardViewModel.TableSortColumn)
            or nameof(UsageDashboardViewModel.TableSortDescending)
            or nameof(UsageDashboardViewModel.TableScope)
            or nameof(UsageDashboardViewModel.TableRows))
        {
            SyncTableSortIndicators();
        }
        else if (e.PropertyName is nameof(UsageDashboardViewModel.SelectedDisplayCurrency)
            or nameof(UsageDashboardViewModel.CostColumnHeader))
        {
            SyncCostColumnHeader();
            ChartTooltipOverlay.Hide();
        }
        else if (e.PropertyName is nameof(UsageDashboardViewModel.ActiveTab)
            or nameof(UsageDashboardViewModel.ShowPeriodAction)
            or nameof(UsageDashboardViewModel.TrendChartStyle)
            or nameof(UsageDashboardViewModel.ExchangeRateSnapshot)
            or nameof(UsageDashboardViewModel.BarItems)
            || (e.PropertyName is nameof(UsageDashboardViewModel.IsLoading) && viewModel.IsLoading))
        {
            ChartTooltipOverlay.Hide();
            if (e.PropertyName == nameof(UsageDashboardViewModel.ActiveTab))
            {
                QuotasViewHost.CloseAbout();
                DatePopup.IsOpen = false;
                DashboardScroll.ScrollToTop();
            }
        }
    }

    internal void SyncCostColumnHeader()
    {
        if (CostColumn is not null)
            CostColumn.Header = viewModel.CostColumnHeader;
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

    private void OnToggleExtraColumnsClick(object sender, RoutedEventArgs e)
    {
        forceShowExtraTableColumns = !forceShowExtraTableColumns;
        ApplyDetailsColumnVisibility(ActualWidth < 760);
    }

    private void OnDetailsTableSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (!string.IsNullOrWhiteSpace(e.Column.SortMemberPath)
            && Enum.TryParse<UsageTableSortColumn>(e.Column.SortMemberPath, ignoreCase: true, out var column))
        {
            viewModel.ToggleTableSort(column);
            SyncTableSortIndicators();
        }
    }

    internal void SyncTableSortIndicators()
    {
        if (DetailsTable is null) return;
        var activeName = viewModel.TableSortColumn.ToString();
        var direction = viewModel.TableSortDescending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        foreach (var col in DetailsTable.Columns)
        {
            col.SortDirection = string.Equals(col.SortMemberPath, activeName, StringComparison.OrdinalIgnoreCase)
                ? direction
                : null;
        }
    }

    internal void ApplyResponsiveLayout(double width)
    {
        var effectiveWidth = width > 0 ? width : Width;

        // Dedicated TitleBar stays visible at every width; ToolbarPanel switches cleanly between
        //    1-row (>= 960px) and compact 2-row (< 960px, tighter padding below 560px) so 460px first screen stays intact.
        var headerMode = effectiveWidth < 560 ? 2 : effectiveWidth < 960 ? 1 : 0;
        if (headerMode != currentHeaderMode)
        {
            currentHeaderMode = headerMode;

            FilterWrapPanel.HorizontalAlignment = headerMode == 0 ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
            FilterWrapPanel.Width = headerMode == 0 ? 442 : double.NaN;
            ModelSelector.MaxWidth = headerMode == 2 ? 106 : 300;
            FilterWrapPanel.ColumnDefinitions[2].Width = headerMode == 2 ? new GridLength(106) : new GridLength(1.15, GridUnitType.Star);
            foreach (var selector in new[] { TimePresetSelector, FriendSelector, ModelSelector })
            {
                selector.Padding = headerMode == 2 ? new Thickness(7, 0, 6, 0) : new Thickness(10, 0, 8, 0);
                selector.FontSize = headerMode == 2 ? 12 : 13;
                ((FrameworkElement)selector.Tag).Visibility = headerMode == 2 ? Visibility.Collapsed : Visibility.Visible;
            }

            QuotaFilterPanel.HorizontalAlignment = FilterWrapPanel.HorizontalAlignment;
            QuotaFilterPanel.Width = FilterWrapPanel.Width;
            ActionsSeparator.Visibility = headerMode == 0 ? Visibility.Visible : Visibility.Collapsed;

            ToolbarPanel.Margin = headerMode == 0 ? new Thickness(12, 0, 20, 0) : new Thickness(10, 0, 10, 9);
            WindowTitleBadge.Margin = headerMode == 2 ? new Thickness(12, 0, 0, 0) : new Thickness(14, 0, 0, 0);

            var pagePad = headerMode == 2 ? 12d : headerMode == 1 ? 16d : 22d;
            StatusBannerHost.Margin = new Thickness(pagePad, headerMode == 2 ? 10d : 16d, pagePad, 0);
            ScrollContentHost.Margin = new Thickness(pagePad, 0, pagePad, headerMode == 2 ? 10d : pagePad);
            DetailsViewHost.Margin = new Thickness(pagePad, 0, pagePad, pagePad);
            RequestsViewHost.Margin = new Thickness(pagePad, 0, pagePad, pagePad);
            QuotasViewHost.QuotaPage.Margin = new Thickness(pagePad, 8, pagePad, pagePad);

            if (headerMode >= 1)
            {
                Grid.SetColumn(FilterWrapPanel, 0);
                Grid.SetRow(FilterWrapPanel, 1);
                Grid.SetColumnSpan(FilterWrapPanel, 3);
                FilterWrapPanel.Margin = new Thickness(0, headerMode == 2 ? 4d : 6d, 0, 0);
            }
            else
            {
                Grid.SetColumn(FilterWrapPanel, 1);
                Grid.SetRow(FilterWrapPanel, 0);
                Grid.SetColumnSpan(FilterWrapPanel, 1);
                FilterWrapPanel.Margin = new Thickness(0);
            }
            Grid.SetColumn(QuotaFilterPanel, Grid.GetColumn(FilterWrapPanel));
            Grid.SetRow(QuotaFilterPanel, Grid.GetRow(FilterWrapPanel));
            Grid.SetColumnSpan(QuotaFilterPanel, Grid.GetColumnSpan(FilterWrapPanel));
            QuotaFilterPanel.Margin = FilterWrapPanel.Margin;
        }

        var navInset = effectiveWidth < 480 ? 5 : headerMode == 2 ? 8 : 13;
        foreach (var tab in new[] { OverviewTabButton, TrendsTabButton, DetailsTabButton, RequestsTabButton, QuotasTabButton })
        {
            tab.Padding = new Thickness(navInset, 0, navInset, 0);
            tab.FontSize = effectiveWidth < 480 ? 12.5 : 14;
        }

        var stackSearch = effectiveWidth < 720;
        Grid.SetColumnSpan(QuotaHarnessSelector, stackSearch ? 2 : 1);
        Grid.SetRow(QuotaSearchHost, stackSearch ? 1 : 0);
        Grid.SetColumn(QuotaSearchHost, stackSearch ? 0 : 1);
        Grid.SetColumnSpan(QuotaSearchHost, stackSearch ? 2 : 1);
        QuotaSearchHost.Margin = stackSearch ? new Thickness(0, 5, 0, 0) : new Thickness(8, 0, 0, 0);

        var compactKpi = effectiveWidth < 900;
        QuotasViewHost.ApplyResponsiveMode(compactKpi, stackSearch);
        var compactPage = effectiveWidth < 760;
        OverviewViewHost.ApplyResponsiveMode(compactKpi, compactPage);
        RequestsViewHost.ApplyResponsiveMode(compactKpi, compactPage);

        // Stack the charts below 760 DIP and keep the primary columns in view.
        var trendsMode = compactPage ? 1 : 0;
        if (trendsMode != currentTrendsMode)
        {
            currentTrendsMode = trendsMode;
            ApplyDetailsColumnVisibility(compactPage);
            Grid.SetRow(TrendActions, trendsMode);
            Grid.SetColumn(TrendActions, 1 - trendsMode);
            Grid.SetColumnSpan(TrendActions, trendsMode + 1);
            TrendActions.Margin = trendsMode == 1 ? new Thickness(0, 10, 0, 0) : new Thickness();
            TrendActions.HorizontalAlignment = trendsMode == 1 ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            TrendChartCard.Padding = trendsMode == 1 ? new Thickness(12) : new Thickness(18, 15, 18, 15);

            if (trendsMode == 1)
            {
                TrendsCol0.Width = new GridLength(1, GridUnitType.Star);
                TrendsSpacer.Width = new GridLength(0);
                TrendsCol2.Width = new GridLength(0);
                Grid.SetColumn(VerticalBarCard, 0); Grid.SetRow(VerticalBarCard, 0);
                Grid.SetColumn(SplitDonutCard, 0); Grid.SetRow(SplitDonutCard, 1);
                TrendChart.Height = 200;
                StackedColumnChart.Height = 200;
            }
            else
            {
                TrendsCol0.Width = new GridLength(1.35, GridUnitType.Star);
                TrendsSpacer.Width = new GridLength(14);
                TrendsCol2.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetColumn(VerticalBarCard, 0); Grid.SetRow(VerticalBarCard, 0);
                Grid.SetColumn(SplitDonutCard, 2); Grid.SetRow(SplitDonutCard, 0);
                TrendChart.Height = 268;
                StackedColumnChart.Height = 268;
            }
        }

        ShowTableBars = effectiveWidth >= 1100;
    }

    private void ApplyDetailsColumnVisibility(bool isNarrow)
    {
        var showExtra = !isNarrow || forceShowExtraTableColumns;
        var vis = showExtra ? Visibility.Visible : Visibility.Collapsed;
        NameColumn.MinWidth = showExtra ? 132 : 101;
        TotalColumn.MinWidth = showExtra ? 82 : 66;
        TurnsColumn.MinWidth = showExtra ? 58 : 50;
        CostColumn.MinWidth = showExtra ? 90 : 84;
        StateColumn.MinWidth = showExtra ? 54 : 46;
        InputTokensColumn.Visibility = vis;
        OutputTokensColumn.Visibility = vis;
        RunCountColumn.Visibility = vis;
        AvgTurnColumn.Visibility = vis;
        ThroughputColumn.Visibility = vis;
        CacheHitColumn.Visibility = vis;
        ToggleExtraColumnsButton.Visibility = isNarrow ? Visibility.Visible : Visibility.Collapsed;
        ToggleExtraColumnsButton.Content = forceShowExtraTableColumns ? Loc.T("Usage.0340") : Loc.T("Usage.0327");
        StatusLegend.Visibility = isNarrow ? Visibility.Collapsed : Visibility.Visible;
    }
}
