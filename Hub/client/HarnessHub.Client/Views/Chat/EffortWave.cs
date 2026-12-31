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
    private static readonly SolidColorBrush[] Spectrum = MakePalette(
        "#05885E", "#00AB95", "#049BCA", "#3677E2", "#615CE1", "#8C4DD3", "#B339AA");

    private static readonly LinearGradientBrush[] Tints = Spectrum.Select((_, i) =>
    {
        var brush = new LinearGradientBrush(Spectrum[Math.Max(0, i - 1)].Color,
            Spectrum[Math.Min(Spectrum.Length - 1, i + 1)].Color, 0) { Opacity = .16 };
        brush.Freeze();
        return brush;
    }).ToArray();

    private static SolidColorBrush[] MakePalette(params string[] stops)
    {
        var palette = stops.Select(hex => new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex))).ToArray();
        foreach (var brush in palette) brush.Freeze();
        return palette;
    }

    // Use the same absolute coordinates for every bar and the baseline. The color
    // at each label stays fixed while the thumb moves and exposes more of the rail.
    internal LinearGradientBrush? SpectrumBrush { get; private set; }
    internal double[] Centers
    {
        get;
        set
        {
            field = value;
            SpectrumBrush = null;
            if (value.Length == 0) return;
            var gradient = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = new Point(0, 0),
                EndPoint = new Point(Math.Max(1, value[^1]), 0)
            };
            gradient.GradientStops.Add(new GradientStop(Color.FromRgb(0, 167, 117), 0));
            var previous = 0;
            for (var i = 0; i < value.Length; i++)
            {
                // Keep cyan and blue between green and violet even on a two-level model.
                var stop = PaletteIndex(i, value.Length);
                for (var j = previous + 1; j < stop; j++)
                {
                    var x = double.Lerp(value[i - 1], value[i], (j - previous) / (double)(stop - previous));
                    gradient.GradientStops.Add(new GradientStop(Spectrum[j].Color, x / gradient.EndPoint.X));
                }
                gradient.GradientStops.Add(new GradientStop(Spectrum[stop].Color, value[i] / gradient.EndPoint.X));
                previous = stop;
            }
            gradient.Freeze();
            SpectrumBrush = gradient;
        }
    } = [];

    private static int PaletteIndex(int index, int count) =>
        Math.Clamp((int)Math.Round(index * (Spectrum.Length - 1d) / Math.Max(1, count - 1)), 0, Spectrum.Length - 1);

    internal static SolidColorBrush ColorAt(int index, int count) => Spectrum[PaletteIndex(index, count)];
    internal static LinearGradientBrush TintAt(int index, int count) => Tints[PaletteIndex(index, count)];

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
        var spectrum = SystemParameters.HighContrast ? null : SpectrumBrush;
        Brush active = spectrum is null ? SystemColors.HighlightBrush : spectrum;
        // The compact picker has less vertical space than the profile card.
        var waveScale = Math.Min(1, ActualHeight / 46);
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
            var lit = x <= current;
            var peak = spectrum is not null && lit ? 3 + 12 * Math.Pow(.5 + .5 * Math.Cos((k + extra - 5) * Math.PI / 5), 4) : 0;
            var height = Math.Min(ActualHeight - 2, (major ? 13 : 6) + lens * (9 + 4 * Lift) + surge * 13
                + (lit ? waveScale * (peak + wave * 21) : wave * 11));
            // Leave the 18 DIP thumb a clean silhouette, including rows without a speed pill.
            if (distance < 9) height = Math.Min(height, 13);
            var color = lit ? active : major ? strong : muted;
            var bar = new Rect(x - 1.6, center - height / 2, 3.2, height);
            dc.DrawRoundedRectangle(color, null, bar, 1.6, 1.6);
            if (spectrum is not null && lit && Period > 0)
            {
                var glint = Math.Abs(x / ActualWidth - (Phase % 1 * 1.24 - .12));
                if (glint < .12)
                {
                    dc.PushOpacity(.48 * (1 - glint / .12));
                    dc.DrawRoundedRectangle(Brushes.White, null, bar, 1.6, 1.6);
                    dc.Pop();
                }
            }
        }
    }
}
