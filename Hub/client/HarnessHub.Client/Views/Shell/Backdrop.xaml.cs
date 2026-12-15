using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using HarnessHub.Client.Behaviors;

namespace HarnessHub.Client.Views.Shell;

public partial class Backdrop : UserControl
{
    public static readonly DependencyProperty PaletteProperty = DependencyProperty.Register(
        nameof(Palette),
        typeof(IReadOnlyList<Color>),
        typeof(Backdrop),
        new PropertyMetadata(null, OnPaletteChanged));

    private static readonly Vector[][] Drift =
    [
        [new Vector(0, 0), new Vector(0, 0), new Vector(0, 0)],
        [new Vector(90, 40), new Vector(-60, -90), new Vector(120, -30)]
    ];

    private int driftIndex;
    private bool ambientRunning;

    public Backdrop()
    {
        InitializeComponent();
    }

    public IReadOnlyList<Color>? Palette
    {
        get => (IReadOnlyList<Color>?)GetValue(PaletteProperty);
        set => SetValue(PaletteProperty, value);
    }

    /// <summary>Glow strength; dark themes need a little less so text stays calm.</summary>
    public byte Intensity { get; set; } = 0x8C;

    /// <summary>Whether the ambient drift animations are currently running.</summary>
    public bool IsAmbientRunning => ambientRunning;

    public void Refresh() => Apply(Palette, animate: false);

    /// <summary>
    /// Slow ambient wander of the glow, like liquid under glass. Opt-in: every frame recomposes the
    /// translucent window (about 10% of a core measured on the dev machine), so it runs only when
    /// the user enables it and the window is active, materials are on and motion is not reduced.
    /// </summary>
    public void SetAmbient(bool running)
    {
        if (running == ambientRunning)
        {
            return;
        }

        ambientRunning = running;
        Wander(HostA, running, new Vector(140, 90), TimeSpan.FromSeconds(23));
        Wander(HostB, running, new Vector(-120, -110), TimeSpan.FromSeconds(29));
        Wander(HostC, running, new Vector(160, -70), TimeSpan.FromSeconds(31));
    }

    private static void Wander(UIElement host, bool running, Vector reach, TimeSpan period)
    {
        var translate = Motion.EnsureTranslate(host);
        if (!running)
        {
            // Hold where it is; resuming continues from there instead of jumping.
            var x = translate.X;
            var y = translate.Y;
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.X = x;
            translate.Y = y;
            return;
        }

        translate.BeginAnimation(TranslateTransform.XProperty, Loop(reach.X, period));
        translate.BeginAnimation(TranslateTransform.YProperty, Loop(reach.Y, period * 0.8));
    }

    private static DoubleAnimation Loop(double to, TimeSpan period)
    {
        var animation = new DoubleAnimation(to, new Duration(period))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Timeline.SetDesiredFrameRate(animation, 20);
        animation.Freeze();
        return animation;
    }

    private static void OnPaletteChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        var backdrop = (Backdrop)element;
        backdrop.Apply((IReadOnlyList<Color>?)eventArgs.NewValue, animate: eventArgs.OldValue is not null);
    }

    private void Apply(IReadOnlyList<Color>? palette, bool animate)
    {
        if (palette is not { Count: >= 3 })
        {
            return;
        }

        var duration = animate ? Motion.Ambient : TimeSpan.Zero;
        Paint(BlobAInner, BlobAOuter, palette[0], duration);
        Paint(BlobBInner, BlobBOuter, palette[1], duration);
        Paint(BlobCInner, BlobCOuter, palette[2], duration);

        if (animate)
        {
            // Let the glow wander a little on every switch, like liquid settling.
            driftIndex = (driftIndex + 1) % Drift.Length;
            Move(BlobA, Drift[driftIndex][0]);
            Move(BlobB, Drift[driftIndex][1]);
            Move(BlobC, Drift[driftIndex][2]);
        }
    }

    private void Paint(GradientStop inner, GradientStop outer, Color color, TimeSpan duration)
    {
        var strong = Color.FromArgb(Intensity, color.R, color.G, color.B);
        var clear = Color.FromArgb(0, color.R, color.G, color.B);
        Motion.ColorTo(inner, strong, duration);
        Motion.ColorTo(outer, clear, duration);
    }

    private static void Move(UIElement blob, Vector offset)
    {
        var translate = Motion.EnsureTranslate(blob);
        Motion.To(translate, TranslateTransform.XProperty, offset.X, Motion.Ambient);
        Motion.To(translate, TranslateTransform.YProperty, offset.Y, Motion.Ambient);
    }
}
