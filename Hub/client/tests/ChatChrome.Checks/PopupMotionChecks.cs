using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;

internal static class PopupMotionChecks
{
    internal static void MeasureFriends(MainWindow main, Action open, Action close)
    {
        Require(!Motion.IsReduced, "Enable Windows animations to measure the entrance");
        Console.WriteLine($"tier={RenderCapability.Tier >> 16} dpi={VisualTreeHelper.GetDpi(main).PixelsPerInchX}");
        for (var run = 0; run < 6; run++)
        {
            var frames = new List<(double Time, double Scale, bool Editor)>();
            var last = TimeSpan.MinValue;
            var timer = Stopwatch.StartNew();
            void Sample(object? sender, EventArgs args)
            {
                var time = ((RenderingEventArgs)args).RenderingTime;
                if (last == time || main.FriendSurface is not { } popup) return;
                last = time;
                frames.Add((timer.Elapsed.TotalMilliseconds, popup.Card.RenderTransform.Value.M11, popup.Editor.IsVisible));
            }

            CompositionTarget.Rendering += Sample;
            try
            {
                open();
                WaitFor(() => frames.Count > 0 && frames[^1].Scale == 1 && frames[^1].Editor, "friends entrance did not finish");
            }
            finally { CompositionTarget.Rendering -= Sample; }

            // Include the last resting frame before the first change, not any earlier layout passes.
            var firstChange = frames.FindIndex(f => f.Scale != frames[0].Scale);
            Require(firstChange > 0, "no animated frames observed");
            var moving = frames.Skip(firstChange - 1).ToArray();
            var gaps = moving.Zip(moving.Skip(1), (a, b) => b.Time - a.Time).Order().ToArray();
            Console.WriteLine($"run={run} first_ms={frames[0].Time:F1} editor_ms={frames.First(f => f.Editor).Time:F1} " +
                $"motion_ms={moving[0].Time:F1} end_ms={frames[^1].Time:F1} scales={moving.Select(f => f.Scale).Distinct().Count()} " +
                $"median_gap_ms={gaps[gaps.Length / 2]:F1} max_gap_ms={gaps[^1]:F1}");
            close();
            Require(main.FriendSurface is null, "friends popup did not close");
        }
    }

    private static void CheckWindowBody(string style)
    {
        var host = new Window
        {
            Style = (Style)Application.Current.FindResource(style), Content = new System.Windows.Controls.TextBlock { Text = "Sample" },
            Width = 460, Height = 320, ShowActivated = false, ShowInTaskbar = false
        };
        try
        {
            host.Show();
            host.ApplyTemplate();
            var body = (FrameworkElement)host.Template.FindName("WindowBody", host);
            Require(body.RenderTransform.Value.IsIdentity && host.Opacity == 1, $"{style} transformed its native frame");
            if (!Motion.IsReduced) Require(body.Opacity is > 0 and < 1, $"{style} did not fade its body");
            WaitFor(() => AtRest(body, body), $"{style} fade did not settle");
            host.Hide();
            host.Show();
            if (!Motion.IsReduced) Require(body.Opacity < 1, $"{style} did not animate on reopen");
            host.Hide();
            Require(AtRest(body, body), $"{style} kept a hidden animation");
        }
        finally { host.Close(); }
    }

    internal static void Run()
    {
        CheckWindowBody("HubWindow");
        CheckWindowBody("MemberPanelWindow");
        var form = new BranchForm(null, "Synthetic branch", _ => Task.FromResult<string?>(null))
            { Visibility = Visibility.Collapsed };
        var window = new Window { Content = form, Width = 640, Height = 440, ShowActivated = false, ShowInTaskbar = false };
        var reduced = Motion.IsReduced;
        try
        {
            window.Show();
            form.Visibility = Visibility.Visible;
            if (!reduced)
            {
                Require(form.Opacity == 0 && form.Card.RenderTransform.Value.M11 is > 0.9 and < 1,
                    "form flashed at full size before the first frame");
                // Synchronous layout work before rendering must not consume the transition.
                Thread.Sleep(Motion.DialogEnter);
                WaitFor(() => form.HasAnimatedProperties, "animation clock never started");
                Require(form.Opacity < 1 && form.RenderTransform.Value.IsIdentity,
                    "form entrance skipped or scaled the scrim");
                var size = form.Card.RenderSize;
                WaitForRest(form, form.Card);
                Require(form.Card.RenderSize == size, "entrance changed the form layout");

                form.Visibility = Visibility.Collapsed;
                form.Visibility = Visibility.Visible;
                Require(form.Opacity == 0, "form did not replay on reopen");
                form.Visibility = Visibility.Collapsed;
                Require(form.Opacity == 1 && form.Card.RenderTransform.Value.IsIdentity, "early close left a pending entrance");
                form.Visibility = Visibility.Visible;
                WaitFor(() => form.HasAnimatedProperties, "reopening after early close lost its entrance");
            }

            Motion.SetUserReduced(true);
            Require(AtRest(form, form.Card), "reducing motion did not immediately finish the entrance");
            form.Visibility = Visibility.Collapsed;
            form.Visibility = Visibility.Visible;
            Require(AtRest(form, form.Card), "form animated with reduced motion");
            Console.WriteLine($"PASS: popup entrance, replay, cancellation and reduced motion (animations enabled: {!reduced})");
        }
        finally
        {
            window.Close();
            Motion.SetUserReduced(reduced);
        }
    }

    internal static void WaitForRest(FrameworkElement layer, FrameworkElement card)
    {
        Require(layer.IsVisible && card.IsVisible, $"popup {card.Name} is not visible");
        if (!Motion.IsReduced)
            Require(card.RenderTransformOrigin == new Point(.5, .5) && card.RenderTransform is TransformGroup,
                $"missing centered entrance on {layer.GetType().Name}/{card.Name}");
        WaitFor(() => AtRest(layer, card), $"popup did not settle on {layer.GetType().Name}/{card.Name}");
    }

    private static bool AtRest(FrameworkElement layer, FrameworkElement card) =>
        !layer.HasAnimatedProperties && layer.Opacity == 1 && !card.HasAnimatedProperties
        && card.Opacity == 1 && card.RenderTransform.Value.IsIdentity;

    private static void WaitFor(Func<bool> condition, string reason)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(4))
        {
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            Thread.Sleep(5);
        }
        Require(condition(), reason);
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}
