using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Diagnostics;
using HarnessHub.Client.Behaviors;

namespace HarnessHub.Client.Views;

public partial class MainWindow
{
    private bool animateRailNext;
    private bool railPresentedOpen;
    private bool railTransitioning;
    private int railTransitionVersion;
    private EventHandler? railLayoutFrame;
    private TranslateTransform RailDetailsTranslate => (TranslateTransform)RailDetails.RenderTransform;

    private void ApplyRailLayout(ShellLayoutPlan target, double windowWidth, bool animate)
    {
        var open = target.RailDocked || target.RailOverlay;
        var detailWidth = target.RailDocked ? target.RailDetailWidth
            : Math.Clamp(expandedRailWidth, ShellLayout.RailExpandedMinWidth,
                Math.Min(ShellLayout.RailExpandedMaxWidth, Math.Max(ShellLayout.RailExpandedMinWidth,
                    windowWidth - ShellLayout.RailCollapsedWidth - 24)));
        var wasVisible = RailDetailsHost.Visibility == Visibility.Visible;
        var currentOffset = RailDetailsTranslate.X;
        var fromWidth = RailDetailColumn.ActualWidth;
        var fromRightWidth = OverviewColumn.ActualWidth;
        StopRailTransition(releaseRefresh: false);

        if (!animate || Motion.IsReduced || !IsLoaded || (open == railPresentedOpen && !wasVisible))
        {
            CommitRailLayout(target, detailWidth);
            return;
        }

        var keyboardOpened = open && Rail.IsKeyboardFocusWithin
            && InputManager.Current.MostRecentInputDevice is KeyboardDevice;
        if (!open && wasVisible && RailDetailsHost.ActualWidth > 0)
            detailWidth = RailDetailsHost.ActualWidth;

        ConfigureRailHost(overlay: true, detailWidth);
        // The sliding content owns its background. An opaque, full-width host would
        // hide the chat in the part of the detail column that has already slid away.
        RailDetailsHost.Background = Brushes.Transparent;
        RailDetailsHost.Visibility = Visibility.Visible;
        RailDetailsHost.IsHitTestVisible = false;
        RailSplitter.IsEnabled = false;
        RailScrim.Visibility = target.RailOverlay ? Visibility.Visible : Visibility.Collapsed;
        var from = wasVisible ? currentOffset : -detailWidth;
        var to = open ? 0 : -detailWidth;
        RailDetailsTranslate.X = from;
        railTransitioning = true;
        viewModel.SetRailTransitioning(true);
        var version = ++railTransitionVersion;
        var toWidth = target.RailDetailWidth;
        RailDetailColumn.MinWidth = 0;
        RailDetailColumn.MaxWidth = double.PositiveInfinity;
        RailDetailColumn.Width = new GridLength(fromWidth);
        ApplyRailRightWidth(target, windowWidth, fromRightWidth);
        ChatView.HoldReadingPosition();
        var started = Stopwatch.GetTimestamp();
        // Move the detail edge and reflow the chat together. Keep text at its real
        // font size rather than stretching a bitmap or scaling glyphs during motion.
        railLayoutFrame = (_, _) =>
        {
            if (version != railTransitionVersion || isClosed) return;
            var progress = Math.Clamp(Stopwatch.GetElapsedTime(started).TotalMilliseconds / Motion.Expand.TotalMilliseconds, 0, 1);
            var eased = Motion.EaseOut.Ease(progress);
            ChatView.HoldReadingPosition();
            RailDetailColumn.Width = new GridLength(Math.Max(0, fromWidth + (toWidth - fromWidth) * eased));
            ApplyRailRightWidth(target, windowWidth, fromRightWidth + (target.RightWidth - fromRightWidth) * eased);
            RailDetailsTranslate.X = from + (to - from) * eased;
            if (progress < 1) return;
            StopRailTransition(releaseRefresh: false);
            RailDetailsTranslate.X = to;
            CommitRailLayout(target, detailWidth);
            if (target.RightDocked) OverviewColumn.MinWidth = ShellLayout.RightMinWidth;
            // A later click or keystroke wins; never restore a stale composer caret or focus target.
            if (keyboardOpened && Rail.IsKeyboardFocusWithin)
                RailDetails.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        };
        CompositionTarget.Rendering += railLayoutFrame;
    }

