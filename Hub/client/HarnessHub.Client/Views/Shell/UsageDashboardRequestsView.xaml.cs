using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Shell;

public partial class UsageDashboardRequestsView : UserControl
{
    private bool compactKpi;
    private bool narrowTable;
    private bool forceShowExtraColumns;

    public UsageDashboardRequestsView()
    {
        InitializeComponent();
        DataContextChanged += (_, args) => BindCostHeaders(args.NewValue);
        Loaded += (_, _) => BindCostHeaders(DataContext);
    }

    public void ApplyResponsiveMode(bool useCompactKpi, bool useNarrowTable)
    {
        if (compactKpi != useCompactKpi)
        {
            compactKpi = useCompactKpi;
            ApplyKpiLayout(compactKpi);
        }

        if (narrowTable != useNarrowTable)
        {
            narrowTable = useNarrowTable;
            ApplyColumnVisibility();
        }
    }

    private void BindCostHeaders(object? dataContext)
    {
        if (dataContext is not UsageDashboardViewModel) return;
        BindingOperations.SetBinding(ReqCostColumn, DataGridColumn.HeaderProperty,
            new Binding(nameof(UsageDashboardViewModel.RequestCostTitle)) { Source = dataContext, Mode = BindingMode.OneWay });
        BindingOperations.SetBinding(GroupCostColumn, DataGridColumn.HeaderProperty,
            new Binding(nameof(UsageDashboardViewModel.RequestCostTitle)) { Source = dataContext, Mode = BindingMode.OneWay });
    }

    private void OnToggleExtraColumnsClick(object sender, RoutedEventArgs e)
    {
        forceShowExtraColumns = !forceShowExtraColumns;
        ApplyColumnVisibility();
    }

    private void ApplyKpiLayout(bool compact)
    {
        var valueSize = compact ? 20d : 25d;
        ReqCountValueText.FontSize = valueSize;
        ReqTokenValueText.FontSize = valueSize;
        ReqCostValueText.FontSize = valueSize;
        ReqLatencyValueText.FontSize = valueSize;
        ReqCacheHitValueText.FontSize = valueSize;

        if (compact)
        {
            ReqKpiCol0.Width = new GridLength(1, GridUnitType.Star);
            ReqKpiCol1.Width = new GridLength(1, GridUnitType.Star);
            ReqKpiCol2.Width = new GridLength(0);
            ReqKpiCol3.Width = new GridLength(0);
            ReqKpiCol4.Width = new GridLength(0);

            Grid.SetColumn(ReqCountCard, 0); Grid.SetRow(ReqCountCard, 0);
            ReqCountCard.BorderThickness = new Thickness(0, 0, 1, 1);
            ReqCountCard.Padding = new Thickness(12, 8, 12, 8);

            Grid.SetColumn(ReqTokenCard, 1); Grid.SetRow(ReqTokenCard, 0);
            ReqTokenCard.BorderThickness = new Thickness(0, 0, 0, 1);
            ReqTokenCard.Padding = new Thickness(12, 8, 12, 8);

            Grid.SetColumn(ReqCostCard, 0); Grid.SetRow(ReqCostCard, 1);
            ReqCostCard.BorderThickness = new Thickness(0, 0, 1, 1);
            ReqCostCard.Padding = new Thickness(12, 8, 12, 8);

            Grid.SetColumn(ReqLatencyCard, 1); Grid.SetRow(ReqLatencyCard, 1);
            ReqLatencyCard.BorderThickness = new Thickness(0, 0, 0, 1);
            ReqLatencyCard.Padding = new Thickness(12, 8, 12, 8);

            Grid.SetColumn(ReqCacheHitCard, 0); Grid.SetRow(ReqCacheHitCard, 2);
            Grid.SetColumnSpan(ReqCacheHitCard, 2);
            ReqCacheHitCard.BorderThickness = new Thickness(0);
            ReqCacheHitCard.Padding = new Thickness(12, 8, 12, 8);
        }
        else
        {
            ReqKpiCol0.Width = new GridLength(1, GridUnitType.Star);
            ReqKpiCol1.Width = new GridLength(1, GridUnitType.Star);
            ReqKpiCol2.Width = new GridLength(1, GridUnitType.Star);
            ReqKpiCol3.Width = new GridLength(1, GridUnitType.Star);
            ReqKpiCol4.Width = new GridLength(1, GridUnitType.Star);

            Grid.SetColumn(ReqCountCard, 0); Grid.SetRow(ReqCountCard, 0);
            ReqCountCard.BorderThickness = new Thickness(0, 0, 1, 0);
            ReqCountCard.Padding = new Thickness(18, 14, 18, 14);

            Grid.SetColumn(ReqTokenCard, 1); Grid.SetRow(ReqTokenCard, 0);
            ReqTokenCard.BorderThickness = new Thickness(0, 0, 1, 0);
            ReqTokenCard.Padding = new Thickness(18, 14, 18, 14);

            Grid.SetColumn(ReqCostCard, 2); Grid.SetRow(ReqCostCard, 0);
            ReqCostCard.BorderThickness = new Thickness(0, 0, 1, 0);
            ReqCostCard.Padding = new Thickness(18, 14, 18, 14);

            Grid.SetColumn(ReqLatencyCard, 3); Grid.SetRow(ReqLatencyCard, 0);
            ReqLatencyCard.BorderThickness = new Thickness(0, 0, 1, 0);
            ReqLatencyCard.Padding = new Thickness(18, 14, 18, 14);

            Grid.SetColumn(ReqCacheHitCard, 4); Grid.SetRow(ReqCacheHitCard, 0);
            Grid.SetColumnSpan(ReqCacheHitCard, 1);
            ReqCacheHitCard.BorderThickness = new Thickness(0);
            ReqCacheHitCard.Padding = new Thickness(18, 14, 18, 14);
        }
    }

    private void ApplyColumnVisibility()
    {
        var showExtra = !narrowTable || forceShowExtraColumns;
        var vis = showExtra ? Visibility.Visible : Visibility.Collapsed;

        ReqTimeColumn.Visibility = vis;
        ReqInputColumn.Visibility = vis;
        ReqOutputColumn.Visibility = vis;
        ReqCacheReadColumn.Visibility = vis;
        ReqDurationColumn.Visibility = vis;
        ReqTtftColumn.Visibility = vis;
        ReqHttpColumn.Visibility = vis;

        GroupInputColumn.Visibility = vis;
        GroupOutputColumn.Visibility = vis;
        GroupCacheReadColumn.Visibility = vis;
        GroupDurationColumn.Visibility = vis;
        GroupTtftColumn.Visibility = vis;

        var label = forceShowExtraColumns
            ? Loc.T("Usage.Requests.ToggleColumnsCompact")
            : Loc.T("Usage.Requests.ToggleColumns");
        ToggleExtraReqColumnsButton.Visibility = narrowTable ? Visibility.Visible : Visibility.Collapsed;
        ToggleExtraReqColumnsButton.Content = label;
        AutomationProperties.SetName(ToggleExtraReqColumnsButton, label);
    }
}
