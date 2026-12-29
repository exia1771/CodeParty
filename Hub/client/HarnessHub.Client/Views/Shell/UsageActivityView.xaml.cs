using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Shell;

public partial class UsageActivityView : UserControl
{
    private sealed record Tile(UsageActivityDay Day, string Label, double Height, bool Peak, double Tint)
    {
        public string Tooltip => Day.Tooltip;
    }

    private UsageDashboardViewModel? model;
    private UsageActivityPage? page;

    public UsageActivityView()
    {
        InitializeComponent();
        Loaded += (_, _) => Observe(DataContext as UsageDashboardViewModel);
        Unloaded += (_, _) => Observe(null);
        DataContextChanged += (_, _) => { if (IsLoaded) Observe(DataContext as UsageDashboardViewModel); };
        SizeChanged += (_, _) =>
        {
            var narrow = ActualWidth < 745;
            CalendarColumn.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(CalendarPanel, narrow ? 0 : 1);
            Grid.SetRow(CalendarPanel, narrow ? 1 : 0);
            CalendarPanel.BorderThickness = narrow ? new Thickness(0, 1, 0, 0) : new Thickness(1, 0, 0, 0);
            CalendarPanel.Padding = narrow ? new Thickness(18, 10, 18, 0) : new Thickness(18, 0, 18, 0);
            CalendarPanel.Margin = narrow ? new Thickness(0, 10, 0, 0) : default;
        };
    }

