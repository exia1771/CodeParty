using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

public partial class ModelEffortTrack : UserControl
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State), typeof(ModelPickerRowState), typeof(ModelEffortTrack),
        new PropertyMetadata(null, (d, e) => ((ModelEffortTrack)d).Update((ModelPickerRowState?)e.OldValue)));

    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(EffortTone?), typeof(ModelEffortTrack));
    public ModelPickerRowState? State
    {
        get => (ModelPickerRowState?)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }
    public EffortTone? Tone
    {
        get => (EffortTone?)GetValue(ToneProperty);
        private set => SetValue(ToneProperty, value);
    }
    public EffortNoteVisual Note { get; } = new();
    private IModelEffortEditor? Editor => DataContext as IModelEffortEditor;

    /// <summary>Give the waveform more headroom when the track is displayed in a full-width card.</summary>
    public double RailHeight
    {
        get => Surface.RowDefinitions[0].Height.Value;
        set
        {
            Surface.RowDefinitions[0].Height = new GridLength(value);
            Canvas.SetTop(Handle, (value - Handle.Height) / 2);
        }
    }

    private DispatcherTimer? softwareClock;
    private bool rendering;
    private TimeSpan previousRender;
    private Window? window;
    private bool inactive;
    private bool pressing;
    private IInputElement? previousCapture;
    private bool tapThumb;
    private double downX;
    private double offset;
    private int preview = -1;
    private double destination = -1;
    private double startX;
    private double startSpeed;
    private double progress = 1;
    private static double NowMs => Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency);
    private double moveStarted;
    private bool changingScale;
    private double lastFrame;
    private double pulseStart = double.NegativeInfinity;
    private bool Animations => IsLoaded && IsVisible && !inactive && !Motion.IsReduced && !SystemParameters.HighContrast;
    internal bool IsAnimating => rendering || softwareClock?.IsEnabled == true;
    internal bool IsSpeedFlowActive => IsAnimating && Wave.Period > 0;
    internal TimeSpan SpeedFlowPeriod => TimeSpan.FromMilliseconds(Wave.Period);
    internal double SpeedFlowOffset => Wave.Phase;

    public ModelEffortTrack()
    {
        InitializeComponent();
        EffortStepsList.LayoutChanged += () =>
        {
            Wave.Centers = EffortStepsList.Centers;
            PositionHandle();
        };
        IsVisibleChanged += (_, _) => UpdateClock();
        Loaded += (_, _) =>
        {
            window = Window.GetWindow(this);
            if (window is not null)
            {
                window.Activated += Activated;
                window.Deactivated += Deactivated;
            }
            inactive = false;
            AppLocalization.Current.LanguageChanged += LanguageChanged;
            Motion.ReducedMotionChanged += UpdateClock;
            UpdateClock();
        };
        Unloaded += (_, _) =>
        {
            CancelDrag();
            if (window is not null)
            {
                window.Activated -= Activated;
                window.Deactivated -= Deactivated;
                window = null;
            }
            AppLocalization.Current.LanguageChanged -= LanguageChanged;
            Motion.ReducedMotionChanged -= UpdateClock;
            inactive = true;
            UpdateClock();
        };
    }

    private void LanguageChanged(object? sender, EventArgs args)
    {
        foreach (Button mark in EffortStepsList.Children)
            mark.Content = ModelPickerRowState.Label((string)mark.Tag);
        Preview(preview);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ForegroundProperty && IsLoaded && State is not null)
        {
            Preview(preview);
            UpdateClock();
        }
    }

    private void Activated(object? sender, EventArgs args) { inactive = false; UpdateClock(); }
    private void Deactivated(object? sender, EventArgs args) { inactive = true; CancelDrag(); UpdateClock(); }

    private void Update(ModelPickerRowState? old)
    {
        var state = State;
        if (state is null)
        {
            CancelDrag();
            EffortStepsList.Children.Clear();
            destination = -1;
            Tone = null;
            UpdateClock();
            return;
        }

        var sameScale = state.SameScale(old);
        if (sameScale && old!.CanPick == state.CanPick && old.SelectedIndex == state.SelectedIndex
            && old.SpeedAvailable == state.SpeedAvailable && old.Speed == state.Speed) return;
        if (pressing && (!sameScale || !state.CanPick || old?.SelectedIndex != state.SelectedIndex))
        {
            // The new catalog can contain more labels than the old panel. Rebuild before previewing.
            pressing = false;
            ReleaseRail();
        }
        if (!sameScale)
        {
            EffortStepsList.Children.Clear();
            foreach (var option in state.Efforts)
            {
                var mark = new Button
                {
                    Content = ModelPickerRowState.Label(option.Value), Tag = option.Value, ToolTip = option.DisplayName,
                    Style = (Style)FindResource("TrackButton"), MinHeight = 21,
                    Padding = new Thickness(2, 0, 2, 0), DataContext = option
                };
                mark.SetResourceReference(FontSizeProperty, "Size.MenuCompact");
                mark.Click += SelectMark;
                EffortStepsList.Children.Add(mark);
            }
        }
        if (!sameScale && ModelSpeedButton.IsMouseCaptured) ModelSpeedButton.ReleaseMouseCapture();
        // The dot is centered on its tick. The 22 DIP speed target extends 34 DIP to its right.
        foreach (Button button in EffortStepsList.Children) button.MinWidth = state.HasSpeed ? 36 : 28;
        EffortStepsList.IsEnabled = state.CanPick;
        NoEffort.Visibility = state.HasEfforts ? Visibility.Collapsed : Visibility.Visible;
        ModelSpeedButton.Visibility = state.HasSpeed ? Visibility.Visible : Visibility.Collapsed;
        ModelSpeedButton.IsEnabled = state.CanPick && state.SpeedAvailable;
        EffortThumb.IsEnabled = state.CanPick;
        Rail.Cursor = state.HasEfforts && state.CanPick ? Cursors.Hand : Cursors.Arrow;
        if (!pressing)
        {
            if (!sameScale || destination != state.SelectedIndex)
                SetDestination(state.SelectedIndex, old is not null && state.SameTarget(old), !sameScale);
            if (sameScale && old?.SelectedIndex != state.SelectedIndex) pulseStart = NowMs;
            Preview(state.SelectedIndex);
        }
        UpdateClock();
    }

    private void Preview(int index)
    {
        if (State is not { } state) return;
        var changed = preview >= 0 && preview != index;
        preview = index;
        Tone = index < 0 ? null : EffortTone.At(index, state.Efforts.Count);
        var highContrast = SystemParameters.HighContrast;
        var color = highContrast ? SystemColors.HighlightBrush : EffortWave.ColorAt(index, state.Efforts.Count);
        Note.SetColors(color, Foreground);
        for (var j = 0; j < state.Efforts.Count; j++)
        {
            var button = (Button)EffortStepsList.Children[j];
            var current = j == index;
            button.FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal;
            if (current && !highContrast)
            {
                button.Background = EffortWave.TintAt(j, state.Efforts.Count);
                button.Foreground = Note.Ink;
            }
            else
            {
                if (current) button.SetResourceReference(BackgroundProperty, "Brush.Surface.SelectedRow");
                else button.Background = Brushes.Transparent;
                button.SetResourceReference(ForegroundProperty, current ? "Brush.AccentStrong" : "Brush.TextMuted");
            }
            AutomationProperties.SetName(button, Loc.F("Chat.0412", state.Efforts[j].DisplayName)
                + (current ? Loc.T("Chat.0413") : string.Empty));
        }
        var named = index >= 0;
        Handle.Visibility = named || state.HasSpeed ? Visibility.Visible : Visibility.Collapsed;
        EffortThumb.Visibility = named ? Visibility.Visible : Visibility.Collapsed;
        var active = state.SpeedIcon is "LightningFast" or "LightningUltrafast";
        var paper = (Brush)FindResource("Brush.Surface.Card");
        Note.SetTempo(Animations ? Tone?.Bpm ?? 0 : 0);
        if (changed) Note.Pulse();
        Dot.Fill = active ? SystemColors.HighlightTextBrush : color;
        Dot.Stroke = active ? color : paper;
        if (state.HasSpeed)
            PaintSpeed(active ? color : (Brush)FindResource("Brush.Surface.Sunken"));
        SpeedBolt.Foreground = active ? SystemColors.HighlightTextBrush : (Brush)FindResource("Brush.TextMuted");
        // The profile's entire speed pill toggles the mode. Keep just one tab stop for that action.
        var speedPill = state.HasSpeed && state.SpeedAvailable && Editor is not ModelPickerMemberItem;
        EffortThumb.IsTabStop = !speedPill;
        EffortThumb.ToolTip = speedPill ? state.Speed?.Description : null;
        AutomationProperties.SetName(EffortThumb, speedPill ? state.SpeedButtonName
            : named ? state.Efforts[index].DisplayName : Loc.T("Chat.ModelPicker.Choose"));
        PositionHandle();
    }

    private void PaintSpeed(Brush next)
    {
        if (Animations && SpeedBackground.IsVisible
            && SpeedBackground.Background is SolidColorBrush current && next is SolidColorBrush target
            && current.Color != target.Color)
        {
            // Retarget from the painted color on rapid clicks. Never animate a shared theme brush.
            var brush = new SolidColorBrush(target.Color);
            brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(current.Color, target.Color, Motion.Expand)
                { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop });
            SpeedBackground.Background = brush;
        }
        else SpeedBackground.Background = next;
    }

    private void OnSurfaceSizeChanged(object sender, SizeChangedEventArgs args) => PositionHandle();

    private void SetDestination(int index, bool animate, bool scaleChanged = false)
    {
        // Keep the painted coordinate, since the same index can land at a
        // different point once the next model's labels have been arranged.
        startX = Wave.CurrentX;
        startSpeed = SpeedBackground.Opacity;
        progress = animate && Animations && destination >= 0 && index >= 0 && startX > 0 ? 0 : 1;
        moveStarted = NowMs;
        changingScale = scaleChanged;
        destination = index;
    }

    private void PositionHandle()
    {
        var eased = Motion.EaseOut.Ease(progress);
        var x = destination < 0 ? 0 : double.Lerp(startX, Wave.X(destination), eased);
        Wave.CurrentX = x;
        Canvas.SetLeft(Handle, Math.Max(0, (destination < 0 ? Rail.ActualWidth - 12 : x) - 12));
        EffortStepsList.Opacity = changingScale ? .5 + .5 * eased : 1;
        var speed = double.Lerp(startSpeed, State?.HasSpeed == true ? 1 : 0, eased);
        ModelSpeedButton.Opacity = SpeedBackground.Opacity = speed;
        SpeedBackground.Width = (destination < 0 ? 0 : EffortThumb.Width) + speed * ModelSpeedButton.Width;
        Wave.InvalidateVisual();
    }

    private void UpdateClock()
    {
        if (!Animations
            && SpeedBackground.Background is SolidColorBrush { IsFrozen: false, HasAnimatedProperties: true } transition)
            transition.BeginAnimation(SolidColorBrush.ColorProperty, null);
        Note.SetTempo(Animations ? Tone?.Bpm ?? 0 : 0);
        var period = Animations ? State?.SpeedIcon switch
        {
            "LightningFast" => 1800,
            "LightningUltrafast" => 720,
            _ => 0
        } : 0;
        Wave.Period = period;
        if (period == 0) Wave.Phase = 0;
        if (Animations && State is not null && (period > 0 || Wave.Hover >= 0 || progress < 1
            || NowMs - pulseStart < 430))
        {
            if (!IsAnimating)
            {
                lastFrame = NowMs;
                if (RenderCapability.Tier == 0 || RenderOptions.ProcessRenderMode == System.Windows.Interop.RenderMode.SoftwareOnly)
                {
                    softwareClock ??= new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, Tick, Dispatcher);
                    softwareClock.Start();
                }
                else
                {
                    previousRender = TimeSpan.MinValue;
                    rendering = true;
                    CompositionTarget.Rendering += Tick;
                }
            }
        }
        else
        {
            if (rendering)
            {
                CompositionTarget.Rendering -= Tick;
                rendering = false;
            }
            softwareClock?.Stop();
            progress = 1;
            Wave.Pulse = 0;
            Wave.Lift = 0;
        }
        PositionHandle();
    }

    private void Tick(object? sender, EventArgs args)
    {
        if (args is RenderingEventArgs frame)
        {
            if (!rendering || frame.RenderingTime == previousRender) return;
            previousRender = frame.RenderingTime;
        }
        var now = NowMs;
        var elapsed = now - lastFrame;
        lastFrame = now;
        if (Wave.Period > 0) Wave.Phase += elapsed / Wave.Period;
        var moving = progress < 1;
        if (moving) progress = Math.Min(1, (now - moveStarted) / Motion.Expand.TotalMilliseconds);
        Wave.Pulse = Math.Max(0, 1 - (now - pulseStart) / 420d);
        if (Wave.Hover >= 0)
            Wave.Lift = .5 + .5 * Math.Cos(Math.Tau * (now % 60000) * (Tone?.Bpm ?? 100) / 60000);
        if (progress == 1 && Wave.Pulse <= 0 && Wave.Hover < 0 && Wave.Period == 0) UpdateClock();
        else if (moving) PositionHandle();
        else Wave.InvalidateVisual();
    }

    private void SelectMark(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string value }) Editor?.SelectEffort(value);
    }
    private void OnSpeed(object sender, RoutedEventArgs args)
    {
        Editor?.CycleSpeed();
    }
    private void ShowLevels(object sender, RoutedEventArgs args)
    {
        if (Editor is ModelPickerMemberItem item) ParentPicker()?.ShowLevels(item, EffortThumb);
        else if (State is { HasSpeed: true, SpeedAvailable: true }) Editor?.CycleSpeed();
        else if (preview >= 0) EffortStepsList.Children[preview].Focus();
    }
    private ModelPickerPopupView? ParentPicker()
    {
        for (DependencyObject? p = this; p is not null; p = VisualTreeHelper.GetParent(p))
            if (p is ModelPickerPopupView picker) return picker;
        return null;
    }

    private void OnTrackKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && pressing) { CancelDrag(); e.Handled = true; return; }
        if (Editor is not { } editor || State is not { CanPick: true, HasEfforts: true } state) return;
        var count = state.Efforts.Count;
        var next = e.Key switch
        {
            Key.Home => 0, Key.End => count - 1,
            Key.Down when editor is not ModelPickerMemberItem => Math.Max(0, preview - 1),
            Key.Up when editor is not ModelPickerMemberItem => Math.Min(count - 1, preview + 1),
            Key.Left => preview < 0 ? count - 1 : Math.Max(0, preview - 1),
            Key.Right => Math.Min(count - 1, preview + 1),
            _ => -1
        };
        if (next < 0) return;
        e.Handled = true;
        if (next == preview) return;
        ((Button)EffortStepsList.Children[next]).Focus();
        editor.SelectEffort(state.Efforts[next].Value);
    }

    private void BeginDrag(object sender, MouseButtonEventArgs e)
    {
        if (State is not { CanPick: true, HasEfforts: true }) return;
        var onSpeed = ModelPickerPopupHost.IsWithin(ModelSpeedButton, e.OriginalSource as DependencyObject);
        if (onSpeed && (!ModelSpeedButton.IsEnabled || Editor is ModelPickerMemberItem)) return;
        tapThumb = onSpeed || ModelPickerPopupHost.IsWithin(EffortThumb, e.OriginalSource as DependencyObject);
        downX = e.GetPosition(Rail).X;
        offset = tapThumb ? downX - Wave.CurrentX : 0;
        var prior = Mouse.Captured;
        if (!Rail.CaptureMouse()) return;
        previousCapture = prior is DependencyObject root && ModelPickerPopupHost.IsWithin(root, Rail) ? prior : null;
        pressing = true;
        e.Handled = true;
        if (!tapThumb) MoveTo(downX);
    }

    private void MovePointer(object sender, MouseEventArgs e)
    {
        if (State is not { CanPick: true, HasEfforts: true }) return;
        var x = e.GetPosition(Rail).X;
        if (pressing)
        {
            if (tapThumb && Math.Abs(x - downX) < SystemParameters.MinimumHorizontalDragDistance) return;
            tapThumb = false;
            MoveTo(x);
        }
        Wave.Hover = x;
        UpdateClock();
    }

    private void MoveTo(double x)
    {
        var target = Wave.ValueAt(x - offset);
        var index = (int)Math.Round(target);
        progress = 1;
        destination = target;
        if (index != preview) Preview(index);
        PositionHandle();
    }

    private void LeaveRail(object sender, MouseEventArgs e) { Wave.Hover = -1; UpdateClock(); }

    private void EndDrag(object sender, MouseButtonEventArgs e)
    {
        if (!pressing || Editor is not { } editor || State is not { } state) return;
        e.Handled = true;
        if (!tapThumb) MoveTo(e.GetPosition(Rail).X);
        var index = preview;
        pressing = false;
        ReleaseRail();
        if (tapThumb) ShowLevels(sender, e);
        else
        {
            if (state.SelectedIndex != index) editor.SelectEffort(state.Efforts[index].Value);
            if (destination != State?.SelectedIndex)
                SetDestination(State?.SelectedIndex ?? -1, animate: true);
            Preview((int)destination);
            pulseStart = NowMs;
            UpdateClock();
        }
    }

    private void ReleaseRail()
    {
        // A StaysOpen=false Popup owns subtree capture. Releasing to null can dismiss
        // it on Escape or when the pointer ends a drag beyond the popup edge.
        var prior = previousCapture;
        previousCapture = null;
        if (Rail.IsMouseCaptured && (prior is null || !Mouse.Capture(prior, CaptureMode.SubTree)))
            Rail.ReleaseMouseCapture();
    }

    private void LostCapture(object sender, MouseEventArgs e) => CancelDrag();

    internal bool CancelDrag()
    {
        if (!pressing) return false;
        pressing = false;
        ReleaseRail();
        SetDestination(State?.SelectedIndex ?? -1, animate: false);
        Preview((int)destination);
        UpdateClock();
        return true;
    }
}
