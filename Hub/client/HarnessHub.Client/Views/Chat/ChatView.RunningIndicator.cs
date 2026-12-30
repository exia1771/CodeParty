using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

public partial class ChatView
{
    public static readonly DependencyProperty IsWorkingMembersOpenProperty = DependencyProperty.Register(
        nameof(IsWorkingMembersOpen), typeof(bool), typeof(ChatView), new PropertyMetadata(false));

    /// <summary>True while the running-friends popup above the composer is open.</summary>
    public bool IsWorkingMembersOpen
    {
        get => (bool)GetValue(IsWorkingMembersOpenProperty);
        private set => SetValue(IsWorkingMembersOpenProperty, value);
    }

    private ActivityBarLayout? observedRunningLayout;
    private Window? runningPopupHost;
    private KeyEventHandler? runningPopupHostKeyDown;
    private MouseButtonEventHandler? runningPopupHostMouseDown;
    private MouseButtonEventHandler? runningPopupHostMouseUp;
    private bool closingWorkingMembersPopup;
    private bool suppressNextWorkingIndicatorClick;
    private bool runningReducedMotionSubscribed;
    private bool runningDotsAnimating;
    private bool repositioningWorkingPopup;

    private void InitializeRunningIndicator()
    {
        WorkingMembersPopup.CustomPopupPlacementCallback = PlaceWorkingMembersPopup;
        WorkingMembersList.ItemContainerGenerator.StatusChanged += OnWorkingMembersGeneratorStatusChanged;
        SubscribeRunningReducedMotion();
    }

    private void OnRunningIndicatorLoaded()
    {
        SubscribeRunningReducedMotion();
        UpdateWorkingDotsAnimation();
    }

    private void OnRunningIndicatorUnloaded()
    {
        UnsubscribeRunningReducedMotion();
        ConversationPill.BeginAnimation(WidthProperty, null);
        StopWorkingDotsAnimation();
        CloseWorkingMembersPopup(restoreFocus: false);
        DetachRunningPopupHost();
        ObserveRunningActivityLayout(null);
    }

    private void SubscribeRunningReducedMotion()
    {
        if (runningReducedMotionSubscribed) return;
        Motion.ReducedMotionChanged += OnRunningReducedMotionChanged;
        runningReducedMotionSubscribed = true;
    }

    private void UnsubscribeRunningReducedMotion()
    {
        if (!runningReducedMotionSubscribed) return;
        Motion.ReducedMotionChanged -= OnRunningReducedMotionChanged;
        runningReducedMotionSubscribed = false;
    }

