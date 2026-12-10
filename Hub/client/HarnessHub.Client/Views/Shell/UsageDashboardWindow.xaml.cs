using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Shell;

public partial class UsageDashboardWindow : Window
{
    public static readonly DependencyProperty RankTitleMaxWidthProperty = DependencyProperty.Register(
        nameof(RankTitleMaxWidth), typeof(double), typeof(UsageDashboardWindow), new PropertyMetadata(340d));

    public double RankTitleMaxWidth
    {
        get => (double)GetValue(RankTitleMaxWidthProperty);
        private set => SetValue(RankTitleMaxWidthProperty, value);
    }

    private readonly UsageDashboardViewModel viewModel;
    private int currentHeaderMode = -1;
    private int currentKpiMode = -1;
    private int currentTrendsMode = -1;
    private int currentDetailsMode = -1;
    private bool forceShowExtraTableColumns;

    public UsageDashboardWindow(UsageDashboardViewModel viewModel, Action<Window>? applyTitleBar = null)
    {
        InitializeComponent();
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
            ScrollHeatmapToLatestIfNeeded();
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

    private void OnChartItemMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            var model = element.DataContext switch
            {
                UsageBarItem item => item.RichTooltip ?? ChartHover.FromPlainText(item.Title, item.TooltipText),
                UsageHeatmapCell cell => cell.RichTooltip ?? ChartHover.FromPlainText(cell.ShortLabel, cell.TooltipText),
                _ => null
            };
            if (model is not null) ChartHover.RaiseHover(element, model, new Point(element.ActualWidth / 2d, 0));
        }
    }

    private void OnChartItemMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is UIElement ui)
            ChartHover.RaiseHover(ui, null, default);
    }

    private void OnDashboardScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.VerticalChange) > 0.1 || Math.Abs(e.HorizontalChange) > 0.1)
            ChartTooltipOverlay.Hide();
    }

    private void OnWindowMouseLeave(object sender, MouseEventArgs e) => ChartTooltipOverlay.Hide();

    private void OnWindowDeactivated(object? sender, EventArgs e) => ChartTooltipOverlay.Hide();

    private void OnDetailsTableItemsSourceChanged(object? sender, EventArgs e) => SyncTableSortIndicators();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(UsageDashboardViewModel.TableSortColumn)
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
            or nameof(UsageDashboardViewModel.TrendChartStyle)
            or nameof(UsageDashboardViewModel.ExchangeRateSnapshot)
            or nameof(UsageDashboardViewModel.BarItems)
            || (e.PropertyName is nameof(UsageDashboardViewModel.IsLoading) && viewModel.IsLoading))
        {
            ChartTooltipOverlay.Hide();
            if (e.PropertyName == nameof(UsageDashboardViewModel.ActiveTab))
                DashboardScroll.ScrollToTop();
        }
        else if (e.PropertyName is nameof(UsageDashboardViewModel.HeatmapChartWeeks))
        {
            ScrollHeatmapToLatestIfNeeded();
        }
    }

    private void ScrollHeatmapToLatestIfNeeded()
    {
        if (HeatmapScroll is null || viewModel.HeatmapChartWeeks.Count <= 6) return;
        Dispatcher.BeginInvoke(() => HeatmapScroll.ScrollToRightEnd());
    }

    internal void SyncCostColumnHeader()
    {
        if (CostColumn is not null)
            CostColumn.Header = viewModel.CostColumnHeader;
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

        // 1. Dedicated TitleBar stays visible at every width; ToolbarPanel switches cleanly between
        //    1-row (>= 820px) and compact 2-row (< 820px, tighter padding below 520px) so 460px first screen stays intact.
        var headerMode = effectiveWidth < 520 ? 2 : effectiveWidth < 820 ? 1 : 0;
        if (headerMode != currentHeaderMode)
        {
            currentHeaderMode = headerMode;

            ModelSelector.MaxWidth = headerMode == 0 ? 300d : headerMode == 1 ? 168d : 106d;

            var compactNavPadding = headerMode == 2 ? new Thickness(8, 0, 8, 0) : new Thickness(11, 0, 11, 0);
            OverviewTabButton.Padding = compactNavPadding;
            TrendsTabButton.Padding = compactNavPadding;
            DetailsTabButton.Padding = compactNavPadding;
            RequestsTabButton.Padding = compactNavPadding;

            ToolbarPanel.Margin = headerMode == 2 ? new Thickness(12, 4, 12, 5) : new Thickness(14, 6, 14, 6);
            WindowTitleBadge.Margin = headerMode == 2 ? new Thickness(12, 0, 0, 0) : new Thickness(14, 0, 0, 0);

            var pagePad = headerMode == 2 ? 12d : 16d;
            StatusBannerHost.Margin = new Thickness(pagePad, headerMode == 2 ? 8d : 12d, pagePad, 0);
            ScrollContentHost.Margin = new Thickness(pagePad, 0, pagePad, headerMode == 2 ? 10d : pagePad);
            DetailsViewHost.Margin = new Thickness(pagePad, 0, pagePad, pagePad);
            RequestsViewHost.Margin = new Thickness(pagePad, 0, pagePad, pagePad);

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
        }

        // 2. Unified KPI summary strip: 4x1 on wide screens (>= 900px), always 2x2 on medium/narrow screens (420..899px)
        //    so all 4 KPIs + the heatmap stay visible together on narrow windows.
        var kpiMode = effectiveWidth < 900 ? 1 : 0;
        if (kpiMode != currentKpiMode)
        {
            currentKpiMode = kpiMode;
            var kpiValueFont = kpiMode == 1 ? 21d : 25d;
            KpiTokenValueText.FontSize = kpiValueFont;
            SummaryCostValueText.FontSize = kpiValueFont;
            KpiTurnValueText.FontSize = kpiValueFont;
            KpiCacheHitValueText.FontSize = kpiValueFont;

            if (kpiMode == 1)
            {
                KpiCol0.Width = new GridLength(1, GridUnitType.Star);
                KpiCol1.Width = new GridLength(1, GridUnitType.Star);
                KpiCol2.Width = new GridLength(0);
                KpiCol3.Width = new GridLength(0);

                Grid.SetColumn(FirstKpiCard, 0); Grid.SetRow(FirstKpiCard, 0);
                FirstKpiCard.BorderThickness = new Thickness(0, 0, 1, 1);
                FirstKpiCard.Padding = new Thickness(12, 8, 12, 8);

                Grid.SetColumn(CostKpiCard, 1); Grid.SetRow(CostKpiCard, 0);
                CostKpiCard.BorderThickness = new Thickness(0, 0, 0, 1);
                CostKpiCard.Padding = new Thickness(12, 8, 12, 8);

                Grid.SetColumn(TurnKpiCard, 0); Grid.SetRow(TurnKpiCard, 1);
                TurnKpiCard.BorderThickness = new Thickness(0, 0, 1, 0);
                TurnKpiCard.Padding = new Thickness(12, 8, 12, 8);

                Grid.SetColumn(CacheHitKpiCard, 1); Grid.SetRow(CacheHitKpiCard, 1);
                CacheHitKpiCard.BorderThickness = new Thickness(0);
                CacheHitKpiCard.Padding = new Thickness(12, 8, 12, 8);
            }
            else
            {
                KpiCol0.Width = new GridLength(1, GridUnitType.Star);
                KpiCol1.Width = new GridLength(1, GridUnitType.Star);
                KpiCol2.Width = new GridLength(1, GridUnitType.Star);
                KpiCol3.Width = new GridLength(1, GridUnitType.Star);

                Grid.SetColumn(FirstKpiCard, 0); Grid.SetRow(FirstKpiCard, 0);
                FirstKpiCard.BorderThickness = new Thickness(0, 0, 1, 0);
                FirstKpiCard.Padding = new Thickness(18, 15, 18, 15);

                Grid.SetColumn(CostKpiCard, 1); Grid.SetRow(CostKpiCard, 0);
                CostKpiCard.BorderThickness = new Thickness(0, 0, 1, 0);
                CostKpiCard.Padding = new Thickness(18, 15, 18, 15);

                Grid.SetColumn(TurnKpiCard, 2); Grid.SetRow(TurnKpiCard, 0);
                TurnKpiCard.BorderThickness = new Thickness(0, 0, 1, 0);
                TurnKpiCard.Padding = new Thickness(18, 15, 18, 15);

                Grid.SetColumn(CacheHitKpiCard, 3); Grid.SetRow(CacheHitKpiCard, 0);
                CacheHitKpiCard.BorderThickness = new Thickness(0);
                CacheHitKpiCard.Padding = new Thickness(18, 15, 18, 15);
            }
        }

        // 3. Trends bottom row: Daily Activity + Input/Output Donut side-by-side at >= 760px, stacked below.
        var trendsMode = effectiveWidth < 760 ? 1 : 0;
        if (trendsMode != currentTrendsMode)
        {
            currentTrendsMode = trendsMode;
            RankTitleMaxWidth = trendsMode == 1 ? 160d : 340d;
            if (trendsMode == 1)
            {
                TrendsCol0.Width = new GridLength(1, GridUnitType.Star);
                TrendsSpacer.Width = new GridLength(0);
                TrendsCol2.Width = new GridLength(0);
                Grid.SetColumn(VerticalBarCard, 0); Grid.SetRow(VerticalBarCard, 0);
                Grid.SetColumn(SplitDonutCard, 0); Grid.SetRow(SplitDonutCard, 1);
                TrendChart.Height = 200;
                StackedColumnChart.Height = 200;
                KpiSurfaceCard.Margin = new Thickness(0, 0, 0, 8);
                HeatmapCard.Padding = new Thickness(12, 8, 12, 8);
                HeatmapCard.Margin = new Thickness(0, 0, 0, 8);
                HeatmapChart.MinHeight = 124;
                RankingHeaderDock.Margin = new Thickness(12, 8, 12, 6);
                RankingQuickFilterBar.Padding = new Thickness(12, 5, 12, 5);
                HeatmapLegend.Visibility = Visibility.Collapsed;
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
                KpiSurfaceCard.Margin = new Thickness(0, 0, 0, 14);
                HeatmapCard.Padding = new Thickness(18, 15, 18, 15);
                HeatmapCard.Margin = new Thickness(0, 0, 0, 14);
                HeatmapChart.MinHeight = 186;
                RankingHeaderDock.Margin = new Thickness(18, 14, 18, 12);
                RankingQuickFilterBar.Padding = new Thickness(18, 9, 18, 9);
                HeatmapLegend.Visibility = Visibility.Visible;
            }
        }

        // 4. Details table narrow mode: hide low-frequency duration/throughput columns by default under 760px with 1-click toggle.
        var detailsMode = effectiveWidth < 760 ? 1 : 0;
        if (detailsMode != currentDetailsMode)
        {
            currentDetailsMode = detailsMode;
            ApplyDetailsColumnVisibility(detailsMode == 1);
        }

        RequestsViewHost.ApplyResponsiveMode(kpiMode == 1, detailsMode == 1);
    }

    private void ApplyDetailsColumnVisibility(bool isNarrow)
    {
        var showExtra = !isNarrow || forceShowExtraTableColumns;
        var vis = showExtra ? Visibility.Visible : Visibility.Collapsed;
        AvgTurnColumn.Visibility = vis;
        ThroughputColumn.Visibility = vis;
        CacheHitColumn.Visibility = vis;
        ToggleExtraColumnsButton.Visibility = isNarrow ? Visibility.Visible : Visibility.Collapsed;
        ToggleExtraColumnsButton.Content = forceShowExtraTableColumns ? Loc.T("Usage.0340") : Loc.T("Usage.0327");
        StatusLegend.Visibility = isNarrow ? Visibility.Collapsed : Visibility.Visible;
    }
}
