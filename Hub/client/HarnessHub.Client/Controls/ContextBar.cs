using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Controls;

/// <summary>A context occupancy or composition bar. NaN leaves a striped unknown track.</summary>
public sealed class ContextBar : FrameworkElement
{
    public ContextBar()
    {
        tween = new ShareTween(this, BlendProperty, Targets());
        MetricGlass.Attach(this);
    }
    private static DependencyProperty Detail(string name) => DependencyProperty.Register(name, typeof(string), typeof(ContextBar), new PropertyMetadata(string.Empty));
    public static readonly DependencyProperty FirstDetailProperty = Detail(nameof(FirstDetail));
    public static readonly DependencyProperty SecondDetailProperty = Detail(nameof(SecondDetail));
    public static readonly DependencyProperty ThirdDetailProperty = Detail(nameof(ThirdDetail));
    public static readonly DependencyProperty TrackDetailProperty = Detail(nameof(TrackDetail));
    public string FirstDetail { get => (string)GetValue(FirstDetailProperty); set => SetValue(FirstDetailProperty, value); }
    public string SecondDetail { get => (string)GetValue(SecondDetailProperty); set => SetValue(SecondDetailProperty, value); }
    public string ThirdDetail { get => (string)GetValue(ThirdDetailProperty); set => SetValue(ThirdDetailProperty, value); }
    public string TrackDetail { get => (string)GetValue(TrackDetailProperty); set => SetValue(TrackDetailProperty, value); }
    public static readonly DependencyProperty FirstLabelProperty = DependencyProperty.Register(nameof(FirstLabel), typeof(string), typeof(ContextBar), new PropertyMetadata(null));
    public static readonly DependencyProperty SecondLabelProperty = DependencyProperty.Register(nameof(SecondLabel), typeof(string), typeof(ContextBar), new PropertyMetadata(null));
    public static readonly DependencyProperty ThirdLabelProperty = DependencyProperty.Register(nameof(ThirdLabel), typeof(string), typeof(ContextBar), new PropertyMetadata(null));
    public static readonly DependencyProperty TrackLabelProperty = DependencyProperty.Register(nameof(TrackLabel), typeof(string), typeof(ContextBar), new PropertyMetadata(null));
    public string FirstLabel { get => (string?)GetValue(FirstLabelProperty) ?? Loc.T("Ui.0009"); set => SetValue(FirstLabelProperty, value); }
    public string SecondLabel { get => (string?)GetValue(SecondLabelProperty) ?? Loc.T("Ui.0010"); set => SetValue(SecondLabelProperty, value); }
    public string ThirdLabel { get => (string?)GetValue(ThirdLabelProperty) ?? Loc.T("Ui.0011"); set => SetValue(ThirdLabelProperty, value); }
    public string TrackLabel { get => (string?)GetValue(TrackLabelProperty) ?? Loc.T("Ui.0012"); set => SetValue(TrackLabelProperty, value); }
    public MetricValue DetailAt(double x)
    {
        if (!HasProportion || ActualWidth <= 0) return new(TrackLabel, "--");
        var share = x / ActualWidth;
        return share < FirstShare ? new(FirstLabel, FirstDetail) : share < FirstShare + SecondShare ? new(SecondLabel, SecondDetail)
            : share < FirstShare + SecondShare + ThirdShare ? new(ThirdLabel, ThirdDetail) : new(TrackLabel, TrackDetail);
    }
    private readonly ShareTween tween;
    private int hovered = -1;