    private void OnRunningReducedMotionChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(UpdateWorkingDotsAnimation);
            return;
        }
        UpdateWorkingDotsAnimation();
    }

    private void OnRunningIndicatorVisibilityChanged()
    {
        if (!IsVisible)
        {
            CloseWorkingMembersPopup(restoreFocus: false);
        }
        UpdateWorkingDotsAnimation();
    }

    private void ObserveRunningActivityLayout(ActivityBarLayout? next)
    {
        if (ReferenceEquals(observedRunningLayout, next)) return;
        if (observedRunningLayout is not null)
        {
            observedRunningLayout.PropertyChanged -= OnRunningActivityLayoutPropertyChanged;
            observedRunningLayout.WorkingRows.CollectionChanged -= OnWorkingRowsCollectionChanged;
        }

        observedRunningLayout = next;
        if (observedRunningLayout is not null)
        {
            observedRunningLayout.PropertyChanged += OnRunningActivityLayoutPropertyChanged;
            observedRunningLayout.WorkingRows.CollectionChanged += OnWorkingRowsCollectionChanged;
        }

        SyncWorkingIndicatorState();
    }

    private void OnWorkingRowsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        SyncWorkingRowDividers();
    }

    private void OnWorkingMembersGeneratorStatusChanged(object? sender, EventArgs args)
    {
        if (WorkingMembersList.ItemContainerGenerator.Status == GeneratorStatus.ContainersGenerated)
        {
            SyncWorkingRowDividers();
        }
    }

    private void OnWorkingRowLoaded(object sender, RoutedEventArgs args)
    {
        SyncWorkingRowDividers();
    }

    private void SyncWorkingRowDividers()
    {
        for (var i = 0; i < WorkingMembersList.Items.Count; i++)
        {
            if (WorkingMembersList.ItemContainerGenerator.ContainerFromIndex(i) is not DependencyObject container) continue;
            var border = FindRowSeparator(container);
            if (border is not null)
            {
                border.BorderThickness = i == 0 ? new Thickness(0) : new Thickness(0, 1, 0, 0);
            }
        }
    }

    private static Border? FindRowSeparator(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Border border && border.Name == "RowSeparator") return border;
            if (FindRowSeparator(child) is { } nested) return nested;
        }
        return null;
    }

    private void OnRunningActivityLayoutPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (null or "" or nameof(ActivityBarLayout.HasWorkingRows) or nameof(ActivityBarLayout.WorkingCount)))
        {
            return;
        }
        SyncWorkingIndicatorState();
    }

    private void SyncWorkingIndicatorState()
    {
        if (observedRunningLayout is not { HasWorkingRows: true })
        {
            var restoreToComposer = WorkingIndicatorButton.IsKeyboardFocusWithin
                || (WorkingMembersPopup.IsOpen && WorkingPopupRoot.IsKeyboardFocusWithin);
            CloseWorkingMembersPopup(restoreFocus: false);
            if (restoreToComposer)
            {
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (IsLoaded && IsVisible && !SearchPalette.IsOpen && !ListFilterPopup.IsOpen
                        && !ActivityFlyout.IsOpen && !ModelPickerPopup.IsOpen && !WorkingMembersPopup.IsOpen
                        && ObservedGroup is not null)
                    {
                        FocusComposer();
                    }
                });
            }
        }
        else if (WorkingMembersPopup.IsOpen)
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, NudgeWorkingMembersPopup);
        }

        UpdateWorkingDotsAnimation();
    }

    // Only animate the outer width. The auto columns keep their natural sizes, including localized text.
    private void OnConversationPillActionsSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!args.WidthChanged || args.PreviousSize.Width <= 0 || !ConversationPill.IsVisible || Motion.IsReduced) return;
        var margin = ConversationPillActions.Margin;
        var inset = margin.Left + margin.Right;
        var from = double.IsNaN(ConversationPill.Width) ? args.PreviousSize.Width + inset : ConversationPill.Width;
        var width = new DoubleAnimation(from, args.NewSize.Width + inset, Motion.Expand)
        {
            EasingFunction = Motion.EaseOut,
            FillBehavior = FillBehavior.Stop,
        };
        ConversationPill.BeginAnimation(WidthProperty, width, HandoffBehavior.SnapshotAndReplace);
    }

    private void UpdateWorkingDotsAnimation()
    {
        if (Motion.IsReduced || !IsVisible) ConversationPill.BeginAnimation(WidthProperty, null);
        var shouldAnimate = IsLoaded && IsVisible && observedRunningLayout is { HasWorkingRows: true } && !Motion.IsReduced;
        if (!shouldAnimate)
        {
            StopWorkingDotsAnimation();
            return;
        }

        if (runningDotsAnimating) return;

        var duration = TimeSpan.FromMilliseconds(1200);
        Ellipse[] dots = [WorkingDot1, WorkingDot2, WorkingDot3];
        TranslateTransform[] shifts = [WorkingDot1Shift, WorkingDot2Shift, WorkingDot3Shift];
        for (var i = 0; i < dots.Length; i++)
        {
            var startMs = i * 190.0;
            var peakMs = startMs + 220.0;
            var settleMs = peakMs + 280.0;

            var opacity = new DoubleAnimationUsingKeyFrames
            {
                Duration = duration,
                RepeatBehavior = RepeatBehavior.Forever
            };
            opacity.KeyFrames.Add(new DiscreteDoubleKeyFrame(0.38, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(startMs))));
            opacity.KeyFrames.Add(new SplineDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(peakMs)), new KeySpline(0.4, 0, 0.2, 1)));
            opacity.KeyFrames.Add(new SplineDoubleKeyFrame(0.38, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(settleMs)), new KeySpline(0.4, 0, 0.2, 1)));

            var shift = new DoubleAnimationUsingKeyFrames
            {
                Duration = duration,
                RepeatBehavior = RepeatBehavior.Forever
            };
            shift.KeyFrames.Add(new DiscreteDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(startMs))));
            shift.KeyFrames.Add(new SplineDoubleKeyFrame(-1.5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(peakMs)), new KeySpline(0.4, 0, 0.2, 1)));
            shift.KeyFrames.Add(new SplineDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(settleMs)), new KeySpline(0.4, 0, 0.2, 1)));

            dots[i].BeginAnimation(UIElement.OpacityProperty, opacity, HandoffBehavior.SnapshotAndReplace);
            shifts[i].BeginAnimation(TranslateTransform.YProperty, shift, HandoffBehavior.SnapshotAndReplace);
        }

        runningDotsAnimating = true;
    }

    private void StopWorkingDotsAnimation()
    {
        WorkingDot1.BeginAnimation(UIElement.OpacityProperty, null);
        WorkingDot2.BeginAnimation(UIElement.OpacityProperty, null);
        WorkingDot3.BeginAnimation(UIElement.OpacityProperty, null);
        WorkingDot1Shift.BeginAnimation(TranslateTransform.YProperty, null);
        WorkingDot2Shift.BeginAnimation(TranslateTransform.YProperty, null);
        WorkingDot3Shift.BeginAnimation(TranslateTransform.YProperty, null);
        WorkingDot1Shift.Y = 0;
        WorkingDot2Shift.Y = 0;
        WorkingDot3Shift.Y = 0;
        WorkingDot1.Opacity = 0.42;
        WorkingDot2.Opacity = 1.0;
        WorkingDot3.Opacity = 0.68;
        runningDotsAnimating = false;
    }

    private void OnWorkingIndicatorClick(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (suppressNextWorkingIndicatorClick)
        {
            suppressNextWorkingIndicatorClick = false;
            if (!WorkingMembersPopup.IsOpen) DetachRunningPopupHost();
            return;
        }

        if (WorkingMembersPopup.IsOpen)
        {
            CloseWorkingMembersPopup(restoreFocus: true);
            return;
        }

        OpenWorkingMembersPopup();
    }

    private void OpenWorkingMembersPopup()
    {
        if (observedRunningLayout is not { HasWorkingRows: true } || !WorkingIndicatorButton.IsVisible) return;

        AttachRunningPopupHost();
        UpdateWorkingPopupWidth();

        WorkingMembersPopup.PlacementTarget = WorkingIndicatorButton;
        WorkingMembersPopup.HorizontalOffset = 0;
        WorkingMembersPopup.VerticalOffset = 0;
        IsWorkingMembersOpen = true;
        WorkingMembersPopup.IsOpen = true;
    }

    /// <summary>Closes the running-friends popup and optionally restores keyboard focus to the 3-dot pill button.</summary>
    public void CloseWorkingMembersPopup(bool restoreFocus) =>
        CloseWorkingMembersPopup(restoreFocus, keepHostForClickSuppression: false);

    private void CloseWorkingMembersPopup(bool restoreFocus, bool keepHostForClickSuppression)
    {
        if (!keepHostForClickSuppression) suppressNextWorkingIndicatorClick = false;
        if (!WorkingMembersPopup.IsOpen)
        {
            IsWorkingMembersOpen = false;
            if (!keepHostForClickSuppression) DetachRunningPopupHost();
            return;
        }

        closingWorkingMembersPopup = true;
        try
        {
            WorkingMembersPopup.IsOpen = false;
        }
        finally
        {
            closingWorkingMembersPopup = false;
        }

        IsWorkingMembersOpen = false;
        if (!keepHostForClickSuppression) DetachRunningPopupHost();
        if (restoreFocus && WorkingIndicatorButton is { IsVisible: true, IsEnabled: true })
        {
            WorkingIndicatorButton.Focus();
        }
    }

    private void OnWorkingMembersPopupClosed(object? sender, EventArgs args)
    {
        IsWorkingMembersOpen = false;
        if (closingWorkingMembersPopup) return;

        // If StaysOpen=False closed the popup because the user pressed the 3-dot pill itself, keep it closed on mouse-up.
        var pressedOnTrigger = Mouse.LeftButton == MouseButtonState.Pressed
            && (WorkingIndicatorButton.IsMouseOver || IsDescendantOf(Mouse.DirectlyOver as DependencyObject, WorkingIndicatorButton));
        if (pressedOnTrigger)
        {
            suppressNextWorkingIndicatorClick = true;
        }
        else
        {
            suppressNextWorkingIndicatorClick = false;
            DetachRunningPopupHost();
        }
    }

    private void OnWorkingMembersPopupPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || !WorkingMembersPopup.IsOpen) return;
        CloseWorkingMembersPopup(restoreFocus: true);
        args.Handled = true;
    }

    private void OnWorkingPopupRootSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (WorkingMembersPopup.IsOpen) NudgeWorkingMembersPopup();
    }

    private void NudgeWorkingMembersPopup()
    {
        if (!WorkingMembersPopup.IsOpen || repositioningWorkingPopup) return;
        repositioningWorkingPopup = true;
        try
        {
            var current = WorkingMembersPopup.HorizontalOffset;
            WorkingMembersPopup.HorizontalOffset = Math.Abs(current) < 0.005 ? 0.01 : 0;
        }
        finally
        {
            repositioningWorkingPopup = false;
        }
    }

    private CustomPopupPlacement[] PlaceWorkingMembersPopup(Size popupSize, Size targetSize, Point offset)
    {
        var anchor = WorkingIndicatorButton;
        var host = runningPopupHost ?? Window.GetWindow(this);
        if (host is null || !anchor.IsVisible)
        {
            return [new CustomPopupPlacement(new Point(0, -popupSize.Height - 4), PopupPrimaryAxis.Vertical)];
        }

        var dpi = VisualTreeHelper.GetDpi(anchor);
        var scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        var scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        var hostWidth = host.ActualWidth > 0 ? host.ActualWidth : host.Width;
        var hostHeight = host.ActualHeight > 0 ? host.ActualHeight : host.Height;
        var popupWidth = popupSize.Width / scaleX;
        var popupHeight = popupSize.Height / scaleY;
        var anchorOrigin = anchor.TranslatePoint(new Point(0, 0), host);
        var targetWidth = anchor.ActualWidth > 0 ? anchor.ActualWidth : targetSize.Width / scaleX;
        var targetHeight = anchor.ActualHeight > 0 ? anchor.ActualHeight : targetSize.Height / scaleY;

        const double edge = 8.0;
        const double outerMarginX = 10.0;
        const double outerMarginTop = 10.0;
        const double outerMarginBottom = 6.0;
        const double anchorGap = 4.0;

        var anchorCenterX = anchorOrigin.X + (targetWidth / 2.0);
        var desiredLeft = anchorCenterX - (popupWidth / 2.0);
        var minLeft = edge - outerMarginX;
        var maxLeft = Math.Max(minLeft, hostWidth - popupWidth - edge + outerMarginX);
        var windowLeft = Math.Clamp(desiredLeft, minLeft, maxLeft);

        var aboveTop = anchorOrigin.Y - popupHeight + outerMarginBottom - anchorGap;
        var placedAbove = aboveTop + outerMarginTop >= edge;
        double windowTop;
        if (placedAbove)
        {
            windowTop = aboveTop;
        }
        else
        {
            var belowTop = anchorOrigin.Y + targetHeight - outerMarginTop + 6.0;
            var maxTop = Math.Max(edge - outerMarginTop, hostHeight - popupHeight - edge + outerMarginBottom);
            windowTop = Math.Clamp(belowTop, edge - outerMarginTop, maxTop);
        }

        var cardWidth = Math.Max(0, popupWidth - (outerMarginX * 2));
        var cardLeftInHost = windowLeft + outerMarginX;
        var arrowWidth = WorkingPopupArrow.Width > 0 ? WorkingPopupArrow.Width : 14.0;
        var maxArrowX = Math.Max(14.0, cardWidth - 14.0 - arrowWidth);
        var arrowLeftInCard = Math.Clamp(anchorCenterX - cardLeftInHost - (arrowWidth / 2.0), 14.0, maxArrowX);
        WorkingPopupArrow.Margin = new Thickness(arrowLeftInCard, -1, 0, 0);
        WorkingPopupArrow.Visibility = placedAbove ? Visibility.Visible : Visibility.Collapsed;

        var relativePoint = new Point((windowLeft - anchorOrigin.X) * scaleX, (windowTop - anchorOrigin.Y) * scaleY);
        return [new CustomPopupPlacement(relativePoint, PopupPrimaryAxis.Vertical)];
    }

    private void AttachRunningPopupHost()
    {
        var host = Window.GetWindow(this);
        if (host is null || ReferenceEquals(runningPopupHost, host)) return;
        DetachRunningPopupHost();

        runningPopupHost = host;
        runningPopupHostKeyDown = OnRunningPopupHostPreviewKeyDown;
        runningPopupHostMouseDown = OnRunningPopupHostPreviewMouseDown;
        runningPopupHostMouseUp = OnRunningPopupHostMouseLeftButtonUp;

        host.AddHandler(Keyboard.PreviewKeyDownEvent, runningPopupHostKeyDown, true);
        host.AddHandler(UIElement.PreviewMouseDownEvent, runningPopupHostMouseDown, true);
        host.AddHandler(UIElement.MouseLeftButtonUpEvent, runningPopupHostMouseUp, true);
        host.Deactivated += OnRunningPopupHostDeactivated;
        host.Closed += OnRunningPopupHostClosed;
        host.SizeChanged += OnRunningPopupHostLayoutChanged;
        host.LocationChanged += OnRunningPopupHostLayoutChanged;
    }

    private void DetachRunningPopupHost()
    {
        if (runningPopupHost is not { } host) return;
        if (runningPopupHostKeyDown is not null) host.RemoveHandler(Keyboard.PreviewKeyDownEvent, runningPopupHostKeyDown);
        if (runningPopupHostMouseDown is not null) host.RemoveHandler(UIElement.PreviewMouseDownEvent, runningPopupHostMouseDown);
        if (runningPopupHostMouseUp is not null) host.RemoveHandler(UIElement.MouseLeftButtonUpEvent, runningPopupHostMouseUp);
        host.Deactivated -= OnRunningPopupHostDeactivated;
        host.Closed -= OnRunningPopupHostClosed;
        host.SizeChanged -= OnRunningPopupHostLayoutChanged;
        host.LocationChanged -= OnRunningPopupHostLayoutChanged;

        runningPopupHost = null;
        runningPopupHostKeyDown = null;
        runningPopupHostMouseDown = null;
        runningPopupHostMouseUp = null;
    }

    private void OnRunningPopupHostPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || !WorkingMembersPopup.IsOpen) return;
        CloseWorkingMembersPopup(restoreFocus: true);
        args.Handled = true;
    }

    private void OnRunningPopupHostPreviewMouseDown(object sender, MouseButtonEventArgs args)
    {
        var source = args.OriginalSource as DependencyObject;
        if (!WorkingMembersPopup.IsOpen || args.ChangedButton != MouseButton.Left)
        {
            if (!IsDescendantOf(source, WorkingIndicatorButton))
            {
                suppressNextWorkingIndicatorClick = false;
            }
            return;
        }

        if (IsDescendantOf(source, WorkingPopupFrame))
        {
            return;
        }

        if (IsDescendantOf(source, WorkingIndicatorButton))
        {
            CloseWorkingMembersPopup(restoreFocus: false, keepHostForClickSuppression: true);
            suppressNextWorkingIndicatorClick = true;
            return;
        }

        CloseWorkingMembersPopup(restoreFocus: false);
    }

    private void OnRunningPopupHostMouseLeftButtonUp(object sender, MouseButtonEventArgs args)
    {
        suppressNextWorkingIndicatorClick = false;
        if (!WorkingMembersPopup.IsOpen)
        {
            DetachRunningPopupHost();
        }
    }

    private void OnRunningPopupHostDeactivated(object? sender, EventArgs args) => CloseWorkingMembersPopup(restoreFocus: false);

    private void OnRunningPopupHostClosed(object? sender, EventArgs args) => CloseWorkingMembersPopup(restoreFocus: false);

    private void OnRunningPopupHostLayoutChanged(object? sender, EventArgs args)
    {
        if (!WorkingMembersPopup.IsOpen) return;
        UpdateWorkingPopupWidth();
        NudgeWorkingMembersPopup();
    }

    private void UpdateWorkingPopupWidth()
    {
        if (runningPopupHost is not { } host) return;
        var hostWidth = host.ActualWidth > 0 ? host.ActualWidth : host.Width;
        var maxWidth = Math.Max(180, Math.Min(380, hostWidth - 28));
        WorkingPopupCard.MaxWidth = maxWidth;
        WorkingPopupCard.MinWidth = Math.Min(240, maxWidth);
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        for (var current = node; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor)) return true;
        }

        return false;
    }
}
