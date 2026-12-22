using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// Unified friend/provider/model/effort selection view hosted in <see cref="ModelPickerPopupHost"/>.
/// Uses the same dynamic palette tokens as the friend detail surface so light, dark, and high-contrast stay aligned.
/// The per-member selector uses the receiver's effort options; animation clocks belong to a visible host only.
/// </summary>
public partial class ModelPickerPopupView : UserControl
{
    private const double DefaultLeftColumnWidth = 216;
    private const double MinRightColumnWidth = 260;
    private const double CompactLeftRailThreshold = 128;

    private static readonly DependencyPropertyKey IsCompactLeftRailPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsCompactLeftRail), typeof(bool), typeof(ModelPickerPopupView), new PropertyMetadata(false));
    public static readonly DependencyProperty IsCompactLeftRailProperty = IsCompactLeftRailPropertyKey.DependencyProperty;

    public static readonly DependencyProperty FillsHostProperty = DependencyProperty.Register(
        nameof(FillsHost), typeof(bool), typeof(ModelPickerPopupView),
        new PropertyMetadata(false, (target, _) => ((ModelPickerPopupView)target).ApplyHostMode()));

    private INotifyPropertyChanged? observedContext;
    private Window? owner;
    private bool ownerDeactivated;
    private double lastExpandedWidth = DefaultLeftColumnWidth;
    private Storyboard? speedFlow;
    private TranslateTransform? sweep;
    private Border? activePill;
    private Ellipse? speedDot;
    private bool motionUpdateScheduled;
    private double preferredLeftColumnWidth = DefaultLeftColumnWidth;
    private double preDragLeftColumnWidth = DefaultLeftColumnWidth;
    private double dragStartVisibleWidth;
    private double dragTargetVisibleWidth;
    private bool splitterDragActive;
    private double keyStartVisibleWidth;
    private bool hasKeyStartWidth;

    public ModelPickerPopupView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            StopSpeedFlow();
            ObserveContext();
            CatalogScroll.ScrollToTop();
            ScheduleMotionUpdate();
        };
        SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width > 0) ApplyPreferredLeftColumnWidth(AvailableSplitWidth(e.NewSize.Width));
        };
        Loaded += (_, _) =>
        {
            ApplyHostMode();
            ApplyPreferredLeftColumnWidth(AvailableSplitWidth(ActualWidth));
            ObserveContext();
            owner = Window.GetWindow(this);
            if (owner is null && Parent is Popup { PlacementTarget: { } anchor }) owner = Window.GetWindow(anchor);
            if (owner is not null)
            {
                owner.Deactivated += OnOwnerDeactivated;
                owner.Activated += OnOwnerActivated;
            }
            ownerDeactivated = false;
            Motion.ReducedMotionChanged += OnMotionChanged;
            ScheduleMotionUpdate();
        };
        Unloaded += (_, _) =>
        {
            if (owner is not null)
            {
                owner.Deactivated -= OnOwnerDeactivated;
                owner.Activated -= OnOwnerActivated;
                owner = null;
            }
            if (observedContext is not null) observedContext.PropertyChanged -= OnViewModelPropertyChanged;
            observedContext = null;
            Motion.ReducedMotionChanged -= OnMotionChanged;
            StopSpeedFlow();
        };
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false) StopSpeedFlow();
            else ScheduleMotionUpdate();
        };
        EffortStepsList.ItemContainerGenerator.StatusChanged += (_, _) => ScheduleMotionUpdate();
    }

    public bool FillsHost
    {
        get => (bool)GetValue(FillsHostProperty);
        set => SetValue(FillsHostProperty, value);
    }

    public bool IsCompactLeftRail => (bool)GetValue(IsCompactLeftRailProperty);

    public event Action? CloseRequested;

    public event Action<double>? LeftPaneWidthCommitted;

    public FrameworkElement PopupCard => CardRoot;

    public double LeftPaneWidth => LeftColumn.ActualWidth;

    public double PreferredLeftPaneWidth => preferredLeftColumnWidth;

    public double RightPaneWidth => RightColumn.ActualWidth;

    internal bool IsSpeedFlowActive => speedFlow is not null;
    internal TimeSpan SpeedFlowPeriod { get; private set; }
    internal double SpeedFlowOffset => sweep?.X ?? 0;

    public void FocusDefault()
    {
        if (!IsVisible) return;
        if (!SearchBox.IsLoaded)
        {
            RoutedEventHandler? onLoaded = null;
            onLoaded = (_, _) =>
            {
                SearchBox.Loaded -= onLoaded;
                if (IsVisible) SearchBox.Focus();
            };
            SearchBox.Loaded += onLoaded;
            return;
        }
        SearchBox.Focus();
    }

    public void ApplyHostBounds(double hostWidth, double hostHeight)
    {
        if (FillsHost) return;
        var cardWidth = hostWidth > 0 ? Math.Min(640, Math.Max(300, hostWidth - 32)) : 640;
        var cardHeight = hostHeight > 0
            ? Math.Min(400, Math.Max(240, Math.Min(hostHeight - 32, Math.Max(360, hostHeight - 96))))
            : 400;
        CardRoot.Width = cardWidth;
        CardRoot.Height = cardHeight;
        ApplyPreferredLeftColumnWidth(InnerSplitWidth(cardWidth));
    }

    /// <summary>Restores the user's preferred left pane width (clamped temporarily if the current host is narrower).</summary>
    public void RestoreLeftColumnWidth(double? savedWidth, double? availableWidth = null)
    {
        preferredLeftColumnWidth = savedWidth is > 0 and var width && double.IsFinite(width)
            ? ClampPreferenceBounds(width)
            : DefaultLeftColumnWidth;
        preDragLeftColumnWidth = preferredLeftColumnWidth;
        var totalWidth = availableWidth ?? AvailableSplitWidth(ActualWidth);
        ApplyPreferredLeftColumnWidth(totalWidth);
    }

    /// <summary>Updates and commits a user-chosen left pane width (used by splitter actions and checks).</summary>
    public void CommitLeftColumnWidth(double width)
    {
        if (!double.IsFinite(width) || width <= 0) return;
        preferredLeftColumnWidth = ClampPreferenceBounds(width);
        preDragLeftColumnWidth = preferredLeftColumnWidth;
        ApplyPreferredLeftColumnWidth(AvailableSplitWidth(ActualWidth));
        LeftPaneWidthCommitted?.Invoke(Math.Round(preferredLeftColumnWidth));
    }

    private void ApplyHostMode()
    {
        if (FillsHost)
        {
            CardRoot.Margin = new Thickness(0);
            CardRoot.Width = double.NaN;
            CardRoot.Height = double.NaN;
            CardRoot.MaxHeight = double.PositiveInfinity;
            CardRoot.HorizontalAlignment = HorizontalAlignment.Stretch;
            CardRoot.VerticalAlignment = VerticalAlignment.Stretch;
            CardRoot.Effect = null;
            LeftPaneBorder.CornerRadius = new CornerRadius(0);
            return;
        }

        CardRoot.Margin = new Thickness(12);
        // Keep host-applied bounds when the popup opens/reloads; fall back to the wide default before any host sizing.
        if (double.IsNaN(CardRoot.Width) || CardRoot.Width <= 0) CardRoot.Width = 640;
        if (double.IsNaN(CardRoot.Height) || CardRoot.Height <= 0) CardRoot.Height = 400;
        CardRoot.MaxHeight = double.PositiveInfinity;
        CardRoot.HorizontalAlignment = HorizontalAlignment.Left;
        CardRoot.VerticalAlignment = VerticalAlignment.Top;
        CardRoot.Effect = TryFindResource("Effect.Floating") as Effect;
        LeftPaneBorder.CornerRadius = new CornerRadius(11, 0, 0, 11);
    }

    private void ObserveContext()
    {
        if (observedContext is not null) observedContext.PropertyChanged -= OnViewModelPropertyChanged;
        observedContext = IsLoaded ? DataContext as INotifyPropertyChanged : null;
        if (observedContext is not null) observedContext.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ModelPickerPopupViewModel.SelectedMember) or nameof(ModelPickerPopupViewModel.SearchQuery))
            CatalogScroll.ScrollToTop();

        if (args.PropertyName is nameof(ModelPickerPopupViewModel.SelectedEffortIndex) or nameof(ModelPickerPopupViewModel.HasEfforts)
            or nameof(ModelPickerPopupViewModel.SpeedIcon) or nameof(ModelPickerPopupViewModel.HasServiceTiers) or null or "")
            ScheduleMotionUpdate();
    }

    private void OnOwnerDeactivated(object? sender, EventArgs args)
    {
        ownerDeactivated = true;
        StopSpeedFlow();
    }

    private void OnOwnerActivated(object? sender, EventArgs args)
    {
        ownerDeactivated = false;
        ScheduleMotionUpdate();
    }

    private void OnMotionChanged()
    {
        if (Motion.IsReduced) StopSpeedFlow();
        else ScheduleMotionUpdate();
    }

    private void ScheduleMotionUpdate()
    {
        if (!IsLoaded || motionUpdateScheduled) return;
        motionUpdateScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            motionUpdateScheduled = false;
            UpdateSpeedFlow();
        });
    }

    private void UpdateSpeedFlow()
    {
        if (!IsLoaded || !IsVisible || ownerDeactivated || Motion.IsReduced || SystemParameters.HighContrast
            || !ModelSpeedButton.IsVisible || SpeedBolt.Kind is not ("LightningFast" or "LightningUltrafast"))
        {
            StopSpeedFlow();
            return;
        }

        var step = EffortStepsList.Tag is int index ? EffortButton(index) : null;
        var pill = step?.Template.FindName("Pill", step) as Border;
        var period = TimeSpan.FromMilliseconds(SpeedBolt.Kind == "LightningUltrafast" ? 720 : 1800);
        if (speedFlow is not null && ReferenceEquals(activePill, pill) && SpeedFlowPeriod == period) return;
        StopSpeedFlow();

        var amber = ((SolidColorBrush)FindResource("Brush.Presence.Waiting")).Color;
        var teal = ((SolidColorBrush)FindResource("Brush.Presence.Working")).Color;
        var storyboard = new Storyboard();
        void Animate(FrameworkElement target, string property, double from, double to, double milliseconds, bool pulse = false)
        {
            var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(milliseconds))
            {
                RepeatBehavior = RepeatBehavior.Forever,
                AutoReverse = pulse,
                EasingFunction = pulse ? new SineEase { EasingMode = EasingMode.EaseInOut } : null
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, new PropertyPath(property));
            storyboard.Children.Add(animation);
        }

        Animate(SpeedBolt, "(UIElement.RenderTransform).(ScaleTransform.ScaleX)", 1, 1.2, 800, pulse: true);
        Animate(SpeedBolt, "(UIElement.RenderTransform).(ScaleTransform.ScaleY)", 1, 1.2, 800, pulse: true);
        if (EffortBarHost.IsVisible)
        {
            sweep = new TranslateTransform();
            SpeedSweep.Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                RelativeTransform = sweep,
                GradientStops =
                {
                    new GradientStop(teal with { A = 0 }, 0),
                    new GradientStop(teal, 0.4),
                    new GradientStop(amber, 0.6),
                    new GradientStop(amber with { A = 0 }, 1)
                }
            };
            Animate(SpeedSweep, "(Border.Background).(Brush.RelativeTransform).(TranslateTransform.X)", -1, 1, period.TotalMilliseconds);
        }

        if (pill is not null && step is not null)
        {
            activePill = pill;
            var rotation = new RotateTransform(0, 0.5, 0.5);
            pill.BorderBrush = new LinearGradientBrush(teal, amber, 0) { RelativeTransform = rotation };
            pill.Effect = new DropShadowEffect { Color = teal, BlurRadius = 10, Opacity = 0.32, ShadowDepth = 0 };
            Animate(pill, "(Border.BorderBrush).(Brush.RelativeTransform).(RotateTransform.Angle)", 0, 360, 2400);
            speedDot = (Ellipse)step.Template.FindName("SpeedDot", step);
            speedDot.Visibility = Visibility.Visible;
            speedDot.Effect = new DropShadowEffect { Color = amber, BlurRadius = 6, ShadowDepth = 0 };
            Animate(speedDot, "Opacity", 0.35, 1, 600, pulse: true);
        }

        SpeedFlowPeriod = period;
        speedFlow = storyboard;
        storyboard.Begin(this, isControllable: true);
    }

    private void StopSpeedFlow()
    {
        if (speedFlow is null) return;
        speedFlow.Remove(this);
        speedFlow = null;
        SpeedFlowPeriod = TimeSpan.Zero;
        SpeedSweep.Background = null;
        sweep = null;
        if (activePill is not null)
        {
            activePill.ClearValue(Border.BorderBrushProperty);
            activePill.Effect = null;
            activePill = null;
        }
        if (speedDot is not null)
        {
            speedDot.Visibility = Visibility.Collapsed;
            speedDot.Effect = null;
            speedDot = null;
        }
    }

    private void OnToggleMemberRail(object sender, RoutedEventArgs args)
    {
        if (!IsCompactLeftRail) lastExpandedWidth = preferredLeftColumnWidth;
        CommitLeftColumnWidth(IsCompactLeftRail ? lastExpandedWidth : LeftColumn.MinWidth);
    }

    private void OnSplitBodySizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = AvailableSplitWidth(ActualWidth);
        if (width <= 0) width = e.NewSize.Width;
        if (width <= 0) return;
        ApplyPreferredLeftColumnWidth(width);
    }

    private void OnLeftPaneSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateCompactLeftRail(e.NewSize.Width);

    private void UpdateCompactLeftRail(double width)
    {
        if (width <= 0 || !double.IsFinite(width)) return;
        var compact = width < CompactLeftRailThreshold;
        if (IsCompactLeftRail != compact) SetValue(IsCompactLeftRailPropertyKey, compact);
    }

    private double AvailableSplitWidth(double controlWidth)
    {
        if (!FillsHost)
        {
            var cardWidth = CardRoot.ActualWidth > 0 ? CardRoot.ActualWidth : CardRoot.Width;
            if (double.IsFinite(cardWidth) && cardWidth > 0) return InnerSplitWidth(cardWidth);
        }
        return controlWidth > 0 ? InnerSplitWidth(controlWidth) : 0;
    }

    private double InnerSplitWidth(double outerWidth) =>
        outerWidth > 0 ? Math.Max(0, outerWidth - CardRoot.BorderThickness.Left - CardRoot.BorderThickness.Right) : 0;

    private void OnSplitterDragStarted(object sender, DragStartedEventArgs e)
    {
        dragStartVisibleWidth = ResolveClampedVisibleLeftWidth();
        dragTargetVisibleWidth = dragStartVisibleWidth;
        splitterDragActive = dragStartVisibleWidth > 0;
        preDragLeftColumnWidth = preferredLeftColumnWidth;
    }

    private void OnSplitterDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!splitterDragActive) return;
        var maxAllowed = MaxAllowedLeftWidth(AvailableSplitWidth(ActualWidth));
        var target = Math.Clamp(dragTargetVisibleWidth + e.HorizontalChange, LeftColumn.MinWidth, maxAllowed);
        dragTargetVisibleWidth = target;
        if (!LeftColumn.Width.IsAbsolute || Math.Abs(LeftColumn.Width.Value - target) >= 0.05)
        {
            // GridSplitter wraps back to the drag-start width when a delta crosses the neighbor minimum;
            // keep the visible splitter at the clamped boundary instead of letting that wrap flash through.
            LeftColumn.Width = new GridLength(target);
        }
    }

    private void OnSplitterDragCompleted(object sender, DragCompletedEventArgs e)
    {
        splitterDragActive = false;
        if (e.Canceled)
        {
            preferredLeftColumnWidth = preDragLeftColumnWidth;
            ApplyPreferredLeftColumnWidth(AvailableSplitWidth(ActualWidth));
            return;
        }

        CommitSplitterDisplacement(dragStartVisibleWidth);
    }

    private void OnSplitterPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right) || hasKeyStartWidth) return;
        keyStartVisibleWidth = ResolveClampedVisibleLeftWidth();
        hasKeyStartWidth = keyStartVisibleWidth > 0;
    }

    private void OnSplitterKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right)) return;
        var hadStart = hasKeyStartWidth;
        var start = keyStartVisibleWidth;
        hasKeyStartWidth = false;
        if (!hadStart) return;

        CommitSplitterDisplacement(start);
    }

    private void OnSplitterLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        hasKeyStartWidth = false;
    }

    private void CommitSplitterDisplacement(double startVisibleWidth)
    {
        var raw = ResolveCurrentLeftWidth();
        if (raw <= 0)
        {
            preferredLeftColumnWidth = preDragLeftColumnWidth;
            return;
        }

        var available = AvailableSplitWidth(ActualWidth);
        var maxAllowed = MaxAllowedLeftWidth(available);
        var clamped = Math.Clamp(raw, LeftColumn.MinWidth, maxAllowed);
        if (Math.Abs(raw - clamped) >= 0.5)
        {
            // Keep the right pane within its minimum readable width if GridSplitter stepped past the clamp ceiling.
            LeftColumn.Width = new GridLength(clamped);
        }

        if (Math.Abs(clamped - startVisibleWidth) < 0.5
            || (clamped >= maxAllowed - 0.5 && preferredLeftColumnWidth > clamped))
        {
            preferredLeftColumnWidth = preDragLeftColumnWidth;
            return;
        }

        preferredLeftColumnWidth = ClampPreferenceBounds(clamped);
        preDragLeftColumnWidth = preferredLeftColumnWidth;
        LeftPaneWidthCommitted?.Invoke(Math.Round(preferredLeftColumnWidth));
    }

    private double ResolveCurrentLeftWidth() =>
        LeftColumn.Width.IsAbsolute && LeftColumn.Width.Value > 0 ? LeftColumn.Width.Value : LeftColumn.ActualWidth;

    private double ResolveClampedVisibleLeftWidth()
    {
        var raw = LeftColumn.ActualWidth > 0 ? LeftColumn.ActualWidth : ResolveCurrentLeftWidth();
        if (raw <= 0) return 0;
        var maxAllowed = MaxAllowedLeftWidth(AvailableSplitWidth(ActualWidth));
        return Math.Clamp(raw, LeftColumn.MinWidth, maxAllowed);
    }

    private double MaxAllowedLeftWidth(double totalWidth) =>
        totalWidth > 0
            ? Math.Max(LeftColumn.MinWidth, Math.Min(LeftColumn.MaxWidth, totalWidth - MinRightColumnWidth))
            : LeftColumn.MaxWidth;

    private double ClampPreferenceBounds(double width) =>
        Math.Clamp(width, LeftColumn.MinWidth, LeftColumn.MaxWidth);

    private void ApplyPreferredLeftColumnWidth(double totalWidth)
    {
        RightColumn.MinWidth = totalWidth > 0 ? Math.Clamp(totalWidth - LeftColumn.MinWidth, 216, MinRightColumnWidth) : MinRightColumnWidth;
        var target = ClampPreferenceBounds(preferredLeftColumnWidth);
        if (totalWidth > 0)
        {
            var maxWidth = MaxAllowedLeftWidth(totalWidth);
            ToggleMemberRail.IsEnabled = maxWidth >= CompactLeftRailThreshold;
            target = maxWidth < CompactLeftRailThreshold ? LeftColumn.MinWidth : Math.Clamp(target, LeftColumn.MinWidth, maxWidth);
        }
        if (!LeftColumn.Width.IsAbsolute || Math.Abs(LeftColumn.Width.Value - target) >= 0.5)
        {
            LeftColumn.Width = new GridLength(target);
        }
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!FillsHost || e.ChangedButton != MouseButton.Left || e.ClickCount != 1
            || FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject) is not null)
        {
            return;
        }

        if (Window.GetWindow(this) is Window { WindowState: WindowState.Normal } window)
        {
            try
            {
                window.DragMove();
                e.Handled = true;
            }
            catch (InvalidOperationException)
            {
                // The mouse button was released before DragMove started.
            }
        }
    }

    private void OnPopupPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseRequested?.Invoke();
    }

    private void OnSearchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Down) return;
        var first = FindFirstFocusableButton(ProviderGroupsList);
        if (first is null) return;
        first.Focus();
        e.Handled = true;
    }

    private Button? EffortButton(int index) =>
        index >= 0 && index < EffortStepsList.Items.Count
        && EffortStepsList.ItemContainerGenerator.ContainerFromIndex(index) is DependencyObject container
            ? FindFirstFocusableButton(container) : null;

    private void OnEffortBarKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right) || EffortStepsList.Tag is not int index) return;
        var next = index < 0 ? (e.Key == Key.Left ? EffortStepsList.Items.Count - 1 : 0)
            : index + (e.Key == Key.Left ? -1 : 1);
        e.Handled = true;
        if (EffortButton(next) is not { } button) return;
        button.Focus();
        button.Command.Execute(button.CommandParameter);
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private static Button? FindFirstFocusableButton(DependencyObject root)
    {
        if (root is Button { IsEnabled: true, Focusable: true, IsVisible: true } self) return self;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button { IsEnabled: true, Focusable: true, IsVisible: true } button) return button;
            if (FindFirstFocusableButton(child) is { } nested) return nested;
        }
        return null;
    }
}

/// <summary>Equal-width segments that wrap as a group when the catalog labels no longer fit.</summary>
public sealed class EffortSegmentPanel : UniformGrid
{
    protected override Size MeasureOverride(Size constraint)
    {
        var widest = 1d;
        foreach (UIElement segment in InternalChildren)
        {
            segment.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            widest = Math.Max(widest, segment.DesiredSize.Width);
        }
        var count = Math.Max(1, InternalChildren.Count);
        var perRow = Math.Clamp(Math.Floor(constraint.Width / widest), 1, count);
        Columns = (int)Math.Ceiling(count / Math.Ceiling(count / perRow));
        return base.MeasureOverride(constraint);
    }
}
