using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// Unified friend/provider/model/effort selection view hosted in <see cref="ModelPickerPopupHost"/>.
/// Uses the same dynamic palette tokens as the friend detail surface so light, dark, and high-contrast stay aligned.
/// Supports internal left/right pane resizing, stable right-pane scrolling, and a smooth
/// single-selection effort thumb transition.
/// </summary>
public partial class ModelPickerPopupView : UserControl
{
    private static readonly TimeSpan EffortSlideDuration = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan FastSpeedFlowPeriod = TimeSpan.FromMilliseconds(1800);
    private static readonly TimeSpan UltrafastSpeedFlowPeriod = TimeSpan.FromMilliseconds(720);
    private const double DefaultLeftColumnWidth = 240;
    private const double MinRightColumnWidth = 260;
    private const double SpeedFlowSpacing = 22;
    private const double SpeedFlowStreakWidth = 9;
    private const double SpeedFlowStreakHeight = 3;
    private const double TrackThickness = 3;
    private const double TrackTop = 9.5;
    private const double TrackNodeGap = 6.5;
    public const double CompactLeftRailThreshold = 224;

    private static readonly DependencyPropertyKey IsCompactLeftRailPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsCompactLeftRail), typeof(bool), typeof(ModelPickerPopupView), new PropertyMetadata(false));
    public static readonly DependencyProperty IsCompactLeftRailProperty = IsCompactLeftRailPropertyKey.DependencyProperty;

    public static readonly DependencyProperty FillsHostProperty = DependencyProperty.Register(
        nameof(FillsHost), typeof(bool), typeof(ModelPickerPopupView),
        new PropertyMetadata(false, (target, _) => ((ModelPickerPopupView)target).ApplyHostMode()));

    private INotifyPropertyChanged? observedContext;
    private INotifyCollectionChanged? observedEffortSteps;
    private readonly List<INotifyPropertyChanged> observedStepItems = [];
    private double preferredLeftColumnWidth = DefaultLeftColumnWidth;
    private double preDragLeftColumnWidth = DefaultLeftColumnWidth;
    private double dragStartVisibleWidth;
    private double dragTargetVisibleWidth;
    private bool splitterDragActive;
    private double keyStartVisibleWidth;
    private bool hasKeyStartWidth;
    private bool thumbSyncScheduled;
    private bool thumbSyncAnimate;
    private bool hasThumbPosition;
    private int lastActiveEffortIndex = -1;
    private object? lastEffortMember;
    private string lastEffortStepSignature = string.Empty;
    private bool speedFlowUpdateScheduled;
    private string speedFlowKey = string.Empty;
    private string trackKey = string.Empty;

    public ModelPickerPopupView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width > 0) ApplyPreferredLeftColumnWidth(AvailableSplitWidth(e.NewSize.Width));
        };
        Loaded += (_, _) =>
        {
            ApplyHostMode();
            ApplyPreferredLeftColumnWidth(AvailableSplitWidth(ActualWidth));
            UpdateEffortThumbPosition(animate: false);
            Motion.ReducedMotionChanged += OnMotionChanged;
            ScheduleSpeedFlowUpdate();
        };
        Unloaded += (_, _) =>
        {
            DetachObservers();
            Motion.ReducedMotionChanged -= OnMotionChanged;
            StopSpeedFlow();
        };
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false) StopSpeedFlow();
            else ScheduleSpeedFlowUpdate();
        };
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

    public double EffortThumbX => EffortThumbTranslate.X;

    public bool IsEffortThumbVisible => EffortActiveThumb.Visibility == Visibility.Visible;

    public bool IsSpeedFlowActive { get; private set; }

    public TimeSpan SpeedFlowPeriod { get; private set; }

    public double SpeedFlowOffset => SpeedFlowTranslate.X;

    public int SpeedFlowNodeCount => SpeedFlowNodes.Children.Count;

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
            ? Math.Min(500, Math.Max(240, Math.Min(hostHeight - 32, Math.Max(360, hostHeight - 96))))
            : 500;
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
        if (double.IsNaN(CardRoot.Height) || CardRoot.Height <= 0) CardRoot.Height = 500;
        CardRoot.MaxHeight = double.PositiveInfinity;
        CardRoot.HorizontalAlignment = HorizontalAlignment.Left;
        CardRoot.VerticalAlignment = VerticalAlignment.Top;
        CardRoot.Effect = TryFindResource("Effect.Floating") as Effect;
        LeftPaneBorder.CornerRadius = new CornerRadius(0, 0, 0, 15);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        DetachObservers();
        StopSpeedFlow();
        hasThumbPosition = false;
        lastActiveEffortIndex = -1;
        lastEffortMember = null;
        lastEffortStepSignature = string.Empty;

        if (args.NewValue is INotifyPropertyChanged notifier)
        {
            observedContext = notifier;
            observedContext.PropertyChanged += OnViewModelPropertyChanged;
        }

        ObserveEffortSteps(GetEffortStepsCollection(args.NewValue));
        CatalogScroll.ScrollToTop();
        ScheduleEffortThumbSync(animate: false);
        ScheduleSpeedFlowUpdate();
    }

    private void DetachObservers()
    {
        if (observedContext is not null)
        {
            observedContext.PropertyChanged -= OnViewModelPropertyChanged;
            observedContext = null;
        }
        ObserveEffortSteps(null);
    }

    private void ObserveEffortSteps(IEnumerable? steps)
    {
        if (observedEffortSteps is not null)
        {
            observedEffortSteps.CollectionChanged -= OnEffortStepsCollectionChanged;
            observedEffortSteps = null;
        }
        foreach (var item in observedStepItems)
        {
            item.PropertyChanged -= OnEffortStepItemPropertyChanged;
        }
        observedStepItems.Clear();

        if (steps is INotifyCollectionChanged collection)
        {
            observedEffortSteps = collection;
            observedEffortSteps.CollectionChanged += OnEffortStepsCollectionChanged;
        }

        if (steps is not null)
        {
            foreach (var entry in steps)
            {
                if (entry is INotifyPropertyChanged itemNotifier)
                {
                    itemNotifier.PropertyChanged += OnEffortStepItemPropertyChanged;
                    observedStepItems.Add(itemNotifier);
                }
            }
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case "SelectedMember":
                CatalogScroll.ScrollToTop();
                ScheduleEffortThumbSync(animate: false);
                break;
            case "EffortSteps":
                ObserveEffortSteps(GetEffortStepsCollection(DataContext));
                ScheduleEffortThumbSync(animate: false);
                break;
            case "SelectedEffortIndex":
            case "EffortText":
            case "CanPickEffort":
            case null:
            case "":
                ScheduleEffortThumbSync(animate: true);
                break;
            case "HasEfforts":
                ScheduleEffortThumbSync(animate: true);
                ScheduleSpeedFlowUpdate();
                break;
            case "SpeedIcon":
            case "HasServiceTiers":
                ScheduleSpeedFlowUpdate();
                break;
            case "IsAccelerated":
                ScheduleEffortThumbSync(animate: false);
                ScheduleSpeedFlowUpdate();
                break;
        }
    }

    private void OnEffortStepsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        ObserveEffortSteps(sender as IEnumerable);
        ScheduleEffortThumbSync(animate: true);
    }

    private void OnEffortStepItemPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is "IsCurrent" or "IsSelected" or "IsEnabled" or null or "")
        {
            ScheduleEffortThumbSync(animate: true);
        }
    }

    private void ScheduleEffortThumbSync(bool animate)
    {
        thumbSyncAnimate |= animate;
        if (thumbSyncScheduled) return;
        thumbSyncScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            var shouldAnimate = thumbSyncAnimate;
            thumbSyncScheduled = false;
            thumbSyncAnimate = false;
            UpdateEffortThumbPosition(shouldAnimate);
            ScheduleSpeedFlowUpdate();
        });
    }

    private void OnMotionChanged()
    {
        if (Motion.IsReduced) StopSpeedFlow();
        else ScheduleSpeedFlowUpdate();
    }

    private void ScheduleSpeedFlowUpdate()
    {
        if (speedFlowUpdateScheduled) return;
        speedFlowUpdateScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            speedFlowUpdateScheduled = false;
            UpdateSpeedFlow();
        });
    }

    private void UpdateSpeedFlow()
    {
        var icon = GetPropertyValue(DataContext, "SpeedIcon") as string;
        var period = icon switch
        {
            "LightningFast" => FastSpeedFlowPeriod,
            "LightningUltrafast" => UltrafastSpeedFlowPeriod,
            _ => TimeSpan.Zero
        };
        var hasTiers = GetPropertyValue(DataContext, "HasServiceTiers") is true;
        var hasEfforts = GetPropertyValue(DataContext, "HasEfforts") is true;
        var active = IsLoaded && IsVisible && !Motion.IsReduced && hasTiers && hasEfforts
            && period > TimeSpan.Zero && CollectEffortStepSnapshots(DataContext).Count >= 2
            && EffortBarHost.IsVisible && EffortBarHost.ActualWidth > 0;
        if (!active)
        {
            StopSpeedFlow();
            return;
        }

        var stepCount = CollectEffortStepSnapshots(DataContext).Count;
        var inset = stepCount > 0 ? EffortBarHost.ActualWidth / stepCount / 2.0 : 0;
        var layerWidth = Math.Max(0, EffortBarHost.ActualWidth - inset * 2);
        var key = $"{layerWidth:0.##}|{period.TotalMilliseconds:0}|{inset:0.##}";
        if (IsSpeedFlowActive && string.Equals(key, speedFlowKey, StringComparison.Ordinal)) return;
        if (layerWidth <= 0) { StopSpeedFlow(); return; }

        SpeedFlowLayer.Margin = new Thickness(inset, 0, inset, 0);
        SpeedFlowNodes.Children.Clear();
        for (var x = 0.0; x <= layerWidth + SpeedFlowSpacing; x += SpeedFlowSpacing)
        {
            // 背景拖影：只在节点和连线之下流动（Panel.ZIndex 低于节点层），加速时它才是“往后退”的那一层。
            var streak = new Border
            {
                Width = SpeedFlowStreakWidth,
                Height = SpeedFlowStreakHeight,
                CornerRadius = new CornerRadius(SpeedFlowStreakHeight / 2),
                Opacity = 0.38,
                IsHitTestVisible = false
            };
            streak.SetResourceReference(Border.BackgroundProperty, "Brush.AccentStrong");
            Canvas.SetLeft(streak, x - SpeedFlowStreakWidth / 2);
            Canvas.SetTop(streak, 11.0 - SpeedFlowStreakHeight / 2);
            SpeedFlowNodes.Children.Add(streak);
        }
        SpeedFlowLayer.Visibility = Visibility.Visible;
        speedFlowKey = key;
        SpeedFlowPeriod = period;
        IsSpeedFlowActive = true;
        Motion.FlowLeft(SpeedFlowTranslate, SpeedFlowSpacing, period);
    }

    private void StopSpeedFlow()
    {
        SpeedFlowTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        SpeedFlowTranslate.X = 0;
        SpeedFlowNodes.Children.Clear();
        SpeedFlowLayer.Visibility = Visibility.Collapsed;
        speedFlowKey = string.Empty;
        SpeedFlowPeriod = TimeSpan.Zero;
        IsSpeedFlowActive = false;
    }

    private void UpdateEffortThumbPosition(bool animate)
    {
        var steps = CollectEffortStepSnapshots(DataContext);
        var count = steps.Count;
        var trackWidth = EffortBarHost.ActualWidth;
        if (count <= 0 || trackWidth <= 0)
        {
            EffortActiveThumb.Visibility = Visibility.Collapsed;
            EffortTrackLayer.Children.Clear();
            trackKey = string.Empty;
            hasThumbPosition = false;
            lastActiveEffortIndex = -1;
            lastEffortStepSignature = string.Empty;
            return;
        }

        var stepWidth = trackWidth / count;
        RebuildEffortTrack(steps, stepWidth);
        // 加速时连线整体退到背景；未选中节点由样式里的 MultiDataTrigger 同步退后。
        EffortTrackLayer.Opacity = GetPropertyValue(DataContext, "IsAccelerated") is true ? 0.45 : 1.0;

        var activeIndex = ResolveActiveEffortIndex(DataContext, steps);
        if (activeIndex < 0 || activeIndex >= count)
        {
            EffortActiveThumb.Visibility = Visibility.Collapsed;
            hasThumbPosition = false;
            lastActiveEffortIndex = -1;
            return;
        }

        var member = GetPropertyValue(DataContext, "SelectedMember");
        var stepSignature = string.Join('|', steps.Select(s => s.Value));
        var sameContext = ReferenceEquals(member, lastEffortMember)
            && string.Equals(stepSignature, lastEffortStepSignature, StringComparison.Ordinal);

        var targetX = (activeIndex + 0.5) * stepWidth - EffortActiveThumb.Width / 2.0;
        var shouldAnimate = animate
            && hasThumbPosition
            && sameContext
            && activeIndex != lastActiveEffortIndex
            && EffortActiveThumb.Visibility == Visibility.Visible
            && !Motion.IsReduced;

        EffortActiveThumb.Visibility = Visibility.Visible;
        EffortActiveThumb.Opacity = ResolveCanPickEffort(DataContext) ? 1.0 : 0.55;
        ApplyTierBrush(EffortThumbCore, Shape.FillProperty, steps[activeIndex].Value);
        ApplyTierBrush(EffortHeaderTitleText, TextBlock.ForegroundProperty, steps[activeIndex].Value);

        if (shouldAnimate)
        {
            Motion.To(EffortThumbTranslate, TranslateTransform.XProperty, targetX, EffortSlideDuration, Motion.EaseOut);
        }
        else
        {
            EffortThumbTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            EffortThumbTranslate.X = targetX;
        }

        hasThumbPosition = true;
        lastActiveEffortIndex = activeIndex;
        lastEffortMember = member;
        lastEffortStepSignature = stepSignature;
    }

    /// <summary>
    /// Draws the connecting line as segments between neighbouring nodes, leaving a gap on both sides of every node,
    /// so the line can never cover a node (2026-12-18). Segments between two strength tiers use the accent colour,
    /// the rest stay on the neutral track colour.
    /// </summary>
    private void RebuildEffortTrack(IReadOnlyList<(string Value, bool IsCurrent)> steps, double stepWidth)
    {
        var key = $"{stepWidth:0.##}|{string.Join('|', steps.Select(step => step.Value))}";
        if (string.Equals(key, trackKey, StringComparison.Ordinal)) return;
        trackKey = key;
        EffortTrackLayer.Children.Clear();
        if (steps.Count < 2 || stepWidth <= 0) return;

        for (var index = 0; index < steps.Count - 1; index++)
        {
            var start = (index + 0.5) * stepWidth + TrackNodeGap;
            var end = (index + 1.5) * stepWidth - TrackNodeGap;
            if (end - start < 1) continue;
            var strength = ModelPickerPopupViewModel.TryEffortStrengthRank(steps[index].Value, out _)
                && ModelPickerPopupViewModel.TryEffortStrengthRank(steps[index + 1].Value, out _);
            var segment = new Border
            {
                Width = end - start,
                Height = TrackThickness,
                CornerRadius = new CornerRadius(TrackThickness / 2),
                Opacity = strength ? 0.45 : 1.0,
                IsHitTestVisible = false
            };
            segment.SetResourceReference(Border.BackgroundProperty, strength ? "Brush.AccentStrong" : "Brush.Ring.Track");
            Canvas.SetLeft(segment, start);
            Canvas.SetTop(segment, TrackTop);
            EffortTrackLayer.Children.Add(segment);
        }
    }

    /// <summary>Points a shape / text at the tier colour of a strength level; none and neutral keep their style triggers.</summary>
    private void ApplyTierBrush(FrameworkElement target, DependencyProperty property, string? value)
    {
        var key = ModelPickerPopupViewModel.EffortTierBrushKey(value);
        if (key is null)
        {
            target.ClearValue(property);
            return;
        }
        target.SetResourceReference(property, key);
    }

    private void OnEffortBarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateEffortThumbPosition(animate: false);
        ScheduleSpeedFlowUpdate();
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
        var target = ClampPreferenceBounds(preferredLeftColumnWidth);
        if (totalWidth > 0)
        {
            target = Math.Clamp(target, LeftColumn.MinWidth, MaxAllowedLeftWidth(totalWidth));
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

    private void OnEffortBarKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Left && e.Key != Key.Right) return;
        var delta = e.Key == Key.Left ? -1 : 1;
        if (DataContext is ModelPickerPopupViewModel model)
        {
            model.StepEffort(delta);
            e.Handled = true;
            FocusActiveEffortStepIfWithin();
            return;
        }

        if (DataContext?.GetType().GetMethod("StepEffort", BindingFlags.Instance | BindingFlags.Public, [typeof(int)]) is { } stepMethod)
        {
            stepMethod.Invoke(DataContext, [delta]);
            e.Handled = true;
            FocusActiveEffortStepIfWithin();
        }
    }

    private void FocusActiveEffortStepIfWithin()
    {
        if (!EffortBarHost.IsKeyboardFocusWithin) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            var steps = CollectEffortStepSnapshots(DataContext);
            var activeIndex = ResolveActiveEffortIndex(DataContext, steps);
            if (activeIndex < 0 || activeIndex >= EffortStepsList.Items.Count) return;
            if (EffortStepsList.ItemContainerGenerator.ContainerFromIndex(activeIndex) is DependencyObject container
                && FindFirstFocusableButton(container) is { } button)
            {
                button.Focus();
            }
        });
    }

    private static IEnumerable? GetEffortStepsCollection(object? dataContext) =>
        dataContext is ModelPickerPopupViewModel model
            ? model.EffortSteps
            : GetPropertyValue(dataContext, "EffortSteps") as IEnumerable;

    private static List<(string Value, bool IsCurrent)> CollectEffortStepSnapshots(object? dataContext)
    {
        var result = new List<(string Value, bool IsCurrent)>();
        if (dataContext is ModelPickerPopupViewModel model)
        {
            foreach (var step in model.EffortSteps)
            {
                result.Add((step.Value, step.IsCurrent));
            }
            return result;
        }

        if (GetEffortStepsCollection(dataContext) is { } steps)
        {
            foreach (var item in steps)
            {
                var value = GetPropertyValue(item, "Value") as string ?? string.Empty;
                var isCurrent = GetPropertyValue(item, "IsCurrent") is true
                    || GetPropertyValue(item, "IsSelected") is true;
                result.Add((value, isCurrent));
            }
        }
        return result;
    }

    private static int ResolveActiveEffortIndex(object? dataContext, IReadOnlyList<(string Value, bool IsCurrent)> steps)
    {
        if (GetPropertyValue(dataContext, "SelectedEffortIndex") is int explicitIndex)
        {
            return explicitIndex;
        }
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i].IsCurrent) return i;
        }
        return -1;
    }

    private static bool ResolveCanPickEffort(object? dataContext) =>
        dataContext is ModelPickerPopupViewModel model
            ? model.CanPickEffort
            : GetPropertyValue(dataContext, "CanPickEffort") is true;

    private static object? GetPropertyValue(object? target, string propertyName) =>
        target?.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public)?.GetValue(target);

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
