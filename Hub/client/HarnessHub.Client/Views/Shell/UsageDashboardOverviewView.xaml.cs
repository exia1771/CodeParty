using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Shell;

public partial class UsageDashboardOverviewView : UserControl
{
    public static readonly DependencyProperty RankTitleMaxWidthProperty = DependencyProperty.Register(
        nameof(RankTitleMaxWidth), typeof(double), typeof(UsageDashboardOverviewView), new PropertyMetadata(340d));

    public double RankTitleMaxWidth
    {
        get => (double)GetValue(RankTitleMaxWidthProperty);
        private set => SetValue(RankTitleMaxWidthProperty, value);
    }

    private UsageDashboardViewModel? subscribedViewModel;
    private string? lastHeatmapRangeSignature;
    private bool pendingScrollToLatest;
    private int currentKpiMode = -1;
    private int currentPageMode = -1;

    public UsageDashboardOverviewView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    public void ApplyResponsiveMode(bool useCompactKpi, bool useCompactPage)
    {
        var kpiMode = useCompactKpi ? 1 : 0;
        if (kpiMode != currentKpiMode)
        {
            currentKpiMode = kpiMode;
            ApplyKpiLayout(useCompactKpi);
        }

        var pageMode = useCompactPage ? 1 : 0;
        if (pageMode != currentPageMode)
        {
            currentPageMode = pageMode;
            ApplyPageLayout(useCompactPage);
        }
    }

    private void ApplyKpiLayout(bool compact)
    {
        var valueFont = compact ? 21d : 26d;
        KpiTokenValueText.FontSize = valueFont;
        SummaryCostValueText.FontSize = valueFont;
        KpiTurnValueText.FontSize = valueFont;
        KpiCacheHitValueText.FontSize = valueFont;

        if (compact)
        {
            KpiCol0.Width = new GridLength(1, GridUnitType.Star);
            KpiCol1.Width = new GridLength(1, GridUnitType.Star);
            KpiCol2.Width = new GridLength(0);
            KpiCol3.Width = new GridLength(0);

            Grid.SetColumn(FirstKpiCard, 0); Grid.SetRow(FirstKpiCard, 0);
            FirstKpiCard.BorderThickness = new Thickness(0, 0, 1, 1);
            FirstKpiCard.Padding = new Thickness(12, 9, 12, 9);

            Grid.SetColumn(CostKpiCard, 1); Grid.SetRow(CostKpiCard, 0);
            CostKpiCard.BorderThickness = new Thickness(0, 0, 0, 1);
            CostKpiCard.Padding = new Thickness(12, 9, 12, 9);

            Grid.SetColumn(TurnKpiCard, 0); Grid.SetRow(TurnKpiCard, 1);
            TurnKpiCard.BorderThickness = new Thickness(0, 0, 1, 0);
            TurnKpiCard.Padding = new Thickness(12, 9, 12, 9);

            Grid.SetColumn(CacheHitKpiCard, 1); Grid.SetRow(CacheHitKpiCard, 1);
            CacheHitKpiCard.BorderThickness = new Thickness(0);
            CacheHitKpiCard.Padding = new Thickness(12, 9, 12, 9);
        }
        else
        {
            KpiCol0.Width = new GridLength(1, GridUnitType.Star);
            KpiCol1.Width = new GridLength(1, GridUnitType.Star);
            KpiCol2.Width = new GridLength(1, GridUnitType.Star);
            KpiCol3.Width = new GridLength(1, GridUnitType.Star);

            Grid.SetColumn(FirstKpiCard, 0); Grid.SetRow(FirstKpiCard, 0);
            FirstKpiCard.BorderThickness = new Thickness(0, 0, 1, 0);
            FirstKpiCard.Padding = new Thickness(20, 16, 20, 16);

            Grid.SetColumn(CostKpiCard, 1); Grid.SetRow(CostKpiCard, 0);
            CostKpiCard.BorderThickness = new Thickness(0, 0, 1, 0);
            CostKpiCard.Padding = new Thickness(20, 16, 20, 16);

            Grid.SetColumn(TurnKpiCard, 2); Grid.SetRow(TurnKpiCard, 0);
            TurnKpiCard.BorderThickness = new Thickness(0, 0, 1, 0);
            TurnKpiCard.Padding = new Thickness(20, 16, 20, 16);

            Grid.SetColumn(CacheHitKpiCard, 3); Grid.SetRow(CacheHitKpiCard, 0);
            CacheHitKpiCard.BorderThickness = new Thickness(0);
            CacheHitKpiCard.Padding = new Thickness(20, 16, 20, 16);
        }
    }

