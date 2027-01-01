using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Central motion timing. Every movement (translate / scale / rotate) goes through here so the
/// in-app "减少动态效果" switch and the Windows animation setting turn it off in one place;
/// XAML storyboards are limited to short hover fades. Shell pane widths are animated
/// explicitly so their neighboring chat area moves with them; content motion uses transforms.
/// </summary>
public static class Motion
{
    public static readonly TimeSpan Feedback = TimeSpan.FromMilliseconds(120);
    public static readonly TimeSpan Expand = TimeSpan.FromMilliseconds(220);
    internal static readonly TimeSpan DialogEnter = TimeSpan.FromMilliseconds(250);
    private static readonly IEasingFunction DialogEase = Freeze(new QuadraticEase { EasingMode = EasingMode.EaseOut });
    public static readonly TimeSpan Ambient = TimeSpan.FromMilliseconds(700);
    public static readonly TimeSpan BubbleEnter = TimeSpan.FromMilliseconds(190);
    public static readonly TimeSpan BubbleExit = TimeSpan.FromMilliseconds(150);
    public static readonly TimeSpan BubbleHandBack = TimeSpan.FromMilliseconds(160);

    private static bool userReduced;

    /// <summary>True when either the user or Windows asks for reduced motion.</summary>
    public static bool IsReduced => userReduced || !SystemParameters.ClientAreaAnimation;
    internal static event Action? ReducedMotionChanged;

