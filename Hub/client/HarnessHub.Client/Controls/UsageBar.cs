using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Controls;

/// <summary>
/// One session usage bar: the track is input + output. Cache read / write are subsets of input, so they
/// are drawn inside the input span, and a thin rule underneath marks where input ends and output begins.
/// NaN ratios are never guessed: an unknown split leaves a striped, empty track.
/// 2026-11-10 (Exia: "好丑啊，大色块"): drawn as a slim 12 px capsule centred in the still-tall hit area, each
/// segment its own rounded pill with a small gap, the hovered segment lifts slightly, and new reports glide
/// the pills to their new widths (<see cref="ShareTween"/>). Hit testing, hover readouts and Segments are unchanged.
/// </summary>
public sealed class UsageBar : FrameworkElement
{
    public UsageBar()
    {
        tween = new ShareTween(this, BlendProperty, Targets());
        MetricGlass.Attach(this);
    }
    private static DependencyProperty Detail(string name) => DependencyProperty.Register(name, typeof(string), typeof(UsageBar), new PropertyMetadata(string.Empty));
    public static readonly DependencyProperty InputDetailProperty = Detail(nameof(InputDetail));
    public static readonly DependencyProperty OutputDetailProperty = Detail(nameof(OutputDetail));
    public static readonly DependencyProperty CacheReadDetailProperty = Detail(nameof(CacheReadDetail));
    public static readonly DependencyProperty CacheWriteDetailProperty = Detail(nameof(CacheWriteDetail));
    public static readonly DependencyProperty UnknownDetailProperty = Detail(nameof(UnknownDetail));
    public static readonly DependencyProperty OtherInputDetailProperty = Detail(nameof(OtherInputDetail));
    public string OtherInputDetail { get => (string)GetValue(OtherInputDetailProperty); set => SetValue(OtherInputDetailProperty, value); }
    public string InputDetail { get => (string)GetValue(InputDetailProperty); set => SetValue(InputDetailProperty, value); }
    public string OutputDetail { get => (string)GetValue(OutputDetailProperty); set => SetValue(OutputDetailProperty, value); }
    public string CacheReadDetail { get => (string)GetValue(CacheReadDetailProperty); set => SetValue(CacheReadDetailProperty, value); }
    public string CacheWriteDetail { get => (string)GetValue(CacheWriteDetailProperty); set => SetValue(CacheWriteDetailProperty, value); }
    public string UnknownDetail { get => (string)GetValue(UnknownDetailProperty); set => SetValue(UnknownDetailProperty, value); }

    private readonly ShareTween tween;
    private string? hovered;

