using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Controls;

/// <summary>One UTC calendar tile plotted on <see cref="UsageHeatmapChart"/>.</summary>
public sealed record UsageHeatmapTile(
    string Key,
    DateOnly? Date,
    bool InRange,
    bool HasData,
    int Level,
    bool IsPartial,
    bool IsSelected,
    string DayLabel,
    string TooltipText,
    ChartTooltipModel? RichTooltip = null);

/// <summary>One Monday..Sunday UTC week row/column for <see cref="UsageHeatmapChart"/>.</summary>
public sealed record UsageHeatmapWeek(
    string WeekStartLabel,
    string MonthHeaderLabel,
    IReadOnlyList<UsageHeatmapTile> Days);

/// <summary>
/// Responsive UTC activity heatmap that adapts its layout to the active date range and available card area:
/// short/medium windows (&lt;= 6 weeks, e.g. 7d / 30d) render as a full-width 7-column Mon..Sun calendar matrix
/// with day labels inside each tile; longer windows (&gt; 6 weeks) render as a full-width horizontal week matrix.
/// </summary>
public sealed class UsageHeatmapChart : FrameworkElement
{
    public static readonly DependencyProperty WeeksProperty = DependencyProperty.Register(
        nameof(Weeks), typeof(IReadOnlyList<UsageHeatmapWeek>), typeof(UsageHeatmapChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public static readonly DependencyProperty AccentBrushProperty = DependencyProperty.Register(
        nameof(AccentBrush), typeof(Brush), typeof(UsageHeatmapChart),
        new FrameworkPropertyMetadata(Brushes.SeaGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CellBackgroundBrushProperty = DependencyProperty.Register(
        nameof(CellBackgroundBrush), typeof(Brush), typeof(UsageHeatmapChart),
        new FrameworkPropertyMetadata(Brushes.WhiteSmoke, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BorderBrushProperty = DependencyProperty.Register(
        nameof(BorderBrush), typeof(Brush), typeof(UsageHeatmapChart),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextBrushProperty = DependencyProperty.Register(
        nameof(TextBrush), typeof(Brush), typeof(UsageHeatmapChart),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectionBrushProperty = DependencyProperty.Register(
        nameof(SelectionBrush), typeof(Brush), typeof(UsageHeatmapChart),
        new FrameworkPropertyMetadata(Brushes.Teal, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty WarningBrushProperty = DependencyProperty.Register(
        nameof(WarningBrush), typeof(Brush), typeof(UsageHeatmapChart),
        new FrameworkPropertyMetadata(Brushes.DarkOrange, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectTileCommandProperty = DependencyProperty.Register(
        nameof(SelectTileCommand), typeof(ICommand), typeof(UsageHeatmapChart),
        new PropertyMetadata(null));

    private static string[] WeekdayLabels => [Loc.T("Usage.0010"), Loc.T("Usage.0011"), Loc.T("Usage.0012"), Loc.T("Usage.0013"), Loc.T("Usage.0014"), Loc.T("Usage.0015"), Loc.T("Usage.0016")];

    private readonly List<(Rect Bounds, UsageHeatmapTile Tile)> hitRects = [];
    private string? hoveredKey;

    public UsageHeatmapChart()
    {
        Cursor = Cursors.Hand;
    }

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is UsageHeatmapChart chart)
            chart.ClearHover();
    }

    public IReadOnlyList<UsageHeatmapWeek>? Weeks
    {
        get => (IReadOnlyList<UsageHeatmapWeek>?)GetValue(WeeksProperty);
        set => SetValue(WeeksProperty, value);
    }

    public Brush AccentBrush { get => (Brush)GetValue(AccentBrushProperty); set => SetValue(AccentBrushProperty, value); }
    public Brush CellBackgroundBrush { get => (Brush)GetValue(CellBackgroundBrushProperty); set => SetValue(CellBackgroundBrushProperty, value); }
    public Brush BorderBrush { get => (Brush)GetValue(BorderBrushProperty); set => SetValue(BorderBrushProperty, value); }
    public Brush TextBrush { get => (Brush)GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public Brush SelectionBrush { get => (Brush)GetValue(SelectionBrushProperty); set => SetValue(SelectionBrushProperty, value); }
    public Brush WarningBrush { get => (Brush)GetValue(WarningBrushProperty); set => SetValue(WarningBrushProperty, value); }
    public ICommand? SelectTileCommand { get => (ICommand?)GetValue(SelectTileCommandProperty); set => SetValue(SelectTileCommandProperty, value); }

    /// <summary>Exposed for automated layout checks: bounding rect covered by drawn heatmap tiles.</summary>
    public Rect LastGridBounds { get; private set; }

    private const double CalendarLeftPad = 42d;
    private const double CalendarTopPad = 20d;
    private const double CalendarRightPad = 3d;
    private const double CalendarBottomPad = 3d;
    private const double CalendarMinCellHeight = 20d;

    protected override Size MeasureOverride(Size availableSize)
    {
        var weeks = Weeks;
        var count = weeks?.Count ?? 0;
        var minW = count > 6 ? 24d + count * 18d : 220d;
        var w = double.IsInfinity(availableSize.Width) ? Math.Max(minW, 360d) : Math.Max(minW, availableSize.Width);
        double desiredH;
        if (count > 0 && count <= 6)
        {
            var gap = w >= 560d ? 6d : 4d;
            var minFitH = CalendarTopPad + CalendarBottomPad
                + count * CalendarMinCellHeight
                + Math.Max(0, count - 1) * gap;
            desiredH = count <= 2 ? Math.Max(110d, minFitH) : Math.Max(146d, minFitH);
        }
        else
        {
            desiredH = 146d;
        }
        var h = double.IsInfinity(availableSize.Height) ? desiredH : Math.Max(desiredH, availableSize.Height);
        return new Size(w, h);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        UpdateHoverAt(e.GetPosition(this));
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        ClearHover();
    }

    internal string? HoveredKey => hoveredKey;

    internal Point? GetTileCenter(string key)
    {
        foreach (var (rect, tile) in hitRects)
            if (string.Equals(tile.Key, key, StringComparison.Ordinal))
                return new Point(rect.X + rect.Width / 2d, rect.Y + rect.Height / 2d);
        return null;
    }

    internal void UpdateHoverAt(Point point)
    {
        var hit = HitTestWithBounds(point);
        var nextKey = hit?.Tile.Key;
        var changed = nextKey != hoveredKey;
        hoveredKey = nextKey;

        if (hit is { } h)
        {
            if (ChartHover.GetIsOverlayHost(this))
            {
                ToolTip = null;
                var model = h.Tile.RichTooltip ?? ChartHover.FromPlainText(h.Tile.DayLabel, h.Tile.TooltipText);
                var anchor = new Point(h.Bounds.X + h.Bounds.Width / 2d, h.Bounds.Top);
                ChartHover.RaiseHover(this, model, anchor);
            }
            else if (changed)
            {
                ToolTip = h.Tile.TooltipText;
            }
        }
        else if (changed)
        {
            ToolTip = null;
            if (ChartHover.GetIsOverlayHost(this))
                ChartHover.RaiseHover(this, null, point);
        }

        if (changed) InvalidateVisual();
    }

    internal void ClearHover()
    {
        if (hoveredKey is null) return;
        hoveredKey = null;
        ToolTip = null;
        if (ChartHover.GetIsOverlayHost(this))
            ChartHover.RaiseHover(this, null, default);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var hit = HitTestWithBounds(e.GetPosition(this))?.Tile;
        if (hit is not null && SelectTileCommand?.CanExecute(hit) == true)
            SelectTileCommand.Execute(hit);
    }

    private (Rect Bounds, UsageHeatmapTile Tile)? HitTestWithBounds(Point point)
    {
        foreach (var entry in hitRects)
            if (entry.Bounds.Contains(point))
                return entry;
        return null;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        hitRects.Clear();
        LastGridBounds = Rect.Empty;
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));

        var weeks = Weeks;
        if (weeks is null || weeks.Count == 0 || ActualWidth < 60 || ActualHeight < 48) return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface(new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
            FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var boldTypeface = new Typeface(new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
            FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var highContrast = UsageTrendChart.IsHighContrastActive(this);
        var todayUtc = DateOnly.FromDateTime(DateTime.UtcNow.Date);

        if (weeks.Count <= 6)
            RenderCalendarMatrix(drawing, weeks, typeface, boldTypeface, dpi, highContrast, todayUtc);
        else
            RenderTimelineMatrix(drawing, weeks, typeface, dpi, highContrast, todayUtc);
    }

    private void RenderCalendarMatrix(
        DrawingContext drawing,
        IReadOnlyList<UsageHeatmapWeek> weeks,
        Typeface typeface,
        Typeface boldTypeface,
        double dpi,
        bool highContrast,
        DateOnly todayUtc)
    {
        var gap = ActualWidth >= 560d ? 6d : 4d;

        var rows = weeks.Count;
        var gridW = Math.Max(40d, ActualWidth - CalendarLeftPad - CalendarRightPad);
        var gridH = Math.Max(28d, ActualHeight - CalendarTopPad - CalendarBottomPad);
        var cellW = (gridW - gap * 6d) / 7d;
        var cellH = Math.Max(12d, (gridH - gap * (rows - 1)) / rows);
        var actualGridH = rows * cellH + (rows - 1) * gap;
        var originY = CalendarTopPad + Math.Max(0d, (gridH - actualGridH) / 2d);

        var axisBrush = (!highContrast ? TryFindResource("Brush.TextFaint") as Brush : null) ?? TextBrush ?? Brushes.Gray;

        // Weekday column headers across the full width.
        for (var c = 0; c < 7; c++)
        {
            var x = CalendarLeftPad + c * (cellW + gap);
            var ft = new FormattedText(WeekdayLabels[c], CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                typeface, 11d, axisBrush, dpi);
            drawing.DrawText(ft, new Point(x + (cellW - ft.Width) / 2d, Math.Max(0, (CalendarTopPad - ft.Height) / 2d - 1)));
        }

        LastGridBounds = new Rect(CalendarLeftPad, originY, gridW, actualGridH);

        for (var r = 0; r < rows; r++)
        {
            var week = weeks[r];
            var y = originY + r * (cellH + gap);

            if (!string.IsNullOrWhiteSpace(week.WeekStartLabel))
            {
                var rowFt = new FormattedText(week.WeekStartLabel, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    typeface, 10.5, axisBrush, dpi);
                drawing.DrawText(rowFt, new Point(Math.Max(0, CalendarLeftPad - rowFt.Width - 8d), y + (cellH - rowFt.Height) / 2d));
            }

            var days = week.Days;
            for (var c = 0; c < Math.Min(7, days.Count); c++)
            {
                var tile = days[c];
                var rect = new Rect(CalendarLeftPad + c * (cellW + gap), y, cellW, cellH);
                var labelFace = tile.Level >= 3 ? boldTypeface : typeface;
                DrawTile(drawing, rect, tile, showDayText: cellW >= 24d && cellH >= 16d,
                    topLeftLabel: cellW >= 46d && cellH >= 24d, labelFace, dpi, highContrast, todayUtc);
                hitRects.Add((rect, tile));
            }
        }
    }

    private void RenderTimelineMatrix(
        DrawingContext drawing,
        IReadOnlyList<UsageHeatmapWeek> weeks,
        Typeface typeface,
        double dpi,
        bool highContrast,
        DateOnly todayUtc)
    {
        const double leftPad = 18d;
        const double topPad = 17d;
        const double rightPad = 2d;
        const double bottomPad = 12d;

        var cols = weeks.Count;
        var gap = cols > 24 ? 2.5d : 3.5d;
        var gridW = Math.Max(40d, ActualWidth - leftPad - rightPad);
        var gridH = Math.Max(40d, ActualHeight - topPad - bottomPad);
        var cellW = Math.Max(7d, (gridW - gap * (cols - 1)) / cols);
        var cellH = Math.Max(10d, (gridH - gap * 6d) / 7d);
        var actualGridW = cols * cellW + (cols - 1) * gap;
        var actualGridH = 7 * cellH + 6 * gap;

        var axisBrush = (!highContrast ? TryFindResource("Brush.TextFaint") as Brush : null) ?? TextBrush ?? Brushes.Gray;
        LastGridBounds = new Rect(leftPad, topPad, actualGridW, actualGridH);

        for (var r = 0; r < 7; r++)
        {
            var y = topPad + r * (cellH + gap);
            var ft = new FormattedText(WeekdayLabels[r], CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                typeface, 9.5, axisBrush, dpi);
            drawing.DrawText(ft, new Point(Math.Max(0, leftPad - ft.Width - 4d), y + (cellH - ft.Height) / 2d));
        }

        var lastLabelRight = double.NegativeInfinity;
        for (var c = 0; c < cols; c++)
        {
            var week = weeks[c];
            var x = leftPad + c * (cellW + gap);

            if (!string.IsNullOrWhiteSpace(week.MonthHeaderLabel))
            {
                var headerFt = new FormattedText(week.MonthHeaderLabel, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    typeface, 10d, axisBrush, dpi);
                if (x >= lastLabelRight + 6d && x + headerFt.Width <= ActualWidth)
                {
                    drawing.DrawText(headerFt, new Point(x, 0));
                    lastLabelRight = x + headerFt.Width;
                }
            }

            var days = week.Days;
            for (var r = 0; r < Math.Min(7, days.Count); r++)
            {
                var tile = days[r];
                var rect = new Rect(x, topPad + r * (cellH + gap), cellW, cellH);
                DrawTile(drawing, rect, tile, showDayText: cellW >= 24d && cellH >= 16d,
                    topLeftLabel: false, typeface, dpi, highContrast, todayUtc);
                hitRects.Add((rect, tile));
            }
        }
    }

    private static readonly Brush DarkTileTextBrush = CreateFrozenBrush(0x1E, 0x35, 0x2C);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void DrawTile(
        DrawingContext drawing,
        Rect rect,
        UsageHeatmapTile tile,
        bool showDayText,
        bool topLeftLabel,
        Typeface typeface,
        double dpi,
        bool highContrast,
        DateOnly todayUtc)
    {
        var radius = Math.Clamp(Math.Min(rect.Width, rect.Height) * 0.22, 2.5, 7.0);
        var isHovered = tile.Key == hoveredKey;
        var isFuture = !tile.InRange && tile.Date is { } d && d > todayUtc;
        var isToday = tile.InRange && tile.Date == todayUtc;

        Brush? paletteBrush = null;
        if (!highContrast)
            paletteBrush = TryFindResource($"Brush.Heatmap.{Math.Clamp(tile.Level, 0, 4)}") as Brush;

        if (isFuture)
        {
            var dashPen = new Pen(BorderBrush ?? Brushes.LightGray, 1.0) { DashStyle = DashStyles.Dash };
            dashPen.Freeze();
            var inset = new Rect(rect.X + 0.5, rect.Y + 0.5, Math.Max(0, rect.Width - 1), Math.Max(0, rect.Height - 1));
            if (!highContrast) drawing.PushOpacity(0.75);
            drawing.DrawRoundedRectangle(Brushes.Transparent, dashPen, inset, radius, radius);
            if (showDayText && !string.IsNullOrEmpty(tile.DayLabel))
                DrawDayLabel(drawing, rect, tile.DayLabel, topLeftLabel, typeface, dpi,
                    (!highContrast ? TryFindResource("Brush.TextFaint") as Brush : null) ?? TextBrush ?? Brushes.Gray);
            if (!highContrast) drawing.Pop();
            return;
        }

        var baseOpacity = tile.InRange ? 1.0 : 0.45;
        if (baseOpacity < 1.0) drawing.PushOpacity(baseOpacity);

        if (!highContrast && paletteBrush is not null)
        {
            drawing.DrawRoundedRectangle(paletteBrush, null, rect, radius, radius);
            if (tile.IsSelected || isHovered || isToday)
            {
                var thickness = tile.IsSelected || isHovered ? 2.0 : 1.5;
                var strokeBrush = tile.IsSelected || isHovered
                    ? SelectionBrush ?? AccentBrush ?? Brushes.Teal
                    : AccentBrush ?? Brushes.SeaGreen;
                var pen = new Pen(strokeBrush, thickness);
                pen.Freeze();
                var half = thickness / 2d;
                var strokeRect = new Rect(rect.X + half, rect.Y + half,
                    Math.Max(0, rect.Width - thickness), Math.Max(0, rect.Height - thickness));
                drawing.DrawRoundedRectangle(null, pen, strokeRect, Math.Max(1.5, radius - half), Math.Max(1.5, radius - half));
            }
        }
        else
        {
            var borderBrush = tile.IsSelected || isHovered
                ? SelectionBrush ?? AccentBrush ?? Brushes.Teal
                : BorderBrush ?? Brushes.LightGray;
            var borderThickness = tile.IsSelected || isHovered ? 2.0 : 1.0;
            var borderPen = new Pen(borderBrush, borderThickness);
            borderPen.Freeze();
            var half = borderThickness / 2d;
            var strokeRect = new Rect(rect.X + half, rect.Y + half,
                Math.Max(0, rect.Width - borderThickness), Math.Max(0, rect.Height - borderThickness));

            drawing.DrawRoundedRectangle(CellBackgroundBrush ?? Brushes.WhiteSmoke, borderPen, strokeRect, radius, radius);

            var fillOpacity = tile.Level switch
            {
                1 => highContrast ? 0.40 : 0.24,
                2 => highContrast ? 0.65 : 0.48,
                3 => highContrast ? 0.85 : 0.74,
                4 => 1.0,
                _ => 0.0
            };

            if (fillOpacity > 0)
            {
                var inner = new Rect(rect.X + 1, rect.Y + 1, Math.Max(0, rect.Width - 2), Math.Max(0, rect.Height - 2));
                if (inner.Width > 0.5 && inner.Height > 0.5)
                {
                    drawing.PushOpacity(fillOpacity);
                    drawing.DrawRoundedRectangle(AccentBrush ?? Brushes.SeaGreen, null, inner, Math.Max(1.5, radius - 0.8), Math.Max(1.5, radius - 0.8));
                    drawing.Pop();
                }
            }
        }

        if (showDayText && !string.IsNullOrEmpty(tile.DayLabel))
        {
            var labelBrush = PickDayLabelBrush(tile.Level, tile.InRange, paletteBrush, highContrast);
            DrawDayLabel(drawing, rect, tile.DayLabel, topLeftLabel, typeface, dpi, labelBrush);
        }

        if (tile.IsPartial && rect.Width >= 9 && rect.Height >= 9)
        {
            var dotR = Math.Clamp(Math.Min(rect.Width, rect.Height) * 0.09, 2.0, 2.6);
            var dotInset = topLeftLabel ? 5.0 : 2.5;
            var dotBrush = (!highContrast ? TryFindResource("Brush.Data.Partial") as Brush : null) ?? WarningBrush ?? Brushes.DarkOrange;
            drawing.DrawEllipse(dotBrush, null,
                new Point(rect.Right - dotR - dotInset, rect.Top + dotR + dotInset), dotR, dotR);
        }

        if (baseOpacity < 1.0) drawing.Pop();
    }

    private static void DrawDayLabel(
        DrawingContext drawing,
        Rect rect,
        string dayLabel,
        bool topLeft,
        Typeface typeface,
        double dpi,
        Brush labelBrush)
    {
        var fontSize = Math.Clamp(Math.Min(rect.Height * 0.44, rect.Width * 0.26), 9.5, 11.0);
        var ft = new FormattedText(dayLabel, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, fontSize, labelBrush, dpi);
        var pt = topLeft
            ? new Point(rect.X + 8d, rect.Y + Math.Max(4d, (rect.Height - ft.Height) * 0.38))
            : new Point(rect.X + (rect.Width - ft.Width) / 2d, rect.Y + (rect.Height - ft.Height) / 2d);
        drawing.DrawText(ft, pt);
    }

    private Brush PickDayLabelBrush(int level, bool inRange, Brush? paletteBrush, bool highContrast)
    {
        if (!inRange)
            return (!highContrast ? TryFindResource("Brush.TextFaint") as Brush : null) ?? TextBrush ?? Brushes.Gray;
        if (highContrast)
            return level >= 3 ? SystemColors.HighlightTextBrush : (TextBrush ?? SystemColors.WindowTextBrush);
        if (level <= 1)
            return TextBrush ?? Brushes.Gray;
        if (paletteBrush is SolidColorBrush solid)
        {
            var c = solid.Color;
            var luma = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255d;
            return luma > 0.585 ? DarkTileTextBrush : Brushes.White;
        }
        if (level < 3) return TextBrush ?? Brushes.Gray;
        if (AccentBrush is SolidColorBrush accentSolid)
        {
            var c = accentSolid.Color;
            var luma = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255d;
            return luma > 0.56 ? Brushes.Black : Brushes.White;
        }
        return Brushes.White;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new HeatmapAutomationPeer(this);

    private sealed class HeatmapAutomationPeer(UsageHeatmapChart owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override string GetClassNameCore() => nameof(UsageHeatmapChart);
    }
}
