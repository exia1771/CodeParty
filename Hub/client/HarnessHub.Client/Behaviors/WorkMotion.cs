using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using HarnessHub.Client.ViewModels.Overview.Work;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Motion of the 全景 work panel: the soft pulse on a freshly changed file, the breathing halo on the
/// in-progress step, the hover sheen sweep and the running spinner. Every effect checks
/// <see cref="Motion.IsReduced"/> when it starts and degrades to a static state; looping effects only run
/// while their element is visible, so a hidden panel costs nothing. Only render transforms and opacity move.
/// </summary>
public static class WorkMotion
{
    public static readonly TimeSpan PulseDuration = TimeSpan.FromMilliseconds(1800);
    private static readonly TimeSpan HaloPeriod = TimeSpan.FromMilliseconds(1600);
    private static readonly TimeSpan SpinPeriod = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan SheenDuration = TimeSpan.FromMilliseconds(650);

    #region Pulse: a one-shot soft highlight for a file that just changed

    /// <summary>Set on the highlight layer of a row; its DataContext is the <see cref="WorkFileViewModel"/>.</summary>
    public static readonly DependencyProperty PulseProperty = DependencyProperty.RegisterAttached(
        "Pulse", typeof(bool), typeof(WorkMotion), new PropertyMetadata(false, OnPulseChanged));

    public static bool GetPulse(DependencyObject element) => (bool)element.GetValue(PulseProperty);
    public static void SetPulse(DependencyObject element, bool value) => element.SetValue(PulseProperty, value);

    private static void OnPulseChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement element) return;
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 0;
        if (args.NewValue is not true || element.DataContext is not WorkFileViewModel { PulseConsumed: false } file) return;
        // Once per row and snapshot: scrolling a recycled row back into view does not replay it.
        file.PulseConsumed = true;
        if (Motion.IsReduced) return;
        var animation = new DoubleAnimationUsingKeyFrames { Duration = PulseDuration };
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(0.12), Motion.EaseOut));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(0.4)));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1), Motion.EaseOut));
        animation.Freeze();
        element.BeginAnimation(UIElement.OpacityProperty, animation);
    }

    #endregion

    #region Halo: the breathing ring around the in-progress node

    public static readonly DependencyProperty HaloProperty = DependencyProperty.RegisterAttached(
        "Halo", typeof(bool), typeof(WorkMotion), new PropertyMetadata(false, OnLoopChanged));

    public static bool GetHalo(DependencyObject element) => (bool)element.GetValue(HaloProperty);
    public static void SetHalo(DependencyObject element, bool value) => element.SetValue(HaloProperty, value);

    #endregion

    #region Spin: running activity indicator

    public static readonly DependencyProperty SpinProperty = DependencyProperty.RegisterAttached(
        "Spin", typeof(bool), typeof(WorkMotion), new PropertyMetadata(false, OnLoopChanged));

    public static bool GetSpin(DependencyObject element) => (bool)element.GetValue(SpinProperty);
    public static void SetSpin(DependencyObject element, bool value) => element.SetValue(SpinProperty, value);

    #endregion

    private static void OnLoopChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not UIElement element) return;
        element.IsVisibleChanged -= OnLoopVisibleChanged;
        if (args.NewValue is true) element.IsVisibleChanged += OnLoopVisibleChanged;
        UpdateLoop(element);
    }

    private static void OnLoopVisibleChanged(object sender, DependencyPropertyChangedEventArgs args) => UpdateLoop((UIElement)sender);

    private static void UpdateLoop(UIElement element)
    {
        var halo = GetHalo(element);
        var spin = GetSpin(element);
        var run = element.IsVisible && !Motion.IsReduced;
        var scale = Motion.EnsureScale(element);
        var rotate = Motion.EnsureRotate(element);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        element.BeginAnimation(UIElement.OpacityProperty, null);
        if (halo)
        {
            // Static fallback: a steady ring, still visibly different from the other nodes.
            scale.ScaleX = scale.ScaleY = run ? 1 : 1.35;
            element.Opacity = run ? 0.7 : 0.45;
            if (!run) return;
            var grow = new DoubleAnimation(1, 1.85, HaloPeriod) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = Motion.EaseOut };
            var fade = new DoubleAnimation(0.7, 0, HaloPeriod) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = Motion.EaseOut };
            grow.Freeze();
            fade.Freeze();
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
            element.BeginAnimation(UIElement.OpacityProperty, fade);
        }
        else if (spin)
        {
            rotate.Angle = run ? 0 : 45;
            if (!run) return;
            var turn = new DoubleAnimation(0, 360, SpinPeriod) { RepeatBehavior = RepeatBehavior.Forever };
            turn.Freeze();
            rotate.BeginAnimation(RotateTransform.AngleProperty, turn);
        }
        else
        {
            element.Opacity = 1;
            scale.ScaleX = scale.ScaleY = 1;
            rotate.Angle = 0;
        }
    }

    #region Sheen: a light sweep across a row when the pointer arrives

    /// <summary>Set on a non-hit-testable sheen layer; it sweeps whenever its parent row is entered.</summary>
    public static readonly DependencyProperty SheenProperty = DependencyProperty.RegisterAttached(
        "Sheen", typeof(bool), typeof(WorkMotion), new PropertyMetadata(false, OnSheenChanged));

    public static bool GetSheen(DependencyObject element) => (bool)element.GetValue(SheenProperty);
    public static void SetSheen(DependencyObject element, bool value) => element.SetValue(SheenProperty, value);

    private static void OnSheenChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement element) return;
        element.Opacity = 0;
        element.Loaded -= OnSheenLoaded;
        if (args.NewValue is true) element.Loaded += OnSheenLoaded;
        if (element.IsLoaded) OnSheenLoaded(element, new RoutedEventArgs());
    }

    private static void OnSheenLoaded(object sender, RoutedEventArgs args)
    {
        var sheen = (FrameworkElement)sender;
        if (VisualTreeHelper.GetParent(sheen) is not UIElement host) return;
        host.MouseEnter -= Sweep;
        host.MouseEnter += Sweep;
        void Sweep(object _, System.Windows.Input.MouseEventArgs __) => SweepOnce(sheen);
    }

    public static void SweepOnce(FrameworkElement sheen)
    {
        if (Motion.IsReduced || sheen.ActualWidth <= 0) return;
        var translate = Motion.EnsureTranslate(sheen);
        var width = sheen.ActualWidth;
        var move = new DoubleAnimation(-width, width, SheenDuration) { EasingFunction = Motion.EaseOut };
        var fade = new DoubleAnimationUsingKeyFrames { Duration = SheenDuration };
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromPercent(0.2)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromPercent(0.7)));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        move.Freeze();
        fade.Freeze();
        translate.BeginAnimation(TranslateTransform.XProperty, move, HandoffBehavior.SnapshotAndReplace);
        sheen.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }

    #endregion
}