    private void ApplyRailRightWidth(ShellLayoutPlan target, double windowWidth, double requestedWidth)
    {
        if (!target.RightDocked) return;
        // At a tight width the right panel gives up a little space while details open.
        // Use this frame's left width, not the final plan, to avoid an over-budget frame.
        var railWidth = ShellLayout.RailCollapsedWidth + RailDetailColumn.Width.Value;
        OverviewColumn.MinWidth = 0;
        OverviewColumn.MaxWidth = ShellLayout.RightWidthLimit(windowWidth, railWidth);
        OverviewColumn.Width = new GridLength(Math.Max(0, Math.Min(requestedWidth, OverviewColumn.MaxWidth)));
    }

    private void CommitRailLayout(ShellLayoutPlan target, double detailWidth)
    {
        var open = target.RailDocked || target.RailOverlay;
        if (!open && RailDetailsHost.IsKeyboardFocusWithin)
            FocusRailToggle();
        // Capture the current reading position immediately before reflow, after any input during the animation.
        ChatView.HoldReadingPosition();
        RailColumn.Width = new GridLength(ShellLayout.RailCollapsedWidth);
        RailDetailColumn.MinWidth = target.RailDocked ? ShellLayout.RailExpandedMinWidth : 0;
        RailDetailColumn.MaxWidth = target.RailDocked
            ? Math.Max(ShellLayout.RailExpandedMinWidth, Math.Min(ShellLayout.RailExpandedMaxWidth,
                Root.ActualWidth - ShellLayout.RailCollapsedWidth - ShellLayout.ChatWidthBudget(Root.ActualWidth) - target.RightWidth))
            : double.PositiveInfinity;
        RailDetailColumn.Width = new GridLength(target.RailDetailWidth);
        RailGap.Width = new GridLength(0);
        ConfigureRailHost(target.RailOverlay, detailWidth);
        RailDetailsHost.SetResourceReference(Border.BackgroundProperty, "Brush.BackdropSolid");
        RailDetailsTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        RailDetailsTranslate.X = 0;
        RailDetailsHost.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        RailDetailsHost.IsHitTestVisible = true;
        RailSplitter.IsEnabled = target.RailDocked;
        RailSplitter.Visibility = target.RailDocked ? Visibility.Visible : Visibility.Collapsed;
        RailScrim.Visibility = target.RailOverlay ? Visibility.Visible : Visibility.Collapsed;
        railPresentedOpen = open;
        railTransitioning = false;
        viewModel.SetRailTransitioning(false);
    }

    private void ConfigureRailHost(bool overlay, double detailWidth)
    {
        Grid.SetColumnSpan(RailDetailsHost, overlay ? 5 : 1);
        RailDetailsHost.HorizontalAlignment = overlay ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        RailDetailsHost.Width = overlay ? detailWidth : double.NaN;
        Panel.SetZIndex(RailDetailsHost, overlay ? 5 : 0);
        RailDetailsHost.Effect = overlay ? TryFindResource("Effect.Raised") as System.Windows.Media.Effects.Effect : null;
    }

    private void StopRailTransition(bool releaseRefresh = true)
    {
        ++railTransitionVersion;
        if (railLayoutFrame is not null)
        {
            CompositionTarget.Rendering -= railLayoutFrame;
            railLayoutFrame = null;
        }
        var offset = RailDetailsTranslate.X;
        RailDetailsTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        RailDetailsTranslate.X = offset;
        if (releaseRefresh && railTransitioning)
        {
            railTransitioning = false;
            viewModel.SetRailTransitioning(false);
        }
    }

    private void FocusRailToggle()
    {
        if (Rail.FindName("ExpandAction") is ToggleButton toggle) toggle.Focus();
        else Rail.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }
}
