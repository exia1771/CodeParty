using System.Windows;
using System.Windows.Media.Animation;
using HarnessHub.Client.Behaviors;

namespace HarnessHub.Client.Controls;

/// <summary>
/// Glides a metric bar's drawn proportions from what is on screen to the newly reported ones
/// (2026-11-10 Exia: the session bars should feel livelier). Only rendering is animated — the bar's
/// reported values, <c>Segments</c>, hover readouts and UIA names always use the target values. No motion
/// before the bar is loaded, under reduced motion, or when either side of a value is unknown (NaN):
/// an unknown proportion is never invented by interpolation.
/// </summary>
internal sealed class ShareTween(FrameworkElement owner, DependencyProperty blend, double[] initial)
{
    private static readonly Duration Length = new(TimeSpan.FromMilliseconds(420));
    private double[] from = (double[])initial.Clone();
    private double[] to = (double[])initial.Clone();

    public double[] Shown()
    {
        var t = Math.Clamp((double)owner.GetValue(blend), 0, 1);
        var shown = new double[to.Length];
        for (var index = 0; index < to.Length; index++)
        {
            shown[index] = double.IsFinite(from[index]) && double.IsFinite(to[index]) ? from[index] + (to[index] - from[index]) * t : to[index];
        }
        return shown;
    }

    public void Retarget(double[] next)
    {
        var current = Shown();
        var unknownFlip = current.Zip(next).Any(pair => double.IsFinite(pair.First) != double.IsFinite(pair.Second));
        to = (double[])next.Clone();
        if (!owner.IsLoaded || Motion.IsReduced || unknownFlip)
        {
            from = (double[])next.Clone();
            owner.BeginAnimation(blend, null);
            owner.SetValue(blend, 1d);
            return;
        }

        from = current;
        var animation = new DoubleAnimation(0, 1, Length) { EasingFunction = Motion.EaseOut };
        animation.Freeze();
        owner.BeginAnimation(blend, animation, HandoffBehavior.SnapshotAndReplace);
    }
}
