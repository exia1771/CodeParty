using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;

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
        // Bottom placement can right-align wide menus according to the Windows handedness setting.
        DatePopup.CustomPopupPlacementCallback = static (size, target, _) =>
        [
            new(new Point(0, target.Height), PopupPrimaryAxis.Horizontal),
            new(new Point(0, -size.Height), PopupPrimaryAxis.Horizontal)
        ];
        HubWindowChrome.EnableEscapeClose(this);
        wideColumns = LedgerHeader.ColumnDefinitions.Select(column => column.Width).ToArray();
        DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        ChartHover.AddHoverChangedHandler(RootLayoutGrid, OnChartHoverChanged);
        DashboardScroll.ScrollChanged += OnDashboardScrollChanged;
        MouseLeave += OnWindowMouseLeave;
        Deactivated += OnWindowDeactivated;
        PreviewMouseDown += (_, _) => ActivityView.ClosePopup();
        LocationChanged += (_, _) =>
        {
            ActivityView.ClosePopup();
            DatePopup.IsOpen = false;
        };
        PreviewGotKeyboardFocus += (_, _) => ActivityView.ClosePopup();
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
            DatePopup.IsOpen = false;
        };
        SizeChanged += (_, args) =>
        {
            HideOverlays();
            DatePopup.IsOpen = false;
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
        var topSafe = DashboardScroll.TranslatePoint(new Point(), RootLayoutGrid).Y + 6d;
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
        ActivityView.ClosePopup();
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
        if (ActivityView.ClosePopup() || QuotaGrid.ClosePopup()) e.Handled = true;
        else if (DatePopup.IsOpen)
        {
            CloseDateRange();
            e.Handled = true;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UsageDashboardViewModel.TimePresetOptions))
        {
            // Localization replaces the picker lists. Restore the selected records after WPF
            // has finished resetting the item collections, including translated “All” rows.
            Dispatcher.InvokeAsync(() =>
            {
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
        else if (e.PropertyName == nameof(UsageDashboardViewModel.LedgerDayLoading))
        {
            // A different selection must not display stale totals. Hold the occupied
            // space while its rows are in flight so the scroll viewer cannot jump.
            LedgerCard.MinHeight = viewModel.LedgerDayLoading ? LedgerCard.ActualHeight : 0;
            LedgerMetrics.MinHeight = viewModel.LedgerDayLoading ? LedgerMetrics.ActualHeight : 0;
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
        var inset = width < 750 ? 10 : Math.Clamp(width * .0225, 16, 34);
        // Inset the whole filter row so the joined calendar clears the cards' left border.
        DashboardFilters.Margin = new Thickness(inset + 8, 10, inset, 0);
        ScrollContentHost.Margin = new Thickness(inset, 4, inset, 14);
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

    private void OnDateKey(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is not (Key.Down or Key.F4)) return;
        e.Handled = true;
        if (!e.IsRepeat) OnOpenDateRange(sender, e);
    }

    private void OnOpenDateRange(object sender, RoutedEventArgs e)
    {
        if (DatePopup.IsOpen) { CloseDateRange(); return; }
        HideOverlays();
        DatePicker.Prepare(ActualWidth < 610);
        DatePopup.IsOpen = true;
    }

    private void OnDatePopupOpened(object? sender, EventArgs e)
    {
        PickerDropDown.Watch(TimePresetSelector, DatePopup, () => DatePopup.IsOpen = false);
        DatePicker.Join(TimePresetSelector, OverviewCard, QuotaGrid, LedgerCard);
        DatePicker.FocusCurrentDay();
    }

    private void OnDateRangeDismissed(object? sender, EventArgs e) => CloseDateRange();

    private void CloseDateRange()
    {
        DatePopup.IsOpen = false;
        TimePresetSelector.Focus();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