    private void Observe(UsageDashboardViewModel? next)
    {
        if (model is not null) model.PropertyChanged -= ModelChanged;
        model = next;
        if (model is not null) model.PropertyChanged += ModelChanged;
        Refresh(0);
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UsageDashboardViewModel.LedgerDay))
            UpdateSelection();
        else if (e.PropertyName is null or "" or nameof(UsageDashboardViewModel.CurrentView)
                 or nameof(UsageDashboardViewModel.LedgerMetric))
            Refresh(page?.Index ?? 0);
    }

    private void ChangePage(object sender, RoutedEventArgs e) =>
        Refresh((page?.Index ?? 0) + (sender == Earlier ? 1 : -1));

    private void ShowTurnTrend(object sender, RoutedEventArgs e)
    {
        if (model is not null) model.LedgerMetric = "turns";
    }

    private void Refresh(int index)
    {
        var next = model?.GetActivityPage(index);
        if (index > 0 && next is not null && (page?.Start != next.Start || page.End != next.End))
            next = model?.GetActivityPage(0);
        page = next;
        Bars.Children.Clear();
        Markers.Children.Clear();
        Weekdays.Children.Clear();
        Calendar.Children.Clear();
        Chart.Visibility = EmptyChart.Visibility = Pager.Visibility = Visibility.Collapsed;
        PageRange.Text = string.Empty;
        if (model is null || page is null) return;

        var metric = model.LedgerMetric;
        var title = metric switch
        {
            "cost" => Loc.F("Usage.0058", model.SelectedDisplayCurrency),
            "turns" => Loc.T("Usage.0182"),
            "rate" => Loc.T("Usage.CacheHit.Title"),
            _ => Loc.T("Usage.Activity.Tokens")
        };
        TrendTitle.Text = Loc.F("Usage.Activity.Trend", title);
        var days = page.Days.Where(d => d.InRange).ToArray();
        var peak = days.MaxBy(day => day.Value);
        var max = peak?.Value;
        var limit = metric == "rate" ? 100m : max ?? 0;
        if (page.Count > 1)
        {
            Pager.Visibility = Visibility.Visible;
            Earlier.IsEnabled = page.Index < page.Count - 1;
            Later.IsEnabled = page.Index > 0;
            var endFormat = days[0].Date.Year == days[^1].Date.Year ? "M/d" : "yyyy/M/d";
            PageRange.Text = $"{days[0].Date:yyyy/M/d} – {days[^1].Date.ToString(endFormat, CultureInfo.InvariantCulture)}";
        }
        Undated.Visibility = page.UndatedTooltip is null ? Visibility.Collapsed : Visibility.Visible;
        Undated.ToolTip = page.UndatedTooltip;

        if (max is null)
        {
            EmptyChart.Visibility = Visibility.Visible;
            var hasData = days.Any(d => d.HasRecord);
            EmptyText.Text = hasData ? Loc.F("Usage.Activity.Missing", title) : Loc.T("Usage.0135");
            ShowTurns.Visibility = hasData && metric != "turns" ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            Chart.Visibility = Visibility.Visible;
            Maximum.Text = limit > 0 ? UsageDashboardViewModel.ActivityAxisLabel(limit, metric) : "";
            Midpoint.Text = limit > 0 ? UsageDashboardViewModel.ActivityAxisLabel(limit / 2, metric) : "";
            Baseline.Text = UsageDashboardViewModel.ActivityAxisLabel(0, metric);
        }

        for (var i = 1; i <= 7; i++)
        {
            var day = (DayOfWeek)(i % 7);
            Weekdays.Children.Add(AxisText(Loc.Culture.DateTimeFormat.GetShortestDayName(day)));
        }
        var markerCount = Math.Min(days.Length, 4);
        var markers = Enumerable.Range(0, markerCount)
            .Select(i => (int)Math.Round(i * (days.Length - 1) / (double)Math.Max(1, markerCount - 1)))
            .ToHashSet();
        foreach (var day in page.Days)
        {
            var date = day.Date;
            var label = date.Day == 1 || day == page.Days[0] ? date.ToString("M/d", CultureInfo.InvariantCulture)
                : date.Day.ToString(CultureInfo.InvariantCulture);
            var intensity = day.Value > 0 && max > 0 ? (double)(day.Value.Value / max.Value) : 0d;
            var height = day.Value > 0 && limit > 0 ? Math.Max(1, (double)(day.Value.Value / limit) * 96) : 0;
            var tile = new Tile(day, label, height, day == peak, day.Value is null ? 0.03 : Math.Round(intensity * 5) switch { 0 or 1 => 0.07, 2 => 0.14, 3 => 0.20, 4 => 0.35, _ => 0.55 });
            Calendar.Children.Add(DayButton(tile, "CalendarDay"));
            if (!day.InRange || max is null) continue;
            var position = Bars.Children.Count;
            Bars.Children.Add(DayButton(tile, "DayBar"));
            var marker = AxisText(markers.Contains(position) ? date.ToString("M/d", CultureInfo.InvariantCulture) : "");
            marker.Margin = new Thickness(-20, 0, -20, 0);
            Markers.Children.Add(marker);
        }
        UpdateSelection();
    }

    private TextBlock AxisText(string label) => new()
    {
        Style = (Style)FindResource("Axis"),
        TextAlignment = TextAlignment.Center,
        Text = label
    };

    private ToggleButton DayButton(Tile tile, string style) => new()
    {
        DataContext = tile,
        Style = (Style)FindResource(style),
        IsEnabled = tile.Day.InRange
    };

    private void UpdateSelection()
    {
        foreach (var grid in new[] { Bars, Calendar })
        {
            var buttons = grid.Children.OfType<ToggleButton>().Where(b => b.IsEnabled).ToArray();
            var selected = buttons.FirstOrDefault(b => ((Tile)b.DataContext).Day.Date == model?.LedgerDay);
            var tabStop = selected ?? buttons.LastOrDefault();
            foreach (var button in buttons)
            {
                button.IsChecked = button == selected;
                button.IsTabStop = button == tabStop;
            }
        }
    }

    private void SelectDay(object sender, RoutedEventArgs e)
    {
        // Ignore the paired button's checked state change when reflecting the VM's selection.
        if (model is not null && sender is ToggleButton { DataContext: Tile tile } button
            && button.IsChecked != (model.LedgerDay == tile.Day.Date))
            model.SelectLedgerDay(tile.Day.Date);
    }

    private void NavigateDays(object sender, KeyEventArgs e)
    {
        if (sender is not ToggleButton { Parent: UniformGrid grid, DataContext: Tile tile } button
            || model is null || page is null) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            model.SelectLedgerDay(tile.Day.Date);
            return;
        }
        if (e.Key == Key.Escape && model.LedgerDay.HasValue)
        {
            e.Handled = true;
            model.SelectLedgerDay(null);
            return;
        }
        var step = e.Key switch
        {
            Key.Left => -1,
            Key.Right => 1,
            Key.Up => grid == Calendar ? -7 : -1,
            Key.Down => grid == Calendar ? 7 : 1,
            _ => 0
        };
        if (step == 0) return;
        e.Handled = true;
        var target = Math.Clamp(tile.Day.Date.DayNumber + step, page.Start.DayNumber, page.End.DayNumber);
        if (target < page.Days[0].Date.DayNumber) Refresh(page.Index + 1);
        else if (target > page.Days[^1].Date.DayNumber) Refresh(page.Index - 1);
        if (grid == Bars && Bars.Children.Count == 0) grid = Calendar;
        var next = grid.Children.OfType<ToggleButton>().FirstOrDefault(b => ((Tile)b.DataContext).Day.Date.DayNumber == target);
        if (next is null) return;
        foreach (var dayButton in grid.Children.OfType<ToggleButton>()) dayButton.IsTabStop = dayButton == next;
        next.Focus();
    }

    private void HighlightDay(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { DataContext: Tile tile })
            SetHighlight(tile);
    }

    private void ClearHighlight(object sender, RoutedEventArgs e) => SetHighlight(null);

    private void SetHighlight(Tile? tile)
    {
        foreach (var button in Bars.Children.OfType<ToggleButton>().Concat(Calendar.Children.OfType<ToggleButton>()))
            button.Tag = ReferenceEquals(button.DataContext, tile) ? "linked" : null;
    }
}
