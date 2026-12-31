using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Shell;

public partial class UsageActivityView : UserControl
{
    private sealed record Tile(UsageActivityDay Day, string Label, double Height, bool Peak, double Tint);

    private bool synchronizing;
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
        var samePage = next is not null && page?.Index == next.Index && page.Start == next.Start && page.End == next.End;
        if (!samePage)
        {
            ClosePopup();
            Calendar.Children.Clear();
            Bars.Children.Clear();
            Markers.Children.Clear();
        }
        page = next;
        if (model is null || page is null) return;
        Pager.Visibility = page.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (page.Count <= 1) PageRange.Text = string.Empty;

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
            Earlier.IsEnabled = page.Index < page.Count - 1;
            Later.IsEnabled = page.Index > 0;
            var endFormat = days[0].Date.Year == days[^1].Date.Year ? "M/d" : "yyyy/M/d";
            PageRange.Text = $"{days[0].Date:yyyy/M/d} – {days[^1].Date.ToString(endFormat, CultureInfo.InvariantCulture)}";
        }
        Undated.Visibility = page.Undated is null ? Visibility.Collapsed : Visibility.Visible;
        Undated.DataContext = page.Undated;

        Chart.Visibility = max is null ? Visibility.Collapsed : Visibility.Visible;
        EmptyChart.Visibility = max is null ? Visibility.Visible : Visibility.Collapsed;
        if (max is null)
        {
            Bars.Children.Clear();
            Markers.Children.Clear();
            var hasData = days.Any(d => d.HasRecord);
            EmptyText.Text = hasData ? Loc.F("Usage.Activity.Missing", title) : Loc.T("Usage.0135");
            ShowTurns.Visibility = hasData && metric != "turns" ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            Maximum.Text = limit > 0 ? UsageDashboardViewModel.ActivityAxisLabel(limit, metric) : "";
            Midpoint.Text = limit > 0 ? UsageDashboardViewModel.ActivityAxisLabel(limit / 2, metric) : "";
            Baseline.Text = UsageDashboardViewModel.ActivityAxisLabel(0, metric);
        }

        for (var i = 1; i <= 7; i++)
        {
            var day = (DayOfWeek)(i % 7);
            SetAxis(Weekdays, i - 1, Loc.Culture.DateTimeFormat.GetShortestDayName(day));
        }
        var markerCount = Math.Min(days.Length, 4);
        var markers = Enumerable.Range(0, markerCount)
            .Select(i => (int)Math.Round(i * (days.Length - 1) / (double)Math.Max(1, markerCount - 1)))
            .ToHashSet();
        var cellIndex = 0;
        var barIndex = 0;
        foreach (var day in page.Days)
        {
            var date = day.Date;
            var label = date.Day == 1 || day == page.Days[0] ? date.ToString("M/d", CultureInfo.InvariantCulture)
                : date.Day.ToString(CultureInfo.InvariantCulture);
            var intensity = day.Value > 0 && max > 0 ? (double)(day.Value.Value / max.Value) : 0d;
            var height = day.Value > 0 && limit > 0 ? Math.Max(1, (double)(day.Value.Value / limit) * 96) : 0;
            var tile = new Tile(day, label, height, day == peak, day.Value is null ? 0.03 : Math.Round(intensity * 5) switch { 0 or 1 => 0.07, 2 => 0.14, 3 => 0.20, 4 => 0.35, _ => 0.55 });
            SetDay(Calendar, cellIndex++, tile, "CalendarDay");
            if (!day.InRange || max is null) continue;
            SetDay(Bars, barIndex, tile, "DayBar");
            SetAxis(Markers, barIndex, markers.Contains(barIndex) ? date.ToString("M/d", CultureInfo.InvariantCulture) : "");
            barIndex++;
        }
        UpdateSelection();
    }

    private void SetAxis(UniformGrid grid, int index, string text)
    {
        if (index == grid.Children.Count)
            grid.Children.Add(new TextBlock
            {
                Style = (Style)FindResource("Axis"), TextAlignment = TextAlignment.Center,
                Margin = grid == Markers ? new Thickness(-20, 0, -20, 0) : default
            });
        ((TextBlock)grid.Children[index]).Text = text;
    }

    private void SetDay(UniformGrid grid, int index, Tile tile, string style)
    {
        if (index == grid.Children.Count)
        {
            grid.Children.Add(new ToggleButton
            {
                DataContext = tile, Style = (Style)FindResource(style), IsEnabled = tile.Day.InRange
            });
            return;
        }
        var button = (ToggleButton)grid.Children[index];
        var old = (Tile)button.DataContext;
        if (old.Height == tile.Height && old.Peak == tile.Peak && old.Tint == tile.Tint
            && old.Label == tile.Label && old.Day.AccessibleText == tile.Day.AccessibleText) return;
        button.DataContext = tile;
        if (DayPopup.PlacementTarget == button) DayPopup.DataContext = tile.Day;
    }

    private void UpdateSelection()
    {
        synchronizing = true;
        try
        {
            foreach (var grid in new[] { Bars, Calendar })
            {
                var buttons = grid.Children.OfType<ToggleButton>().Where(b => b.IsEnabled).ToArray();
                var tabStop = buttons.FirstOrDefault(b => ((Tile)b.DataContext).Day.Date == model?.LedgerDay)
                    ?? buttons.LastOrDefault();
                foreach (var button in buttons)
                {
                    button.IsChecked = model?.DaySelection.Contains(((Tile)button.DataContext).Day.Date) == true;
                    button.IsTabStop = button == tabStop;
                }
            }
        }
        finally { synchronizing = false; }
    }

    private void SelectDay(object sender, RoutedEventArgs e)
    {
        if (!synchronizing) ChooseDay((ToggleButton)sender, Keyboard.Modifiers);
    }

    internal void ChooseDay(ToggleButton button, ModifierKeys modifiers)
    {
        if (model is null || !button.IsEnabled || button.DataContext is not Tile tile) return;
        ClosePopup();
        model.SelectLedgerDay(tile.Day.Date, modifiers);
        if (model.DaySelection.Contains(tile.Day.Date)) OpenDay(button, tile.Day);
    }

    private void ShowUndated(object sender, RoutedEventArgs e)
    {
        if (page?.Undated is { } day) OpenDay(Undated, day);
    }

    private void OpenDay(FrameworkElement button, UsageActivityDay day)
    {
        ClosePopup();
        // Keep all calendar cells available for subsequent Ctrl/Shift clicks.
        DayPopup.PlacementRectangle = button.Parent == Calendar
            ? new Rect(0, -button.TranslatePoint(new Point(), Calendar).Y, button.ActualWidth, Calendar.ActualHeight)
            : Rect.Empty;
        DayPopup.PlacementTarget = button;
        DayPopup.DataContext = day;
        DayPopup.CustomPopupPlacementCallback = PlaceDay;
        DayPopup.IsOpen = true;
    }

    private CustomPopupPlacement[] PlaceDay(Size size, Size target, Point offset)
    {
        // WPF supplies physical pixels. Keep the card inside the dashboard at
        // either edge and leave its arrow centered on the clicked column.
        var button = (FrameworkElement)DayPopup.PlacementTarget;
        var window = Window.GetWindow(this);
        var dpi = VisualTreeHelper.GetDpi(button);
        var left = button.TranslatePoint(new Point(), window).X * dpi.DpiScaleX;
        var centered = (target.Width - size.Width) / 2;
        var x = Math.Clamp(centered, -left, Math.Max(-left, window.ActualWidth * dpi.DpiScaleX - left - size.Width));
        var top = DayPopup.PlacementRectangle.IsEmpty ? 0 : DayPopup.PlacementRectangle.Top;
        var origin = button.PointToScreen(new Point(0, top));
        var work = WindowMonitor.FromPoint(origin)?.WorkArea;
        var below = work is { } area && origin.Y - size.Height < area.Top && origin.Y + target.Height + size.Height <= area.Bottom;
        Tip.VerticalAlignment = below ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        Tip.Margin = below ? new Thickness(0, -5, 0, 0) : new Thickness(0, 0, 0, -5);
        Tip.RenderTransformOrigin = new Point(0.5, 0.5);
        Tip.RenderTransform = new MatrixTransform(1, 0, 0, below ? -1 : 1, (centered - x) / dpi.DpiScaleX, 0);
        return [new(new Point(x, below ? target.Height : -size.Height), PopupPrimaryAxis.Horizontal)];
    }

    internal bool ClosePopup()
    {
        if (!DayPopup.IsOpen) return false;
        DayPopup.IsOpen = false;
        DayPopup.PlacementTarget = null;
        DayPopup.DataContext = null;
        return true;
    }

    private void NavigateDays(object sender, KeyEventArgs e)
    {
        if (sender is not ToggleButton { Parent: UniformGrid grid, DataContext: Tile tile } button
            || model is null || page is null) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            ChooseDay(button, Keyboard.Modifiers);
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
        ClosePopup();
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            model.SelectLedgerDay(((Tile)next.DataContext).Day.Date, Keyboard.Modifiers);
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
            button.Tag = tile is not null && ((Tile)button.DataContext).Day.Date == tile.Day.Date ? "linked" : null;
    }
}
