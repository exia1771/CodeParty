using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Mvvm;

namespace HarnessHub.Client.Views.Chat;

/// <summary>Per-row metronome. Only the glyph moves, so the text columns never reflow.</summary>
public sealed class EffortNoteVisual : ObservableObject
{
    private readonly RotateTransform tilt = new();
    private readonly ScaleTransform beat = new();
    private readonly ScaleTransform accent = new();
    private int tempo;

    public TransformGroup Transform { get; }
    public Brush Fill { get; private set; } = Brushes.Transparent;
    public Brush Ink { get; private set; } = Brushes.Transparent;

    public EffortNoteVisual() => Transform = new TransformGroup { Children = { tilt, beat, accent } };

    internal void SetColors(Brush tick, Brush text)
    {
        Fill = SystemParameters.HighContrast ? text : tick;
        Ink = text;
        if (!SystemParameters.HighContrast && tick is SolidColorBrush color && text is SolidColorBrush label)
        {
            // Mix the small pitch label toward the theme's text color for contrast.
            var weight = label.Color.G > 160 ? .48 : .32;
            byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * weight);
            var a = color.Color;
            var b = label.Color;
            Ink = new SolidColorBrush(Color.FromRgb(Mix(a.R, b.R), Mix(a.G, b.G), Mix(a.B, b.B)));
            Ink.Freeze();
        }
        OnPropertyChanged(nameof(Fill));
        OnPropertyChanged(nameof(Ink));
    }

    internal void SetTempo(int bpm)
    {
        if (tempo == bpm) return;
        tempo = bpm;
        if (bpm == 0)
        {
            tilt.BeginAnimation(RotateTransform.AngleProperty, null);
            Scale(beat, null);
            Scale(accent, null);
            return;
        }

        DoubleAnimationUsingKeyFrames Loop(double start, double peak, double rest) => new()
        {
            Duration = TimeSpan.FromMinutes(1d / bpm),
            RepeatBehavior = RepeatBehavior.Forever,
            KeyFrames =
            {
                new LinearDoubleKeyFrame(start, KeyTime.FromPercent(0)),
                new EasingDoubleKeyFrame(peak, KeyTime.FromPercent(.18), Motion.EaseOut),
                new EasingDoubleKeyFrame(rest, KeyTime.FromPercent(.4), Motion.EaseOut),
                new EasingDoubleKeyFrame(start, KeyTime.FromPercent(1), Motion.EaseOut)
            }
        };
        tilt.BeginAnimation(RotateTransform.AngleProperty, Loop(-7, 10, 0));
        Scale(beat, Loop(1, 1.06, 1));
    }

    internal void Pulse()
    {
        if (tempo > 0)
            Scale(accent, new DoubleAnimation(1.32, 1, Motion.Expand) { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop });
    }

    private static void Scale(ScaleTransform target, DoubleAnimationBase? animation)
    {
        target.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        target.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
    }
}