    /// <summary>Animation progress of the drawn proportions (render only).</summary>
    public static readonly DependencyProperty BlendProperty = DependencyProperty.Register(nameof(Blend), typeof(double), typeof(ContextBar),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));
    public double Blend { get => (double)GetValue(BlendProperty); set => SetValue(BlendProperty, value); }

    private double[] Targets() => [FirstShare, SecondShare, ThirdShare];

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (tween is not null && (e.Property == FirstShareProperty || e.Property == SecondShareProperty || e.Property == ThirdShareProperty))
            tween.Retarget(Targets());
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var x = e.GetPosition(this).X;
        if (ToolTip is ToolTip tip) MetricReadout.Update(tip, DetailAt(x));
        var index = -1;
        if (HasProportion && ActualWidth > 0)
        {
            var share = x / ActualWidth;
            index = share < FirstShare ? 0 : share < FirstShare + SecondShare ? 1 : share < FirstShare + SecondShare + ThirdShare ? 2 : -1;
        }
        if (index == hovered) return;
        hovered = index;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (hovered < 0) return;
        hovered = -1;
        InvalidateVisual();
    }
    protected override void OnToolTipOpening(ToolTipEventArgs e)
    {
        if (ToolTip is ToolTip tip) MetricReadout.Update(tip, DetailAt(Mouse.GetPosition(this).X));
        base.OnToolTipOpening(e);
    }
    private static DependencyProperty Share(string name, double value) => DependencyProperty.Register(name, typeof(double), typeof(ContextBar),
        new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));
    private static DependencyProperty Paint(string name, Brush value) => DependencyProperty.Register(name, typeof(Brush), typeof(ContextBar),
        new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FirstShareProperty = Share(nameof(FirstShare), double.NaN);
    public static readonly DependencyProperty SecondShareProperty = Share(nameof(SecondShare), 0);
    public static readonly DependencyProperty ThirdShareProperty = Share(nameof(ThirdShare), 0);
    public static readonly DependencyProperty FirstBrushProperty = Paint(nameof(FirstBrush), Brushes.SeaGreen);
    public static readonly DependencyProperty SecondBrushProperty = Paint(nameof(SecondBrush), Brushes.SkyBlue);
    public static readonly DependencyProperty ThirdBrushProperty = Paint(nameof(ThirdBrush), Brushes.MediumPurple);
    public static readonly DependencyProperty TrackBrushProperty = Paint(nameof(TrackBrush), Brushes.LightGray);
    public static readonly DependencyProperty SeparatorBrushProperty = Paint(nameof(SeparatorBrush), Brushes.White);

    public double FirstShare { get => (double)GetValue(FirstShareProperty); set => SetValue(FirstShareProperty, value); }
    public double SecondShare { get => (double)GetValue(SecondShareProperty); set => SetValue(SecondShareProperty, value); }
    public double ThirdShare { get => (double)GetValue(ThirdShareProperty); set => SetValue(ThirdShareProperty, value); }
    public Brush FirstBrush { get => (Brush)GetValue(FirstBrushProperty); set => SetValue(FirstBrushProperty, value); }
    public Brush SecondBrush { get => (Brush)GetValue(SecondBrushProperty); set => SetValue(SecondBrushProperty, value); }
    public Brush ThirdBrush { get => (Brush)GetValue(ThirdBrushProperty); set => SetValue(ThirdBrushProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush SeparatorBrush { get => (Brush)GetValue(SeparatorBrushProperty); set => SetValue(SeparatorBrushProperty, value); }
    public bool HasProportion => Valid(FirstShare) && Valid(SecondShare) && Valid(ThirdShare)
        && FirstShare + SecondShare + ThirdShare <= 1.0000001;

    protected override Size MeasureOverride(Size availableSize) => new(double.IsInfinity(availableSize.Width) ? 160 : availableSize.Width, 12);

    protected override void OnRender(DrawingContext drawing)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        // 2026-11-10 (Exia: "大色块"): a slim capsule centred in the tall hover / click target — 8 px for occupancy,
        // 6 px for the thinner composition bar — with each piece as its own pill and a lift on hover.
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var slim = ActualHeight >= 20 ? 8 : 6;
        var height = Math.Min(ActualHeight, slim);
        var rect = new Rect(0, (ActualHeight - height) / 2, ActualWidth, height);
        var radius = height / 2;
        drawing.DrawRoundedRectangle(TrackBrush, null, rect, radius, radius);
        if (!HasProportion)
        {
            drawing.PushClip(new RectangleGeometry(rect, radius, radius));
            var pen = new Pen(SeparatorBrush, 1);
            for (var x = -height; x < ActualWidth; x += 5)
                drawing.DrawLine(pen, new Point(x, rect.Bottom), new Point(x + height, rect.Top));
            drawing.Pop();
        }
        else
        {
            var shown = tween.Shown();
            var left = 0d;
            var index = 0;
            foreach (var (share, brush) in new[] { (shown[0], FirstBrush), (shown[1], SecondBrush), (shown[2], ThirdBrush) })
            {
                var width = ActualWidth * (Valid(share) ? share : 0);
                var lift = index == hovered ? 1.5 : 0;
                index++;
                if (width <= 0) continue;
                var pill = new Rect(left + 1, rect.Top - lift, Math.Max(0, width - 2), height + lift * 2);
                left += width;
                if (pill.Width < 0.5) continue;
                var corner = Math.Min(pill.Height / 2, pill.Width / 2);
                drawing.DrawRoundedRectangle(brush, null, pill, corner, corner);
                MetricGlass.DrawGloss(this, drawing, pill, corner);
            }
        }
        MetricGlass.DrawRim(this, drawing, rect, radius);
    }

    private static bool Valid(double value) => double.IsFinite(value) && value is >= 0 and <= 1;
    protected override AutomationPeer OnCreateAutomationPeer() => new ContextBarPeer(this);
    private sealed class ContextBarPeer(ContextBar owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;
        protected override string GetClassNameCore() => nameof(ContextBar);
    }
}
