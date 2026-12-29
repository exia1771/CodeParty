using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace HarnessHub.Client.Views.Chat;

/// <summary>Every label and its tick share the same center, including on a single-option route.</summary>
public sealed class EffortMarkPanel : Panel
{
    private const double Edge = 34;
    private double[] widths = [];
    internal double[] Centers { get; private set; } = [];
    internal event Action? LayoutChanged;

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = InternalChildren.Count;
        widths = new double[count];
        var height = 0d;
        for (int i = 0; i < count; i++)
        {
            var child = InternalChildren[i];
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            widths[i] = Math.Max(28, Math.Ceiling(child.DesiredSize.Width));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        if (count == 0) return default;
        var width = widths.Sum() + Math.Max(0, Edge - widths[0] / 2) + Math.Max(0, Edge - widths[^1] / 2);
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        var count = widths.Length;
        var centers = new double[count];
        if (count > 0)
        {
            var start = Math.Max(Edge, widths[0] / 2);
            var end = size.Width - Math.Max(Edge, widths[^1] / 2);
            var step = (end - start) / Math.Max(1, count - 1);
            var uniform = step >= widths.Max();
            var gap = (end - start - widths.Sum() + (widths[0] + widths[^1]) / 2) / Math.Max(1, count - 1);
            for (var i = 0; i < count; i++)
            {
                var x = count == 1 ? size.Width / 2 : i == 0 ? start
                    : uniform ? start + i * step : centers[i - 1] + (widths[i - 1] + widths[i]) / 2 + gap;
                centers[i] = x;
                InternalChildren[i].Arrange(new Rect(x - widths[i] / 2, 0, widths[i], size.Height));
            }
        }
        if (!Centers.SequenceEqual(centers))
        {
            Centers = centers;
            LayoutChanged?.Invoke();
        }
        return size;
    }
}

/// <summary>A single drawing surface for the marks, drag feedback and optional speed waveform.</summary>
public sealed class EffortWave : FrameworkElement
{
    private static readonly SolidColorBrush[] Colors = MakePalette();
    private static SolidColorBrush[] MakePalette()
    {
        var palette = new[] { "#098D6C", "#079B78", "#00A487", "#0795A1", "#2C80DC", "#795EE4", "#A349CB" }
            .Select(hex => new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex))).ToArray();
        foreach (var brush in palette) brush.Freeze();
        return palette;
    }

    internal double[] Centers { get; set; } = [];
    private int Count => Centers.Length;
    internal double CurrentX { get; set; }
    internal double Hover { get; set; } = -1;
    internal double Pulse { get; set; }
    internal double Lift { get; set; }
    internal int Period { get; set; }
    internal double Phase { get; set; }
    private readonly int seed = Random.Shared.Next();

    // Adjacent bars share an envelope, with finer peaks between them. Sample by
    // time so a repaint alone never changes the shape or synchronizes two rows.
    internal double Amplitude(int bar)
    {
        if (Period == 0) return 0;
        var sample = Phase * 8;
        var frame = (int)sample;
        var blend = sample - frame;
        blend *= blend * (3 - 2 * blend);
        return double.Lerp(HeightAt(frame), HeightAt(frame + 1), blend);

        double HeightAt(int time)
        {
            var group = bar / 4;
            var envelope = double.Lerp(Noise(group, time), Noise(group + 1, time), bar % 4 / 4d);
            return envelope * (.35 + .65 * Noise(bar, ~time));
        }

        double Noise(int index, int time) => unchecked((uint)HashCode.Combine(seed, index, time)) / (double)uint.MaxValue;
    }

    internal static Brush ColorAt(double index, int count) =>
        Colors[Math.Clamp((int)Math.Round(index * 6 / Math.Max(1, count - 1)), 0, 6)];

    internal double X(double value)
    {
        if (Count < 2) return ActualWidth / 2;
        value = Math.Clamp(value, 0, Count - 1);
        var left = Math.Min(Count - 2, (int)value);
        return Centers[left] + (Centers[left + 1] - Centers[left]) * (value - left);
    }

    internal double ValueAt(double x)
    {
        for (var i = 1; i < Count; i++)
            if (x < Centers[i]) return i - 1 + Math.Max(0, x - Centers[i - 1]) / (Centers[i] - Centers[i - 1]);
        return Math.Max(0, Count - 1);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (Count == 0 || ActualWidth < 1) return;
        var center = ActualHeight / 2;
        var current = CurrentX;
        var step = Count < 2 ? 30 : Math.Max(1, (Centers[^1] - Centers[0]) / (Count - 1));
        var divisions = Math.Max(1, (int)Math.Round(step / 7));
        var spacing = step / divisions;
        var muted = (Brush)FindResource("Brush.Border");
        var strong = (Brush)FindResource("Brush.TextSubtle");
        var active = SystemParameters.HighContrast ? SystemColors.HighlightBrush : ColorAt(ValueAt(current), Count);
        dc.DrawRectangle(muted, null, new Rect(0, center - 1, ActualWidth, 2));
        if (current > 0) dc.DrawRectangle(active, null, new Rect(0, center - 1, current, 2));
        var extra = (int)(X(0) / spacing);
        for (var k = -extra; k <= (Count - 1) * divisions + extra; k++)
        {
            double value = (double)k / divisions;
            double x = k < 0 ? Centers[0] + k * spacing
                : value > Count - 1 ? Centers[^1] + (value - Count + 1) * step : X(value);
            var major = k % divisions == 0;
            var distance = Math.Abs(current - x);
            var lens = Hover < 0 ? 0 : Math.Max(0, 1 - Math.Abs(Hover - x) / 26);
            var surge = Pulse * Math.Max(0, 1 - Math.Abs(distance - (1 - Pulse) * 150) / 24);
            var wave = Amplitude(k + extra);
            var height = Math.Min(ActualHeight - 2, (major ? 13 : 6) + lens * (9 + 4 * Lift) + surge * 13
                + wave * (x > current ? 11 : 21));
            var color = x > current ? (major ? strong : muted)
                : SystemParameters.HighContrast ? active
                : wave > .55 ? Brushes.MediumTurquoise : ColorAt(value, Count);
            dc.DrawRoundedRectangle(color, null, new Rect(x - 1.6, center - height / 2, 3.2, height), 1.6, 1.6);
        }
    }
}