    static Motion()
    {
        SystemParameters.StaticPropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SystemParameters.ClientAreaAnimation)) ReducedMotionChanged?.Invoke();
        };
    }

    public static void SetUserReduced(bool reduced)
    {
        if (userReduced == reduced)
        {
            return;
        }

        userReduced = reduced;
        ReducedMotionChanged?.Invoke();
    }

    public static IEasingFunction EaseOut { get; } = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });

    public static IEasingFunction Spring { get; } = Freeze(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 });

    /// <summary>Animates to <paramref name="to"/> from the current value, so rapid input never queues transitions.</summary>
    public static void To(IAnimatable target, DependencyProperty property, double to, TimeSpan duration, IEasingFunction? easing = null)
    {
        if (IsReduced || duration == TimeSpan.Zero)
        {
            target.BeginAnimation(property, null);
            if (target is DependencyObject dependencyObject)
            {
                dependencyObject.SetValue(property, to);
            }

            return;
        }

        var animation = new DoubleAnimation(to, new Duration(duration)) { EasingFunction = easing ?? EaseOut };
        animation.Freeze();
        target.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
    }

    internal static void LoopPhase(IAnimatable target, DependencyProperty property, TimeSpan period)
    {
        if (IsReduced) return;
        var animation = new DoubleAnimation(0, 1, period) { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(animation, 36);
        animation.Freeze();
        target.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
    }

    internal static void PanOverflow(TranslateTransform target, double overflow)
    {
        target.BeginAnimation(TranslateTransform.XProperty, null);
        if (overflow <= 0.5 || IsReduced) return;
        var pause = TimeSpan.FromSeconds(1.2);
        var travel = TimeSpan.FromSeconds(Math.Max(0.5, overflow / 32));
        var animation = new DoubleAnimationUsingKeyFrames
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            KeyFrames =
            [
                new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(pause)),
                new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(pause + travel)),
                new DiscreteDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(pause + travel + pause))
            ]
        };
        Timeline.SetDesiredFrameRate(animation, 36);
        animation.Freeze();
        target.BeginAnimation(TranslateTransform.XProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>Loops a short leftward travel for ambient flow indicators such as accelerated effort nodes.</summary>
    internal static void FlowLeft(TranslateTransform target, double distance, TimeSpan period)
    {
        target.BeginAnimation(TranslateTransform.XProperty, null);
        if (distance <= 0 || period <= TimeSpan.Zero || IsReduced)
        {
            target.X = 0;
            return;
        }

        var animation = new DoubleAnimation(0, -distance, period)
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Timeline.SetDesiredFrameRate(animation, 36);
        animation.Freeze();
        target.BeginAnimation(TranslateTransform.XProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    public static void ColorTo(GradientStop stop, Color to, TimeSpan duration)
    {
        if (IsReduced)
        {
            stop.BeginAnimation(GradientStop.ColorProperty, null);
            stop.Color = to;
            return;
        }

        var animation = new ColorAnimation(to, new Duration(duration)) { EasingFunction = EaseOut };
        animation.Freeze();
        stop.BeginAnimation(GradientStop.ColorProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private static readonly DependencyProperty EntranceGenerationProperty = DependencyProperty.RegisterAttached(
        "EntranceGeneration", typeof(int), typeof(Motion), new PropertyMetadata(0));

    private static int NextEntranceGeneration(UIElement element)
    {
        var next = (int)element.GetValue(EntranceGenerationProperty) + 1;
        element.SetValue(EntranceGenerationProperty, next);
        return next;
    }

    /// <summary>Fade and slide in from an offset; used for new messages, opened panels and switched content.</summary>
    public static void Enter(UIElement element, double offsetX = 0, double offsetY = 10, TimeSpan? duration = null, double fromOpacity = 0)
    {
        var span = duration ?? Expand;
        if (IsReduced)
        {
            ResetEntrance(element);
            return;
        }

        var generation = SetupEntrance(element, offsetX, offsetY, fromOpacity);
        StartEntrance(element, generation, span, offsetX, offsetY, fromOpacity);
    }

    private static int SetupEntrance(UIElement element, double offsetX, double offsetY, double fromOpacity)
    {
        var generation = NextEntranceGeneration(element);
        var translate = EnsureTranslate(element);
        // Drop the clocks of a previous run first; otherwise their held end values hide the
        // new start values and the second entrance animates from 1 to 1.
        element.BeginAnimation(UIElement.OpacityProperty, null);
        translate.BeginAnimation(TranslateTransform.XProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        element.Opacity = fromOpacity;
        translate.X = offsetX;
        translate.Y = offsetY;
        return generation;
    }

    private static void StartEntrance(UIElement element, int generation, TimeSpan span,
        double offsetX, double offsetY, double fromOpacity)
    {
        var translate = EnsureTranslate(element);
        var opacityAnimation = new DoubleAnimation(fromOpacity, 1, new Duration(span)) { EasingFunction = EaseOut };
        opacityAnimation.Completed += (_, _) =>
        {
            if ((int)element.GetValue(EntranceGenerationProperty) == generation)
            {
                element.BeginAnimation(UIElement.OpacityProperty, null);
                element.Opacity = 1;
            }
        };
        element.BeginAnimation(UIElement.OpacityProperty, opacityAnimation, HandoffBehavior.SnapshotAndReplace);

        if (offsetX != 0)
        {
            var xAnimation = new DoubleAnimation(offsetX, 0, new Duration(span)) { EasingFunction = EaseOut };
            xAnimation.Completed += (_, _) =>
            {
                if ((int)element.GetValue(EntranceGenerationProperty) == generation)
                {
                    translate.BeginAnimation(TranslateTransform.XProperty, null);
                    translate.X = 0;
                }
            };
            translate.BeginAnimation(TranslateTransform.XProperty, xAnimation, HandoffBehavior.SnapshotAndReplace);
        }

        if (offsetY != 0)
        {
            var yAnimation = new DoubleAnimation(offsetY, 0, new Duration(span)) { EasingFunction = EaseOut };
            yAnimation.Completed += (_, _) =>
            {
                if ((int)element.GetValue(EntranceGenerationProperty) == generation)
                {
                    translate.BeginAnimation(TranslateTransform.YProperty, null);
                    translate.Y = 0;
                }
            };
            translate.BeginAnimation(TranslateTransform.YProperty, yAnimation, HandoffBehavior.SnapshotAndReplace);
        }
    }

    internal static event Action<UIElement>? HandBackEntered;
    internal static event Action<UIElement, TimeSpan>? BubbleMotionStarted;

    /// <summary>Short, layout-neutral settle transition when an activity bubble hands back an ordinary message row.</summary>
    public static void EnterHandBack(UIElement element)
    {
        if (IsReduced)
        {
            ResetEntrance(element);
            return;
        }

        Enter(element, offsetX: 0, offsetY: 6, duration: BubbleHandBack, fromOpacity: 0.25);
        HandBackEntered?.Invoke(element);
        var generation = (int)element.GetValue(EntranceGenerationProperty);
        EventHandler? refresh = null;
        refresh = (_, _) =>
        {
            if (refresh is not null) CompositionTarget.Rendering -= refresh;
            if (IsReduced)
            {
                ResetEntrance(element);
                return;
            }
            if ((int)element.GetValue(EntranceGenerationProperty) != generation) return;
            // Re-anchor the clock on the first rendered frame so a heavy reflow cannot swallow the settle.
            var next = SetupEntrance(element, 0, 6, 0.25);
            StartEntrance(element, next, BubbleHandBack, 0, 6, 0.25);
            BubbleMotionStarted?.Invoke(element, BubbleHandBack);
        };
        CompositionTarget.Rendering += refresh;
    }

    /// <summary>Short, render-only entrance for a newly arrived chat bubble. Layout and scroll extent stay untouched.</summary>
    public static void EnterBubble(UIElement element)
    {
        if (IsReduced)
        {
            ResetEntrance(element);
            return;
        }

        const double offsetY = 10;
        var generation = SetupEntrance(element, 0, offsetY, 0);
        EventHandler? start = null;
        start = (_, _) =>
        {
            if (start is not null) CompositionTarget.Rendering -= start;
            if (IsReduced)
            {
                ResetEntrance(element);
                return;
            }
            if ((int)element.GetValue(EntranceGenerationProperty) != generation) return;
            StartEntrance(element, generation, BubbleEnter, 0, offsetY, 0);
            BubbleMotionStarted?.Invoke(element, BubbleEnter);
        };
        // Start the clock at the first rendered frame instead of during a potentially long
        // layout pass, so the intended short duration is actually visible.
        CompositionTarget.Rendering += start;
    }

    /// <summary>Clears any active or held entrance animation clocks so recycled or unloaded rows snap cleanly to rest.</summary>
    public static void ResetEntrance(UIElement element)
    {
        NextEntranceGeneration(element);
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1;
        if (element.RenderTransform is TransformGroup { Children: [ScaleTransform, RotateTransform, TranslateTransform translate] })
        {
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.X = 0;
            translate.Y = 0;
        }
        else if (element.RenderTransform is TranslateTransform single)
        {
            single.BeginAnimation(TranslateTransform.XProperty, null);
            single.BeginAnimation(TranslateTransform.YProperty, null);
            single.X = 0;
            single.Y = 0;
        }
    }

    /// <summary>Dialog entrance: a slight zoom from 96% with a fade, like a Windows content dialog.</summary>
    public static void Pop(UIElement element)
    {
        var scale = EnsureScale(element);
        element.BeginAnimation(UIElement.OpacityProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        if (IsReduced)
        {
            element.Opacity = 1;
            scale.ScaleX = 1;
            scale.ScaleY = 1;
            return;
        }

        element.Opacity = 0;
        scale.ScaleX = 0.96;
        scale.ScaleY = 0.96;
        To(element, UIElement.OpacityProperty, 1, Expand);
        To(scale, ScaleTransform.ScaleXProperty, 1, Expand, Spring);
        To(scale, ScaleTransform.ScaleYProperty, 1, Expand, Spring);
    }

    /// <summary>Pops a dialog in whenever it becomes visible.</summary>
    public static readonly DependencyProperty PopOnShowProperty = DependencyProperty.RegisterAttached(
        "PopOnShow", typeof(bool), typeof(Motion),
        new PropertyMetadata(false, (element, eventArgs) =>
        {
            var uiElement = (UIElement)element;
            uiElement.IsVisibleChanged -= OnPopVisibleChanged;
            if (eventArgs.NewValue is true)
            {
                uiElement.IsVisibleChanged += OnPopVisibleChanged;
            }
        }));

    public static bool GetPopOnShow(DependencyObject element) => (bool)element.GetValue(PopOnShowProperty);

    public static void SetPopOnShow(DependencyObject element, bool value) => element.SetValue(PopOnShowProperty, value);

    private static void OnPopVisibleChanged(object sender, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.NewValue is not true || sender is not UIElement element) return;
        EnterDialog(element, element);
    }

    /// <summary>DWM animates the native frame. Fade its content without scaling the title bar or border.</summary>
    internal static void EnterWindowBody(UIElement body) => EnterDialog(body, null, startOpacity: 0.4);

    /// <summary>Reusable form layers animate on every opening, including after a cancellation.</summary>
    internal static void AttachDialog(UIElement layer, UIElement card)
    {
        layer.IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is true) EnterDialog(layer, card);
        };
    }

    /// <summary>Each movable popup owns one placement. Reattaching its template on a theme change
    /// must not replay the entrance or displace an already open editor.</summary>
    internal static void AttachPopupCard(UIElement layer, UIElement card)
    {
        layer.IsVisibleChanged += OnShown;
        void OnShown(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (args.NewValue is not true) return;
            layer.IsVisibleChanged -= OnShown;
            // Give immediate feedback behind the card while its two panes finish loading.
            EnterDialog(layer, null);
            EnterDialog(card, card, waitForContent: true);
        }
    }

    private static void EnterDialog(UIElement layer, UIElement? card, double startOpacity = 0, bool waitForContent = false)
    {
        if (IsReduced) return;

        const double startScale = 0.92;
        var scale = card is null ? null : EnsureScale(card);
        var active = true;
        layer.Opacity = startOpacity;
        if (scale is not null) scale.ScaleX = scale.ScaleY = startScale;
        layer.IsVisibleChanged += OnVisibilityChanged;
        ReducedMotionChanged += Finish;
        // Large two-pane cards select and lay out their editor after Loaded. Let that work
        // and the initial focus run before taking the first animation timestamp.
        if (waitForContent)
            layer.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (active) CompositionTarget.Rendering += Start;
            });
        else CompositionTarget.Rendering += Start;

        void Start(object? sender, EventArgs args)
        {
            CompositionTarget.Rendering -= Start;
            if (!active) return;
            var fade = new DoubleAnimation(startOpacity, 1, scale is null ? Feedback : DialogEnter) { EasingFunction = DialogEase };
            fade.Completed += (_, _) => Finish();
            layer.BeginAnimation(UIElement.OpacityProperty, fade);
            if (scale is null) return;
            var zoom = new DoubleAnimation(startScale, 1, DialogEnter) { EasingFunction = DialogEase };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
        }

        void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (args.NewValue is false) Finish();
        }

        void Finish()
        {
            if (!active) return;
            active = false;
            CompositionTarget.Rendering -= Start;
            ReducedMotionChanged -= Finish;
            layer.IsVisibleChanged -= OnVisibilityChanged;
            layer.BeginAnimation(UIElement.OpacityProperty, null);
            layer.Opacity = 1;
            if (scale is null) return;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = scale.ScaleY = 1;
        }
    }

    public static TranslateTransform EnsureTranslate(UIElement element) => EnsureTransforms(element).Translate;

    public static ScaleTransform EnsureScale(UIElement element) => EnsureTransforms(element).Scale;

    public static RotateTransform EnsureRotate(UIElement element) => EnsureTransforms(element).Rotate;

    private static (ScaleTransform Scale, RotateTransform Rotate, TranslateTransform Translate) EnsureTransforms(UIElement element)
    {
        if (element.RenderTransform is TransformGroup { Children: [ScaleTransform scale, RotateTransform rotate, TranslateTransform translate] })
        {
            return (scale, rotate, translate);
        }

        scale = new ScaleTransform();
        rotate = new RotateTransform();
        translate = new TranslateTransform();
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.RenderTransform = new TransformGroup { Children = { scale, rotate, translate } };
        return (scale, rotate, translate);
    }

    #region State-driven transforms

    // Set these from template triggers instead of storyboards so reduced motion applies.

    /// <summary>Horizontal offset the element glides to, e.g. a switch thumb.</summary>
    public static readonly DependencyProperty ShiftXProperty = DependencyProperty.RegisterAttached(
        "ShiftX", typeof(double), typeof(Motion),
        new PropertyMetadata(0d, (element, eventArgs) => To(EnsureTranslate((UIElement)element), TranslateTransform.XProperty, (double)eventArgs.NewValue, Feedback, Spring)));

    public static double GetShiftX(DependencyObject element) => (double)element.GetValue(ShiftXProperty);

    public static void SetShiftX(DependencyObject element, double value) => element.SetValue(ShiftXProperty, value);

    // Only the indicator changes width inside its fixed slot, preserving circular end caps.
    public static readonly DependencyProperty IndicatorWidthProperty = DependencyProperty.RegisterAttached(
        "IndicatorWidth", typeof(double), typeof(Motion),
        new PropertyMetadata(7d, (element, args) =>
        {
            var indicator = (FrameworkElement)element;
            To(indicator, FrameworkElement.WidthProperty, (double)args.NewValue, indicator.IsLoaded ? Feedback : TimeSpan.Zero);
        }));

    public static double GetIndicatorWidth(DependencyObject element) => (double)element.GetValue(IndicatorWidthProperty);
    public static void SetIndicatorWidth(DependencyObject element, double value) => element.SetValue(IndicatorWidthProperty, value);

    /// <summary>Vertical scale the element grows to, e.g. a selection indicator.</summary>
    public static readonly DependencyProperty GrowYProperty = DependencyProperty.RegisterAttached(
        "GrowY", typeof(double), typeof(Motion),
        new PropertyMetadata(1d, (element, eventArgs) => To(EnsureScale((UIElement)element), ScaleTransform.ScaleYProperty, (double)eventArgs.NewValue, Expand, Spring)));

    public static double GetGrowY(DependencyObject element) => (double)element.GetValue(GrowYProperty);

    public static void SetGrowY(DependencyObject element, double value) => element.SetValue(GrowYProperty, value);

    /// <summary>Rotation angle the element turns to, e.g. an expand chevron.</summary>
    public static readonly DependencyProperty TurnProperty = DependencyProperty.RegisterAttached(
        "Turn", typeof(double), typeof(Motion), new PropertyMetadata(0d, OnTurnChanged));

    private static readonly DependencyProperty TurnHookedProperty = DependencyProperty.RegisterAttached(
        "TurnHooked", typeof(bool), typeof(Motion), new PropertyMetadata(false));

    public static double GetTurn(DependencyObject element) => (double)element.GetValue(TurnProperty);

    public static void SetTurn(DependencyObject element, double value) => element.SetValue(TurnProperty, value);

    private static void OnTurnChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        var rotate = EnsureRotate((UIElement)element);
        if (element is FrameworkElement framework)
        {
            if (!(bool)framework.GetValue(TurnHookedProperty))
            {
                framework.SetValue(TurnHookedProperty, true);
                // A recycled/removed card must not keep a stale rotation clock: approval cards fold
                // into an ApprovalRun while their single-card chevron may still be animating.
                framework.Unloaded += (_, _) => ResetTurn(framework);
                framework.DataContextChanged += (_, _) => ResetTurn(framework);
            }

            if (!framework.IsLoaded)
            {
                rotate.BeginAnimation(RotateTransform.AngleProperty, null);
                rotate.Angle = (double)eventArgs.NewValue;
                return;
            }
        }

        To(rotate, RotateTransform.AngleProperty, (double)eventArgs.NewValue, Expand);
    }

    private static void ResetTurn(FrameworkElement element)
    {
        var rotate = EnsureRotate(element);
        rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        rotate.Angle = GetTurn(element);
    }

    #endregion

    #region Press feedback

    /// <summary>Hover lift and press squeeze for clickable elements; attach through a style setter.</summary>
    public static readonly DependencyProperty PressFeedbackProperty = DependencyProperty.RegisterAttached(
        "PressFeedback",
        typeof(bool),
        typeof(Motion),
        new PropertyMetadata(false, OnPressFeedbackChanged));

    public static bool GetPressFeedback(DependencyObject element) => (bool)element.GetValue(PressFeedbackProperty);

    public static void SetPressFeedback(DependencyObject element, bool value) => element.SetValue(PressFeedbackProperty, value);

    private static void OnPressFeedbackChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (element is not UIElement uiElement)
        {
            return;
        }

        uiElement.MouseEnter -= OnFeedbackStateChanged;
        uiElement.MouseLeave -= OnFeedbackStateChanged;
        uiElement.PreviewMouseLeftButtonDown -= OnFeedbackStateChanged;
        uiElement.PreviewMouseLeftButtonUp -= OnFeedbackStateChanged;
        uiElement.LostMouseCapture -= OnFeedbackStateChanged;
        if (eventArgs.NewValue is true)
        {
            uiElement.MouseEnter += OnFeedbackStateChanged;
            uiElement.MouseLeave += OnFeedbackStateChanged;
            uiElement.PreviewMouseLeftButtonDown += OnFeedbackStateChanged;
            uiElement.PreviewMouseLeftButtonUp += OnFeedbackStateChanged;
            uiElement.LostMouseCapture += OnFeedbackStateChanged;
        }
    }

    private static void OnFeedbackStateChanged(object sender, MouseEventArgs eventArgs)
    {
        var element = (UIElement)sender;
        var scale = EnsureScale(element);
        var pressed = element.IsMouseOver && eventArgs.LeftButton == MouseButtonState.Pressed;
        var target = !element.IsEnabled ? 1 : pressed ? 0.96 : element.IsMouseOver ? 1.03 : 1;
        var easing = pressed ? EaseOut : Spring;
        To(scale, ScaleTransform.ScaleXProperty, target, Feedback, easing);
        To(scale, ScaleTransform.ScaleYProperty, target, Feedback, easing);
    }

    #endregion

    #region EnterOnLoad

    /// <summary>
    /// List rows that should not pop into existence (2026-11-10 一期 R9：“列表项的出现，尽量减少凭空出现”): the first time a row is
    /// loaded it fades and slides in, staggered by its index (capped) so a freshly filled list ripples in top to bottom.
    /// Only for small, non-virtualized lists (rail, pills): a virtualized list would replay it while scrolling.
    /// </summary>
    public static readonly DependencyProperty EnterOnLoadProperty = DependencyProperty.RegisterAttached(
        "EnterOnLoad", typeof(bool), typeof(Motion), new PropertyMetadata(false, (element, args) =>
        {
            if (element is not FrameworkElement framework) return;
            framework.Loaded -= OnEnterLoaded;
            if (args.NewValue is true) framework.Loaded += OnEnterLoaded;
        }));

    public static bool GetEnterOnLoad(DependencyObject element) => (bool)element.GetValue(EnterOnLoadProperty);

    public static void SetEnterOnLoad(DependencyObject element, bool value) => element.SetValue(EnterOnLoadProperty, value);

    private static void OnEnterLoaded(object sender, RoutedEventArgs args)
    {
        var element = (FrameworkElement)sender;
        element.Loaded -= OnEnterLoaded; // once per container
        if (IsReduced) return;
        var index = ItemsControl.ItemsControlFromItemContainer(element)?.ItemContainerGenerator.IndexFromContainer(element) ?? 0;
        var delay = TimeSpan.FromMilliseconds(Math.Clamp(index, 0, 8) * 28);
        var translate = EnsureTranslate(element);
        element.Opacity = 0;
        translate.Y = 8;
        var fade = new DoubleAnimation(0, 1, Expand) { BeginTime = delay, EasingFunction = EaseOut };
        var slide = new DoubleAnimation(8, 0, Expand) { BeginTime = delay, EasingFunction = Spring };
        fade.Completed += (_, _) => { element.BeginAnimation(UIElement.OpacityProperty, null); element.Opacity = 1; };
        slide.Completed += (_, _) => { translate.BeginAnimation(TranslateTransform.YProperty, null); translate.Y = 0; };
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        translate.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    #endregion

    #region Reveal

    /// <summary>Fades and slides an element in whenever it becomes visible (expanded details, opened flyouts).</summary>
    public static readonly DependencyProperty RevealOffsetYProperty = DependencyProperty.RegisterAttached(
        "RevealOffsetY",
        typeof(double),
        typeof(Motion),
        new PropertyMetadata(double.NaN, OnRevealChanged));

    public static double GetRevealOffsetY(DependencyObject element) => (double)element.GetValue(RevealOffsetYProperty);

    public static void SetRevealOffsetY(DependencyObject element, double value) => element.SetValue(RevealOffsetYProperty, value);

    public static readonly DependencyProperty RevealOffsetXProperty = DependencyProperty.RegisterAttached(
        "RevealOffsetX",
        typeof(double),
        typeof(Motion),
        new PropertyMetadata(double.NaN, OnRevealChanged));

    public static double GetRevealOffsetX(DependencyObject element) => (double)element.GetValue(RevealOffsetXProperty);

    public static void SetRevealOffsetX(DependencyObject element, double value) => element.SetValue(RevealOffsetXProperty, value);

    private static void OnRevealChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (element is not UIElement uiElement)
        {
            return;
        }

        uiElement.IsVisibleChanged -= OnRevealVisibleChanged;
        uiElement.IsVisibleChanged += OnRevealVisibleChanged;
    }

    private static void OnRevealVisibleChanged(object sender, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.NewValue is not true)
        {
            return;
        }

        var element = (UIElement)sender;
        var x = GetRevealOffsetX(element);
        var y = GetRevealOffsetY(element);
        Enter(element, double.IsNaN(x) ? 0 : x, double.IsNaN(y) ? 0 : y);
    }

    #endregion

    private static T Freeze<T>(T freezable)
        where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
