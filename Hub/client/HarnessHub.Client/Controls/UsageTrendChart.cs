using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Presentation;

namespace HarnessHub.Client.Controls;

/// <summary>
/// One UTC daily (or aggregated period) point plotted on <see cref="UsageTrendChart"/>.
/// Nullable values preserve genuine gaps when a series is unknown instead of coercing to zero or total.
/// </summary>
public sealed record UsageTrendPoint(
    DateOnly Date,
    double? PrimaryValue,
    double? SecondaryValue,
    long TurnCount,
    long RunCount,
    bool IsPartial,
    bool IsSelected,
    string TooltipText,
    DateOnly? RangeEndDate = null,
    ChartTooltipModel? RichTooltip = null);

/// <summary>
/// Interactive UTC area+line chart supporting dual series (e.g. Input + Output tokens) or single
/// series (Turn count / Total tokens). Uses caller-supplied theme brushes so Light, Dark and High Contrast follow automatically.
/// </summary>
public sealed class UsageTrendChart : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IReadOnlyList<UsageTrendPoint>), typeof(UsageTrendChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public static readonly DependencyProperty ShowSecondaryProperty = DependencyProperty.Register(
        nameof(ShowSecondary), typeof(bool), typeof(UsageTrendChart),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PrimaryBrushProperty = DependencyProperty.Register(
        nameof(PrimaryBrush), typeof(Brush), typeof(UsageTrendChart),
        new FrameworkPropertyMetadata(Brushes.SeaGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SecondaryBrushProperty = DependencyProperty.Register(
        nameof(SecondaryBrush), typeof(Brush), typeof(UsageTrendChart),
        new FrameworkPropertyMetadata(Brushes.DarkOrange, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush), typeof(Brush), typeof(UsageTrendChart),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextBrushProperty = DependencyProperty.Register(
        nameof(TextBrush), typeof(Brush), typeof(UsageTrendChart),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectionBrushProperty = DependencyProperty.Register(
        nameof(SelectionBrush), typeof(Brush), typeof(UsageTrendChart),
        new FrameworkPropertyMetadata(Brushes.Teal, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SurfaceBrushProperty = DependencyProperty.Register(
        nameof(SurfaceBrush), typeof(Brush), typeof(UsageTrendChart),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectPointCommandProperty = DependencyProperty.Register(
        nameof(SelectPointCommand), typeof(ICommand), typeof(UsageTrendChart),
        new PropertyMetadata(null));

    private int? hoveredIndex;
    private Rect lastPlotRect;
    private double lastAxisMax = 4d;

    public UsageTrendChart()
    {
        Cursor = Cursors.Hand;
    }

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is UsageTrendChart chart)
            chart.ClearHover();
    }

    public IReadOnlyList<UsageTrendPoint>? Points
    {
        get => (IReadOnlyList<UsageTrendPoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public bool ShowSecondary
    {
        get => (bool)GetValue(ShowSecondaryProperty);
        set => SetValue(ShowSecondaryProperty, value);
    }

    public Brush PrimaryBrush { get => (Brush)GetValue(PrimaryBrushProperty); set => SetValue(PrimaryBrushProperty, value); }
    public Brush SecondaryBrush { get => (Brush)GetValue(SecondaryBrushProperty); set => SetValue(SecondaryBrushProperty, value); }
    public Brush GridBrush { get => (Brush)GetValue(GridBrushProperty); set => SetValue(GridBrushProperty, value); }
    public Brush TextBrush { get => (Brush)GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public Brush SelectionBrush { get => (Brush)GetValue(SelectionBrushProperty); set => SetValue(SelectionBrushProperty, value); }
    public Brush SurfaceBrush { get => (Brush)GetValue(SurfaceBrushProperty); set => SetValue(SurfaceBrushProperty, value); }
    public ICommand? SelectPointCommand { get => (ICommand?)GetValue(SelectPointCommandProperty); set => SetValue(SelectPointCommandProperty, value); }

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

    internal int? HoveredIndex => hoveredIndex;

    internal Point? GetPointCanvasPosition(int index)
    {
        var pts = Points;
        if (pts is null || index < 0 || index >= pts.Count || lastPlotRect.Width <= 1) return null;
        var x = pts.Count == 1 ? lastPlotRect.Left + lastPlotRect.Width / 2 : lastPlotRect.Left + lastPlotRect.Width * index / (pts.Count - 1);
        var pt = pts[index];
        var y = lastPlotRect.Top + lastPlotRect.Height * 0.5;
        var topVal = Math.Max(pt.PrimaryValue ?? -1d, ShowSecondary ? (pt.SecondaryValue ?? -1d) : -1d);
        if (topVal >= 0 && lastAxisMax > 0)
            y = lastPlotRect.Bottom - Math.Clamp(topVal / lastAxisMax, 0d, 1d) * lastPlotRect.Height;
        return new Point(x, y);
    }

    internal void UpdateHoverAt(Point point)
    {
        var idx = HitTestIndex(point);
        var changed = idx != hoveredIndex;
        hoveredIndex = idx;

        if (idx is { } i && Points is { } pts && i < pts.Count)
        {
            var pt = pts[i];
            var anchor = GetPointCanvasPosition(i) ?? point;
            if (ChartHover.GetIsOverlayHost(this))
            {
                ToolTip = null;
                var model = pt.RichTooltip ?? ChartHover.FromPlainText(pt.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), pt.TooltipText);
                ChartHover.RaiseHover(this, model, anchor, ChartTooltipPlacement.PreferSide);
            }
            else if (changed)
            {
                ToolTip = pt.TooltipText;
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
        if (hoveredIndex is null) return;
        hoveredIndex = null;
        ToolTip = null;
        if (ChartHover.GetIsOverlayHost(this))
            ChartHover.RaiseHover(this, null, default);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var idx = HitTestIndex(e.GetPosition(this));
        if (idx is { } i && Points is { } pts && i < pts.Count && SelectPointCommand?.CanExecute(pts[i]) == true)
            SelectPointCommand.Execute(pts[i]);
    }

    private int? HitTestIndex(Point p)
    {
        var pts = Points;
        if (pts is null || pts.Count == 0 || lastPlotRect.Width <= 1) return null;
        if (p.X < lastPlotRect.Left - 8 || p.X > lastPlotRect.Right + 8 || p.Y < lastPlotRect.Top - 8 || p.Y > lastPlotRect.Bottom + 12)
            return null;
        if (pts.Count == 1) return 0;
        var t = Math.Clamp((p.X - lastPlotRect.Left) / lastPlotRect.Width, 0d, 1d);
        return Math.Clamp((int)Math.Round(t * (pts.Count - 1)), 0, pts.Count - 1);
    }

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));

        var pts = Points;
        if (pts is null || pts.Count == 0 || ActualWidth < 80 || ActualHeight < 70) return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface(new FontFamily("Segoe UI Variable Text, Microsoft YaHei UI, Segoe UI"),
            FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        var maxData = 0d;
        foreach (var pt in pts)
        {
            if (pt.PrimaryValue is { } prim && prim > maxData) maxData = prim;
            if (ShowSecondary && pt.SecondaryValue is { } sec && sec > maxData) maxData = sec;
        }
        var axisMax = NiceAxisCeiling(maxData);
        lastAxisMax = axisMax;
        const int tickCount = 4;

        var leftPad = 40d;
        const double rightPad = 10d;
        const double topPad = 8d;
        const double bottomPad = 20d;
        var plot = new Rect(leftPad, topPad, Math.Max(20, ActualWidth - leftPad - rightPad), Math.Max(20, ActualHeight - topPad - bottomPad));
        lastPlotRect = plot;

        var gridPen = new Pen(GridBrush ?? Brushes.LightGray, 1);
        gridPen.Freeze();
        var textBrush = TextBrush ?? Brushes.Gray;
        var highContrast = IsHighContrastActive(this);

        for (var step = 0; step <= tickCount; step++)
        {
            var ratio = (double)step / tickCount;
            var y = Math.Round(plot.Bottom - ratio * plot.Height) + 0.5;
            if (step > 0 && !highContrast)
            {
                drawing.PushOpacity(0.55);
                drawing.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
                drawing.Pop();
            }
            else
            {
                drawing.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            }

            var val = (long)Math.Round(axisMax * ratio);
            var label = MetricText.Readable(val);
            var ft = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, textBrush, dpi);
            drawing.DrawText(ft, new Point(Math.Max(0, leftPad - ft.Width - 8), y - ft.Height / 2));
        }

        double XAt(int i) => pts.Count == 1 ? plot.Left + plot.Width / 2 : plot.Left + plot.Width * i / (pts.Count - 1);
        double YAt(double val) => plot.Bottom - Math.Clamp(val / axisMax, 0d, 1d) * plot.Height;

        DrawNullableSeries(drawing, pts, p => p.PrimaryValue, XAt, YAt, plot.Bottom, PrimaryBrush ?? Brushes.SeaGreen, fillArea: !highContrast, dashed: false);

        if (ShowSecondary && pts.Any(p => p.SecondaryValue is not null))
        {
            DrawNullableSeries(drawing, pts, p => p.SecondaryValue, XAt, YAt, plot.Bottom, SecondaryBrush ?? Brushes.DarkOrange, fillArea: !highContrast, dashed: highContrast);
        }

        var spansYears = pts[0].Date.Year != pts[^1].Date.Year;
        var maxLabels = Math.Max(2, (int)Math.Floor(plot.Width / (spansYears ? 72d : 64d)));
        var labelStep = pts.Count <= maxLabels ? 1 : (int)Math.Ceiling((double)(pts.Count - 1) / (maxLabels - 1));
        for (var i = 0; i < pts.Count; i++)
        {
            var isLast = i == pts.Count - 1;
            if (i % labelStep != 0 && !isLast) continue;
            if (!isLast && pts.Count - 1 - i < labelStep * 0.55) continue;

            var x = XAt(i);
            var labelDate = isLast && pts[i].RangeEndDate is { } endD ? endD : pts[i].Date;
            var label = labelDate.ToString(spansYears ? "yy-MM-dd" : "MM-dd", CultureInfo.InvariantCulture);
            var ft = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, textBrush, dpi);
            var tx = Math.Clamp(x - ft.Width / 2, plot.Left, Math.Max(plot.Left, plot.Right - ft.Width));
            drawing.DrawText(ft, new Point(tx, plot.Bottom + 5));
        }

        var activeIdx = hoveredIndex ?? FindSelectedIndex(pts);
        if (activeIdx >= 0 && activeIdx < pts.Count)
        {
            var pt = pts[activeIdx];
            var gx = XAt(activeIdx);
            var isHovered = hoveredIndex == activeIdx;
            var selBrush = SelectionBrush ?? PrimaryBrush ?? Brushes.Teal;
            var guidePen = new Pen(selBrush, isHovered ? 1.5 : 1.25) { DashStyle = DashStyles.Dash };
            guidePen.Freeze();
            drawing.DrawLine(guidePen, new Point(gx, plot.Top), new Point(gx, plot.Bottom));

            var markerStroke = new Pen(SurfaceBrush ?? Brushes.White, 2);
            markerStroke.Freeze();
            var dotR = isHovered ? 5.0 : 4.5;
            if (pt.PrimaryValue is { } primVal)
            {
                var pCenter = new Point(gx, YAt(primVal));
                if (isHovered && !highContrast)
                {
                    drawing.PushOpacity(0.22);
                    drawing.DrawEllipse(PrimaryBrush ?? Brushes.SeaGreen, null, pCenter, 9.0, 9.0);
                    drawing.Pop();
                }
                drawing.DrawEllipse(PrimaryBrush ?? Brushes.SeaGreen, markerStroke, pCenter, dotR, dotR);
            }
            if (ShowSecondary && pt.SecondaryValue is { } secVal)
            {
                var sCenter = new Point(gx, YAt(secVal));
                if (isHovered && !highContrast)
                {
                    drawing.PushOpacity(0.22);
                    drawing.DrawEllipse(SecondaryBrush ?? Brushes.DarkOrange, null, sCenter, 9.0, 9.0);
                    drawing.Pop();
                }
                drawing.DrawEllipse(SecondaryBrush ?? Brushes.DarkOrange, markerStroke, sCenter, dotR, dotR);
            }
        }
    }

    private static void DrawNullableSeries(
        DrawingContext drawing,
        IReadOnlyList<UsageTrendPoint> pts,
        Func<UsageTrendPoint, double?> selector,
        Func<int, double> xAt,
        Func<double, double> yAt,
        double baseline,
        Brush strokeBrush,
        bool fillArea,
        bool dashed)
    {
        var run = new List<Point>();
        for (var i = 0; i < pts.Count; i++)
        {
            if (selector(pts[i]) is { } val)
            {
                run.Add(new Point(xAt(i), yAt(val)));
            }
            else if (run.Count > 0)
            {
                DrawSeries(drawing, run.ToArray(), baseline, strokeBrush, fillArea, dashed);
                run.Clear();
            }
        }
        if (run.Count > 0)
            DrawSeries(drawing, run.ToArray(), baseline, strokeBrush, fillArea, dashed);
    }

    private static int FindSelectedIndex(IReadOnlyList<UsageTrendPoint> pts)
    {
        for (var i = 0; i < pts.Count; i++)
            if (pts[i].IsSelected) return i;
        return -1;
    }

    internal static bool IsHighContrastActive(FrameworkElement element) =>
        SystemParameters.HighContrast || (element.TryFindResource("Color.Glass.Sheen") is Color sheen && sheen.A == 0);

    private static void DrawSeries(DrawingContext drawing, Point[] pts, double baseline, Brush strokeBrush, bool fillArea, bool dashed)
    {
        if (pts.Length == 0) return;
        if (pts.Length == 1)
        {
            drawing.DrawEllipse(strokeBrush, null, pts[0], 3.5, 3.5);
            return;
        }

        if (fillArea && strokeBrush is SolidColorBrush solid)
        {
            var grad = new LinearGradientBrush(
                Color.FromArgb(88, solid.Color.R, solid.Color.G, solid.Color.B),
                Color.FromArgb(10, solid.Color.R, solid.Color.G, solid.Color.B),
                new Point(0, 0), new Point(0, 1));
            grad.Freeze();

            var area = new StreamGeometry();
            using (var ctx = area.Open())
            {
                ctx.BeginFigure(new Point(pts[0].X, baseline), true, true);
                ctx.LineTo(pts[0], false, false);
                for (var i = 1; i < pts.Length; i++) ctx.LineTo(pts[i], false, false);
                ctx.LineTo(new Point(pts[^1].X, baseline), false, false);
            }
            area.Freeze();
            drawing.DrawGeometry(grad, null, area);
        }

        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            ctx.BeginFigure(pts[0], false, false);
            for (var i = 1; i < pts.Length; i++) ctx.LineTo(pts[i], true, true);
        }
        line.Freeze();
        var pen = new Pen(strokeBrush, 2.0)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
            DashStyle = dashed ? DashStyles.Dash : DashStyles.Solid
        };
        pen.Freeze();
        drawing.DrawGeometry(null, pen, line);
    }

    private static double NiceAxisCeiling(double rawMax)
    {
        if (rawMax <= 0) return 4;
        var roughStep = rawMax / 4d;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(roughStep)));
        var residual = roughStep / magnitude;
        var niceStep = residual switch
        {
            <= 1.0 => 1.0,
            <= 1.5 => 1.5,
            <= 2.0 => 2.0,
            <= 2.5 => 2.5,
            <= 5.0 => 5.0,
            _ => 10.0
        } * magnitude;
        return Math.Max(4, niceStep * 4);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ChartAutomationPeer(this);

    private sealed class ChartAutomationPeer(UsageTrendChart owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override string GetClassNameCore() => nameof(UsageTrendChart);
    }
}