    /// <summary>Animation progress of the drawn proportions (render only).</summary>
    public static readonly DependencyProperty BlendProperty = DependencyProperty.Register(nameof(Blend), typeof(double), typeof(UsageBar),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));
    public double Blend { get => (double)GetValue(BlendProperty); set => SetValue(BlendProperty, value); }

    private double[] Targets() => [InputShare, UnknownShare, CacheReadShare, CacheWriteShare];

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (tween is not null && (e.Property == InputShareProperty || e.Property == UnknownShareProperty
            || e.Property == CacheReadShareProperty || e.Property == CacheWriteShareProperty))
            tween.Retarget(Targets());
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (hovered is null) return;
        hovered = null;
        InvalidateVisual();
    }

    public MetricValue DetailAt(Point point)
    {
        var rule = point.Y >= BarTop + BarHeight + RuleGap / 2;
        var segment = Segments.FirstOrDefault(span => point.X >= span.Left && point.X < span.Left + span.Width
            && (rule == span.Kind.EndsWith("rule", StringComparison.Ordinal)));
        return segment.Kind switch
        {
            "input" => new(Loc.T("Usage.0001"), OtherInputDetail),
            "input-rule" => new(Loc.T("Usage.0002"), InputDetail),
            "output" or "output-rule" => new(Loc.T("Usage.0003"), OutputDetail),
            "cache-read" => new(Loc.T("Usage.0004"), CacheReadDetail),
            "cache-write" => new(Loc.T("Usage.0005"), CacheWriteDetail),
            _ => new(Loc.T("Usage.0006"), UnknownDetail)
        };
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var point = e.GetPosition(this);
        if (ToolTip is ToolTip tip) MetricReadout.Update(tip, DetailAt(point));
        var kind = Layout(ActualWidth).FirstOrDefault(span => point.X >= span.Left && point.X < span.Left + span.Width
            && !span.Kind.EndsWith("rule", StringComparison.Ordinal)).Kind;
        if (kind == hovered) return;
        hovered = kind;
        InvalidateVisual();
    }
    protected override void OnToolTipOpening(ToolTipEventArgs e)
    {
        if (ToolTip is ToolTip tip) MetricReadout.Update(tip, DetailAt(Mouse.GetPosition(this)));
        base.OnToolTipOpening(e);
    }
    private static DependencyProperty Ratio(string name) => DependencyProperty.Register(name, typeof(double), typeof(UsageBar),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));
    private static DependencyProperty Paint(string name, Brush fallback) => DependencyProperty.Register(name, typeof(Brush), typeof(UsageBar),
        new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>input / (input + output); NaN when either side is unknown or partial.</summary>
    public static readonly DependencyProperty InputShareProperty = Ratio(nameof(InputShare));
    public static readonly DependencyProperty UnknownShareProperty = DependencyProperty.Register(nameof(UnknownShare), typeof(double), typeof(UsageBar),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty IsZeroProperty = DependencyProperty.Register(nameof(IsZero), typeof(bool), typeof(UsageBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty HasTokenInformationProperty = DependencyProperty.Register(nameof(HasTokenInformation), typeof(bool), typeof(UsageBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    /// <summary>cache read / input.</summary>
    public static readonly DependencyProperty CacheReadShareProperty = Ratio(nameof(CacheReadShare));
    /// <summary>cache write / input.</summary>
    public static readonly DependencyProperty CacheWriteShareProperty = Ratio(nameof(CacheWriteShare));
    public static readonly DependencyProperty InputBrushProperty = Paint(nameof(InputBrush), Brushes.SeaGreen);
    public static readonly DependencyProperty OutputBrushProperty = Paint(nameof(OutputBrush), Brushes.DarkOrange);
    public static readonly DependencyProperty CacheReadBrushProperty = Paint(nameof(CacheReadBrush), Brushes.SkyBlue);
    public static readonly DependencyProperty CacheWriteBrushProperty = Paint(nameof(CacheWriteBrush), Brushes.MediumPurple);
    public static readonly DependencyProperty TrackBrushProperty = Paint(nameof(TrackBrush), Brushes.LightGray);
    public static readonly DependencyProperty StripeBrushProperty = Paint(nameof(StripeBrush), Brushes.Gray);
    public static readonly DependencyProperty SeparatorBrushProperty = Paint(nameof(SeparatorBrush), Brushes.White);

    public double InputShare { get => (double)GetValue(InputShareProperty); set => SetValue(InputShareProperty, value); }
    public double UnknownShare { get => (double)GetValue(UnknownShareProperty); set => SetValue(UnknownShareProperty, value); }
    public bool IsZero { get => (bool)GetValue(IsZeroProperty); set => SetValue(IsZeroProperty, value); }
    public bool HasTokenInformation { get => (bool)GetValue(HasTokenInformationProperty); set => SetValue(HasTokenInformationProperty, value); }
    public double CacheReadShare { get => (double)GetValue(CacheReadShareProperty); set => SetValue(CacheReadShareProperty, value); }
    public double CacheWriteShare { get => (double)GetValue(CacheWriteShareProperty); set => SetValue(CacheWriteShareProperty, value); }
    public Brush InputBrush { get => (Brush)GetValue(InputBrushProperty); set => SetValue(InputBrushProperty, value); }
    public Brush OutputBrush { get => (Brush)GetValue(OutputBrushProperty); set => SetValue(OutputBrushProperty, value); }
    public Brush CacheReadBrush { get => (Brush)GetValue(CacheReadBrushProperty); set => SetValue(CacheReadBrushProperty, value); }
    public Brush CacheWriteBrush { get => (Brush)GetValue(CacheWriteBrushProperty); set => SetValue(CacheWriteBrushProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush StripeBrush { get => (Brush)GetValue(StripeBrushProperty); set => SetValue(StripeBrushProperty, value); }
    /// <summary>Hairline between segments; set it to the surface the bar sits on.</summary>
    public Brush SeparatorBrush { get => (Brush)GetValue(SeparatorBrushProperty); set => SetValue(SeparatorBrushProperty, value); }

    /// <summary>True when a proportion is drawn; false leaves the striped "unknown" track.</summary>
    public bool HasProportion => Valid(InputShare);

    /// <summary>Drawn spans in device-independent pixels, for checks: (kind, left, width).</summary>
    public IReadOnlyList<(string Kind, double Left, double Width)> Segments => Layout(ActualWidth);

    private const double Gap = 3;
    private const double RuleHeight = 3;
    private const double RuleGap = 5;
    private const double SlimHeight = 12;
    private const double PillGap = 2;

    private double BarHeight => Math.Max(4, Math.Min(SlimHeight, ActualHeight - RuleGap - RuleHeight));
    private double BarTop => Math.Max(0, (ActualHeight - BarHeight - RuleGap - RuleHeight) / 2);

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 160 : availableSize.Width, 14 + RuleGap + RuleHeight);

    protected override void OnRender(DrawingContext drawing)
    {
        var width = ActualWidth;
        if (width < 8 || ActualHeight < 8) return;
        // The whole element stays a hover / click target even though only a slim capsule is painted.
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var barHeight = BarHeight;
        var top = BarTop;
        var radius = barHeight / 2;
        var bar = new Rect(0, top, width, barHeight);
        drawing.DrawRoundedRectangle(TrackBrush, null, bar, radius, radius);
        var shown = tween.Shown();
        var segments = Layout(width, shown[0], shown[1], shown[2], shown[3]);
        if (segments.Count == 0)
        {
            if (!IsZero && !HasTokenInformation) Stripes(drawing, bar, bar, radius);
            MetricGlass.DrawRim(this, drawing, bar, radius);
            return;
        }

        foreach (var (kind, left, span) in segments)
        {
            if (kind is "input-rule" or "output-rule" or "unknown") continue;
            // Each piece is its own pill; a small gap replaces the old hairline separators. Hover lifts it a little.
            var lift = kind == hovered ? 2 : 0;
            var pill = new Rect(left + PillGap / 2, top - lift, Math.Max(0, span - PillGap), barHeight + lift * 2);
            if (pill.Width < 0.5) continue;
            var corner = Math.Min(pill.Height / 2, pill.Width / 2);
            drawing.DrawRoundedRectangle(BrushFor(kind), null, pill, corner, corner);
            MetricGlass.DrawGloss(this, drawing, pill, corner);
        }

        foreach (var (kind, left, span) in segments)
        {
            if (kind != "unknown" || span <= 2) continue;
            // The unknown span sits at the bar's right end: only the bar's own outline rounds it, so its
            // left edge stays square and the stripes reach right up to the gap after the known spans.
            Stripes(drawing, new Rect(left, top, span, barHeight), bar, radius);
        }

        // Rule under the bar: one stroke for all of input (cache included), one for output.
        var ruleTop = top + barHeight + RuleGap;
        foreach (var (kind, left, span) in segments)
        {
            if (kind is not ("input-rule" or "output-rule") || span < 1) continue;
            drawing.DrawRoundedRectangle(kind == "input-rule" ? InputBrush : OutputBrush, null,
                new Rect(left + PillGap / 2, ruleTop, Math.Max(1, span - PillGap), RuleHeight), RuleHeight / 2, RuleHeight / 2);
        }
        MetricGlass.DrawRim(this, drawing, bar, radius);
    }

    private Brush BrushFor(string kind) => kind switch
    {
        "input" => InputBrush,
        "cache-read" => CacheReadBrush,
        "cache-write" => CacheWriteBrush,
        _ => OutputBrush
    };

    private List<(string Kind, double Left, double Width)> Layout(double width) =>
        Layout(width, InputShare, UnknownShare, CacheReadShare, CacheWriteShare);

    private static List<(string Kind, double Left, double Width)> Layout(double width, double inputShare, double unknownShare,
        double cacheReadShare, double cacheWriteShare)
    {
        var result = new List<(string, double, double)>();
        if (width <= 0) return result;
        var unknownWidth = width * (Valid(unknownShare) ? unknownShare : 0);
        if (unknownWidth > 0) result.Add(("unknown", width - unknownWidth, unknownWidth));
        // The striped unknown span butts directly against the last known span: no gap, no seam.
        width = Math.Max(0, width - unknownWidth);
        if (!Valid(inputShare) || width <= 0) return result;
        var share = inputShare;
        var gap = share is > 0 and < 1 ? Gap : 0;
        var inputWidth = Math.Max(0, (width - gap) * share);
        var outputWidth = Math.Max(0, width - gap - inputWidth);
        if (inputWidth > 0)
        {
            // Subsets of input, side by side; anything that would not fit (inconsistent reports) is left out.
            var read = Valid(cacheReadShare) ? cacheReadShare : 0;
            var write = Valid(cacheWriteShare) ? cacheWriteShare : 0;
            if (read + write > 1) write = 0;
            if (read > 1) read = 0;
            var fresh = inputWidth * (1 - read - write);
            var x = 0d;
            if (fresh > 0) result.Add(("input", x, fresh));
            x += fresh;
            if (write > 0) { result.Add(("cache-write", x, inputWidth * write)); x += inputWidth * write; }
            if (read > 0) result.Add(("cache-read", x, inputWidth * read));
            result.Add(("input-rule", 0, inputWidth));
        }
        if (outputWidth > 0)
        {
            result.Add(("output", inputWidth + gap, outputWidth));
            result.Add(("output-rule", inputWidth + gap, outputWidth));
        }
        return result;
    }

    /// <summary>Stripes over <paramref name="area"/>, clipped by the whole bar's rounded outline.</summary>
    private void Stripes(DrawingContext drawing, Rect area, Rect bar, double radius)
    {
        drawing.PushClip(new RectangleGeometry(bar, radius, radius));
        drawing.PushClip(new RectangleGeometry(area));
        var pen = new Pen(StripeBrush, 1.2);
        for (var x = area.Left - area.Height; x < area.Right + area.Height; x += 5)
            drawing.DrawLine(pen, new Point(x, area.Bottom), new Point(x + area.Height, area.Top));
        drawing.Pop();
        drawing.Pop();
    }

    private static bool Valid(double ratio) => double.IsFinite(ratio) && ratio is >= 0 and <= 1;

    protected override AutomationPeer OnCreateAutomationPeer() => new UsageBarPeer(this);

    private sealed class UsageBarPeer(UsageBar owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override string GetClassNameCore() => nameof(UsageBar);
    }
}
