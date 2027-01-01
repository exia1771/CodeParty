using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Shell;

public partial class UsageDateRangePicker : UserControl
{
    private UsageDashboardViewModel Model => (UsageDashboardViewModel)DataContext;
    private readonly List<Button> dayButtons = [];
    private DateOnly firstMonth;
    private DateOnly focusDate;
    private DateOnly? anchor;
    private UsageDaySelection? picked;
    private bool compact;
    private bool settingFields;
    private (string From, string To) appliedRange;

    public UsageDateRangePicker() => InitializeComponent();

    public event EventHandler? Dismissed;

    // Leave the gap at the trigger fixed. Only add space inside the panel when
    // its bottom border would coincide with a card behind it.
    internal void AvoidCardEdges(params FrameworkElement[] cards)
    {
        var borders = cards.Where(card => card.IsVisible && card.ActualHeight > 0)
            .SelectMany(card => new[] { card.PointToScreen(new Point()), card.PointToScreen(new Point(0, card.ActualHeight)) })
            .Select(point => CalendarSurface.PointFromScreen(point).Y).ToArray();
        var extra = new[] { 0, 6, 10, 14, 18 }.FirstOrDefault(
            step => borders.All(y => Math.Abs(y - (CalendarSurface.ActualHeight + step)) >= 6), 18);
        CalendarContent.Margin = new Thickness(0, 0, 0, extra);
    }

    internal void Prepare(bool compact)
    {
        this.compact = compact;
        CalendarContent.Margin = default;
        Width = compact ? 380 : 558;
        SecondMonthColumn.Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        SecondMonth.Visibility = SecondMonthTitle.Visibility = MonthDivider.Visibility =
            compact ? Visibility.Collapsed : Visibility.Visible;
        FirstMonth.Margin = compact ? default : new Thickness(0, 0, 12, 0);
        FirstMonthTitle.Margin = FirstMonth.Margin;
        SecondMonthTitle.Margin = SecondMonth.Margin;

        QuickDateRanges.Children.Clear();
        foreach (var preset in Model.QuickTimePresetOptions)
        {
            var button = new Button
            {
                Content = preset.Label, Tag = preset.Value, Style = (Style)FindResource("Preset"),
                FontSize = compact ? 12 : 13
            };
            AutomationProperties.SetName(button, preset.Label);
            QuickDateRanges.Children.Add(button);
        }
        anchor = null;
        picked = Model.HasLedgerDay ? Model.DaySelection : null;
        MarkPreset(picked is null ? Model.TimePreset : UsageDashboardTimePreset.CustomRange);
        RangeError.Visibility = Visibility.Collapsed;
        appliedRange = Model.GetDateRangeDraft();
        SetFields(appliedRange.From, appliedRange.To);
        focusDate = picked?.Active ?? ParseDate(appliedRange.To) ?? DateOnly.FromDateTime(DateTime.Today);
        var endMonth = new DateOnly(focusDate.Year, focusDate.Month, 1);
        // Keep a selection spanning adjacent months visible even after selecting backwards.
        if (!compact && picked is { Dates.Length: > 1 } && endMonth < new DateOnly(9999, 12, 1))
        {
            var nextMonth = endMonth.AddMonths(1);
            if (picked.Dates[0] >= endMonth && picked.Dates[^1] >= nextMonth
                && picked.Dates[^1].Year == nextMonth.Year && picked.Dates[^1].Month == nextMonth.Month)
                endMonth = nextMonth;
        }
        ShowMonths(compact || endMonth == DateOnly.MinValue ? endMonth : endMonth.AddMonths(-1));
    }

