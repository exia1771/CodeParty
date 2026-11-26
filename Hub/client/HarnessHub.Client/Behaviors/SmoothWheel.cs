using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// <c>behaviors:SmoothWheel.IsEnabled="True"</c> on a pixel-scrolling ScrollViewer (2026-11-10 Exia：左侧会话“滚动本身更加流畅，
/// 目前是跳跃滚动，不得劲”): each wheel notch moves a target offset and the viewer eases toward it every frame, so quick notches
/// accumulate into one glide instead of jumps. Reduced motion jumps straight to the target. Only for small, non-virtualized lists.
/// </summary>
public static class SmoothWheel
{
    private const double NotchPixels = 72;

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(SmoothWheel), new PropertyMetadata(false, OnChanged));

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(State), typeof(SmoothWheel), new PropertyMetadata(null));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private sealed class State(ScrollViewer viewer)
    {
        public double Target = viewer.VerticalOffset;
        public bool Running;
    }

    private static void OnChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not ScrollViewer viewer) return;
        viewer.PreviewMouseWheel -= OnWheel;
        if (args.NewValue is true) viewer.PreviewMouseWheel += OnWheel;
    }

    private static void OnWheel(object sender, MouseWheelEventArgs args)
    {
        var viewer = (ScrollViewer)sender;
        if (viewer.ScrollableHeight <= 0) return;
        args.Handled = true;
        var state = (State?)viewer.GetValue(StateProperty);
        if (state is null || !state.Running) viewer.SetValue(StateProperty, state = new State(viewer));
        state.Target = Math.Clamp(state.Target - args.Delta / 120d * NotchPixels, 0, viewer.ScrollableHeight);
        if (Motion.IsReduced)
        {
            viewer.ScrollToVerticalOffset(state.Target);
            return;
        }
        if (state.Running) return;
        state.Running = true;
        void Step(object? _, EventArgs __)
        {
            var remaining = state.Target - viewer.VerticalOffset;
            if (Math.Abs(remaining) < 0.5 || !viewer.IsLoaded)
            {
                viewer.ScrollToVerticalOffset(state.Target);
                CompositionTarget.Rendering -= Step;
                state.Running = false;
                return;
            }
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset + remaining * 0.22);
        }
        CompositionTarget.Rendering += Step;
    }
}