    private void ApplyPageLayout(bool compact)
    {
        RankTitleMaxWidth = compact ? 160d : 340d;

        if (compact)
        {
            KpiSurfaceCard.Margin = new Thickness(0, 0, 0, 8);
            KpiFooterNotice.Padding = new Thickness(12, 6, 12, 6);
            HeatmapCard.Padding = new Thickness(12, 10, 12, 10);
            HeatmapCard.Margin = new Thickness(0, 0, 0, 8);
            HeatmapChart.MinHeight = 124d;
            HeatmapLegend.Visibility = Visibility.Collapsed;
            HeatmapHeaderSeparator.Visibility = Visibility.Collapsed;
            RankingHeaderDock.Margin = new Thickness(12, 10, 12, 6);
            RankingColumnHeaders.Visibility = Visibility.Collapsed;
            RankingQuickFilterBar.Padding = new Thickness(12, 7, 12, 7);
        }
        else
        {
            KpiSurfaceCard.Margin = new Thickness(0, 0, 0, 14);
            KpiFooterNotice.Padding = new Thickness(20, 8, 20, 8);
            HeatmapCard.Padding = new Thickness(20, 15, 20, 16);
            HeatmapCard.Margin = new Thickness(0, 0, 0, 14);
            HeatmapChart.MinHeight = 196d;
            HeatmapLegend.Visibility = Visibility.Visible;
            HeatmapHeaderSeparator.Visibility = Visibility.Visible;
            RankingHeaderDock.Margin = new Thickness(20, 14, 20, 8);
            RankingColumnHeaders.Visibility = Visibility.Visible;
            RankingQuickFilterBar.Padding = new Thickness(20, 10, 20, 10);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as UsageDashboardViewModel);
        SyncHeatmapRangeAndScrollIfNeeded();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachViewModel();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsLoaded)
            return;

        AttachViewModel(e.NewValue as UsageDashboardViewModel);
        SyncHeatmapRangeAndScrollIfNeeded();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
            SyncHeatmapRangeAndScrollIfNeeded();
    }

    private void AttachViewModel(UsageDashboardViewModel? next)
    {
        if (ReferenceEquals(subscribedViewModel, next))
            return;

        DetachViewModel();
        subscribedViewModel = next;
        lastHeatmapRangeSignature = null;
        pendingScrollToLatest = false;
        if (subscribedViewModel is not null)
            subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void DetachViewModel()
    {
        if (subscribedViewModel is null)
            return;

        subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        subscribedViewModel = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(UsageDashboardViewModel.HeatmapChartWeeks)
                or nameof(UsageDashboardViewModel.HasChartContent))
        {
            SyncHeatmapRangeAndScrollIfNeeded();
        }
    }

    private void SyncHeatmapRangeAndScrollIfNeeded()
    {
        var vm = subscribedViewModel;
        if (vm is null || !vm.HasChartContent)
        {
            lastHeatmapRangeSignature = null;
            pendingScrollToLatest = false;
            return;
        }

        var weeks = vm.HeatmapChartWeeks;
        var signature = GetHeatmapRangeSignature(weeks);
        if (weeks.Count <= 6)
        {
            lastHeatmapRangeSignature = signature;
            pendingScrollToLatest = false;
            return;
        }

        if (!string.Equals(signature, lastHeatmapRangeSignature, StringComparison.Ordinal))
        {
            lastHeatmapRangeSignature = signature;
            pendingScrollToLatest = true;
        }

        if (pendingScrollToLatest && IsLoaded && IsVisible)
            ScheduleScrollHeatmapToLatest();
    }

    private void ScheduleScrollHeatmapToLatest()
    {
        if (HeatmapScroll is null)
            return;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!pendingScrollToLatest || !IsLoaded || !IsVisible || HeatmapScroll is null
                || subscribedViewModel is not { HasChartContent: true, HeatmapChartWeeks.Count: > 6 })
            {
                return;
            }

            HeatmapScroll.UpdateLayout();
            HeatmapScroll.ScrollToRightEnd();
            pendingScrollToLatest = false;
        });
    }

    private static string? GetHeatmapRangeSignature(IReadOnlyList<UsageHeatmapWeek>? weeks)
    {
        if (weeks is null || weeks.Count == 0)
            return null;

        var firstWeek = weeks[0];
        var lastWeek = weeks[^1];
        var firstKey = firstWeek.Days.Count > 0 ? firstWeek.Days[0].Key : firstWeek.WeekStartLabel;
        var lastKey = lastWeek.Days.Count > 0 ? lastWeek.Days[^1].Key : lastWeek.WeekStartLabel;
        return $"{weeks.Count}:{firstKey}:{lastKey}";
    }

    private void OnChartItemMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement element)
            return;

        var model = element.DataContext switch
        {
            UsageBarItem item => item.RichTooltip ?? ChartHover.FromPlainText(item.Title, item.TooltipText),
            UsageHeatmapCell cell => cell.RichTooltip ?? ChartHover.FromPlainText(cell.ShortLabel, cell.TooltipText),
            _ => null
        };
        if (model is not null)
            ChartHover.RaiseHover(element, model, new Point(element.ActualWidth / 2d, 0));
    }

    private void OnChartItemMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is UIElement ui)
            ChartHover.RaiseHover(ui, null, default);
    }
}