    private void MarkPreset(UsageDashboardTimePreset preset)
    {
        foreach (Button button in QuickDateRanges.Children)
        {
            var active = Equals(button.Tag, preset);
            if (active) button.SetResourceReference(BackgroundProperty, "Brush.AccentSoft");
            else button.ClearValue(BackgroundProperty);
            button.SetResourceReference(ForegroundProperty, active ? "Brush.AccentStrong" : "Brush.Text");
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void SelectPreset(object sender, RoutedEventArgs e)
    {
        var preset = (UsageDashboardTimePreset)((Button)sender).Tag;
        if (Model.TimePreset == preset) Model.SelectLedgerDay(null);
        else Model.TimePreset = preset;
        Dismissed?.Invoke(this, EventArgs.Empty);
    }

    private void ChangeMonth(object sender, RoutedEventArgs e)
    {
        ShowMonths(firstMonth.AddMonths(sender == PreviousMonth ? -1 : 1));
    }

    private void ShowMonths(DateOnly start)
    {
        firstMonth = start;
        var last = compact ? start : start.AddMonths(1);
        PreviousMonth.IsEnabled = start > DateOnly.MinValue;
        NextMonth.IsEnabled = last < new DateOnly(9999, 12, 1);
        dayButtons.Clear();
        PopulateMonth(start, FirstMonthTitle, FirstWeekdays, FirstDays);
        if (compact) SecondDays.Children.Clear();
        else PopulateMonth(last, SecondMonthTitle, SecondWeekdays, SecondDays);
        SetTabStop(focusDate);
        ShowSelection();
    }

    private void PopulateMonth(DateOnly month, TextBlock title, UniformGrid weekdays, UniformGrid days)
    {
        title.Text = month.ToString("Y", Loc.Culture);
        weekdays.Children.Clear();
        for (var i = 1; i <= 7; i++)
        {
            var label = new TextBlock
            {
                Text = Loc.Culture.DateTimeFormat.GetShortestDayName((DayOfWeek)(i % 7)),
                TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 12
            };
            label.SetResourceReference(ForegroundProperty, "Brush.TextMuted");
            weekdays.Children.Add(label);
        }
        days.Children.Clear();
        days.FirstColumn = ((int)month.DayOfWeek + 6) % 7;
        var count = DateTime.DaysInMonth(month.Year, month.Month);
        var style = (Style)FindResource("RangeDay");
        for (var i = 0; i < count; i++)
        {
            var date = month.AddDays(i);
            var button = new Button
            {
                Style = style, Content = date.Day.ToString(CultureInfo.InvariantCulture), DataContext = date
            };
            AutomationProperties.SetName(button, date.ToString("D", Loc.Culture));
            days.Children.Add(button);
            dayButtons.Add(button);
        }
    }

    private static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly? ParseDate(string text) =>
        DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value : null;

    private void SetFields(string from, string to)
    {
        settingFields = true;
        CustomFromBox.Text = from;
        CustomToBox.Text = to;
        settingFields = false;
    }

    private void EditDate(object sender, TextChangedEventArgs e)
    {
        if (settingFields || !IsVisible) return;
        picked = null;
        anchor = ParseDate(CustomToBox.Text) is null ? ParseDate(CustomFromBox.Text) : null;
        RangeError.Visibility = Visibility.Collapsed;
        MarkPreset(UsageDashboardTimePreset.CustomRange);
        ShowSelection();
    }

    private void ToggleMultiple(object sender, RoutedEventArgs e)
    {
        if (MultipleDays.IsChecked == (picked is not null)) return;
        MultipleDays.Focus();
        RangeError.Visibility = Visibility.Collapsed;
        if (MultipleDays.IsChecked == true)
        {
            picked = anchor is { } day ? UsageDaySelection.Single(day) : UsageDaySelection.Empty;
            MarkPreset(UsageDashboardTimePreset.CustomRange);
        }
        else
        {
            picked = null;
            SetFields(appliedRange.From, appliedRange.To);
            MarkPreset(Model.TimePreset);
        }
        anchor = null;
        ShowSelection();
    }

    private void SelectDay(object sender, RoutedEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        if (MultipleDays.IsChecked == true && modifiers == ModifierKeys.None) modifiers = ModifierKeys.Control;
        PickDay((DateOnly)((Button)sender).DataContext, modifiers);
    }

    internal void PickDay(DateOnly date, ModifierKeys modifiers)
    {
        RangeError.Visibility = Visibility.Collapsed;
        SetTabStop(date);
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0)
        {
            var draft = picked ?? (anchor is { } startDay ? UsageDaySelection.Single(startDay) : UsageDaySelection.Empty);
            var next = draft.Change(date, modifiers);
            if (next is null || date == DateOnly.MaxValue)
            {
                RangeError.Text = Loc.T(next is null ? "Usage.Range.Limit" : "Usage.0125");
                RangeError.Visibility = Visibility.Visible;
                return;
            }
            picked = next;
            anchor = null;
            MarkPreset(UsageDashboardTimePreset.CustomRange);
            ShowSelection();
            return;
        }
        picked = null;
        if (anchor is not { } first)
        {
            anchor = date;
            MarkPreset(UsageDashboardTimePreset.CustomRange);
            SetFields(FormatDate(date), string.Empty);
            ShowSelection();
            return;
        }
        var (start, end) = first <= date ? (first, date) : (date, first);
        SetFields(FormatDate(start), FormatDate(end));
        anchor = null;
        ShowSelection();
    }

    private void ClearPicked(object sender, RoutedEventArgs e)
    {
        picked = UsageDaySelection.Empty;
        RangeError.Visibility = Visibility.Collapsed;
        ShowSelection();
    }

    private bool HasDraft => picked is not null
        ? !picked.Dates.SequenceEqual(Model.DaySelection.Dates)
        : (CustomFromBox.Text, CustomToBox.Text) != appliedRange;

    private void ApplyPicked(object sender, RoutedEventArgs e)
    {
        if (!HasDraft) return;
        // Only the check mark commits a manual draft. A lone start date means one day.
        var end = anchor.HasValue && CustomToBox.Text.Length == 0 ? CustomFromBox.Text : CustomToBox.Text;
        if (picked is not null ? Model.TryApplyPickedDays(picked)
            : Model.TryApplyCustomRange(CustomFromBox.Text, end))
            Dismissed?.Invoke(this, EventArgs.Empty);
        else
        {
            RangeError.Text = Model.ValidationError;
            RangeError.Visibility = Visibility.Visible;
        }
    }

    private void PreviewDay(object sender, RoutedEventArgs e)
    {
        if (anchor.HasValue) ShowSelection((DateOnly)((Button)sender).DataContext);
    }

    private void EndPreview(object sender, RoutedEventArgs e)
    {
        if (anchor.HasValue) ShowSelection();
    }

    private void ShowSelection(DateOnly? preview = null)
    {
        // Do not let a disappearing field take keyboard focus out of the popup.
        if ((picked is not null && RangeFields.IsKeyboardFocusWithin)
            || (picked is null && PickedActions.IsKeyboardFocusWithin)
            || (picked is { Dates.Length: 0 } && ClearSelection.IsKeyboardFocused))
            FocusCurrentDay();
        MultipleDays.IsChecked = picked is not null;
        ApplySelection.Visibility = HasDraft && (picked is not null || CustomFromBox.Text.Length > 0)
            ? Visibility.Visible : Visibility.Hidden;
        ClearSelection.IsEnabled = picked is { Dates.Length: > 0 };
        RangeFields.Visibility = picked is null ? Visibility.Visible : Visibility.Collapsed;
        PickedActions.Visibility = picked is null ? Visibility.Collapsed : Visibility.Visible;
        if (picked is not null)
        {
            PickedDates.Text = picked.Dates.Length == 0 ? string.Empty
                : picked.Dates.Length > 1 && picked.IsContinuous
                    ? $"{FormatDate(picked.Dates[0])} – {FormatDate(picked.Dates[^1])}"
                    : string.Join(" · ", picked.Dates.Select(FormatDate));
            foreach (var button in dayButtons)
            {
                var day = (DateOnly)button.DataContext;
                var previous = day > DateOnly.MinValue && picked.Contains(day.AddDays(-1));
                var next = day < DateOnly.MaxValue && picked.Contains(day.AddDays(1));
                button.Tag = !picked.Contains(day) ? null : previous ? next ? "middle" : "end" : next ? "start" : "single";
            }
            return;
        }

        var start = ParseDate(CustomFromBox.Text);
        var end = ParseDate(CustomToBox.Text);
        if (anchor.HasValue && preview.HasValue)
            (start, end) = preview < anchor ? (preview, anchor) : (anchor, preview);
        else if (anchor.HasValue && !end.HasValue)
            end = start;
        else if (!start.HasValue || !end.HasValue || start > end)
            start = end = null;

        foreach (var button in dayButtons)
        {
            var date = (DateOnly)button.DataContext;
            button.Tag = date == start && date == end ? "single"
                : date == start ? "start"
                : date == end ? "end"
                : date > start && date < end ? "middle" : null;
        }
    }

    private void SetTabStop(DateOnly date)
    {
        focusDate = DateOnly.FromDayNumber(Math.Clamp(date.DayNumber,
            ((DateOnly)dayButtons[0].DataContext).DayNumber, ((DateOnly)dayButtons[^1].DataContext).DayNumber));
        foreach (var button in dayButtons) button.IsTabStop = (DateOnly)button.DataContext == focusDate;
    }

    internal void FocusCurrentDay() => dayButtons.First(button => button.IsTabStop).Focus();

    private void NavigateTo(DateOnly date)
    {
        if (date < firstMonth || date > (DateOnly)dayButtons[^1].DataContext)
        {
            var month = new DateOnly(date.Year, date.Month, 1);
            ShowMonths(!compact && date > firstMonth ? month.AddMonths(-1) : month);
        }
        SetTabStop(date);
        FocusCurrentDay();
    }

    private void OnPickerKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Dismissed?.Invoke(this, EventArgs.Empty);
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None &&
                 (e.OriginalSource is TextBox || picked is not null && e.OriginalSource is Button { DataContext: DateOnly }))
        {
            e.Handled = true;
            if (ApplySelection.IsVisible) ApplySelection.Focus();
        }
        else if (e.OriginalSource is TextBox box)
        {
            if (e.Key == Key.Down)
            {
                var from = ParseDate(CustomFromBox.Text);
                var to = ParseDate(CustomToBox.Text);
                anchor = box == CustomToBox || to is null ? from : to;
                NavigateTo(ParseDate(box.Text) ?? anchor ?? focusDate);
                e.Handled = true;
            }
        }
        else if (e.OriginalSource is Button { DataContext: DateOnly date })
        {
            var step = e.Key switch
            {
                Key.Left => -1,
                Key.Right => 1,
                Key.Up => -7,
                Key.Down => 7,
                _ => 0
            };
            if (step != 0)
            {
                NavigateTo(DateOnly.FromDayNumber(Math.Clamp(date.DayNumber + step, 0, DateOnly.MaxValue.DayNumber)));
                e.Handled = true;
            }
            else if (e.Key is Key.PageUp or Key.PageDown)
            {
                var direction = e.Key == Key.PageUp ? -1 : 1;
                if ((direction < 0 && date > new DateOnly(1, 1, 31)) || (direction > 0 && date < new DateOnly(9999, 12, 1)))
                    NavigateTo(date.AddMonths(direction));
                e.Handled = true;
            }
        }
    }
}
