using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;

namespace HarnessHub.Client.Controls;

/// <summary>
/// Thin remaining-quota bar (receiver-quotas.md §2.4). <see cref="Ratio"/> is the remaining share 0–1; NaN means the
/// ratio is unknown (a balance without a limit, or no value) and draws a dashed empty track, never a full or empty bar.
/// Colours come from the template (level triggers), so the bar follows theme / high-contrast switches.
/// </summary>
public sealed class QuotaBar : FrameworkElement
{
    public static readonly DependencyProperty RatioProperty = DependencyProperty.Register(
        nameof(Ratio), typeof(double), typeof(QuotaBar),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(QuotaBar),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush), typeof(Brush), typeof(QuotaBar),
        new FrameworkPropertyMetadata(Brushes.Teal, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Ratio
    {
        get => (double)GetValue(RatioProperty);
        set => SetValue(RatioProperty, value);
    }

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public Brush FillBrush
    {
        get => (Brush)GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 80 : 0, double.IsNaN(Height) ? 5 : Height);

    protected override void OnRender(DrawingContext drawingContext)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        var radius = height / 2;
        var track = new Rect(0, 0, width, height);
        if (double.IsNaN(Ratio))
        {
            var pen = new Pen(TrackBrush, 1) { DashStyle = new DashStyle([3, 2], 0) };
            pen.Freeze();
            drawingContext.DrawRoundedRectangle(null, pen, new Rect(0.5, 0.5, Math.Max(0, width - 1), Math.Max(0, height - 1)), radius, radius);
            return;
        }

        drawingContext.DrawRoundedRectangle(TrackBrush, null, track, radius, radius);
        var share = Math.Clamp(Ratio, 0, 1);
        if (share <= 0) return;
        // Keep a sliver visible for tiny-but-positive remainders so "almost gone" never reads as "gone".
        var fill = Math.Max(width * share, Math.Min(width, height));
        drawingContext.DrawRoundedRectangle(FillBrush, null, new Rect(0, 0, fill, height), radius, radius);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new QuotaBarAutomationPeer(this);

    private sealed class QuotaBarAutomationPeer(QuotaBar owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;

        protected override string GetClassNameCore() => nameof(QuotaBar);
    }
}
