using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Behaviors;

internal static class MessageBodyFold
{
    /// <summary>默认自动收起行数；「全部设置 → 聊天输入」可改并保存。</summary>
    public const int DefaultPreviewLines = 10;

    /// <summary>可保存的最小 / 最大行数；超出范围的值不生效。</summary>
    public const int MinPreviewLines = 2;

    public const int MaxPreviewLines = 200;

    private static int previewLines = DefaultPreviewLines;

    public static readonly DependencyProperty BodyProperty = DependencyProperty.RegisterAttached(
        "Body", typeof(SelectableMessage), typeof(MessageBodyFold), new PropertyMetadata(null, OnBodyChanged));

    /// <summary>
    /// 设为 True 时仅以按钮自身的 IsChecked 为准，不读取消息对象的 IsBodyExpanded，避免浮窗与主聊天互相联动。
    /// </summary>
    public static readonly DependencyProperty IsolateExpandedStateProperty = DependencyProperty.RegisterAttached(
        "IsolateExpandedState", typeof(bool), typeof(MessageBodyFold), new PropertyMetadata(false));

    private static readonly DependencyProperty IsAttachedProperty = DependencyProperty.RegisterAttached(
        "IsAttached", typeof(bool), typeof(MessageBodyFold), new PropertyMetadata(false));

    /// <summary>
    /// 当前生效的自动收起行数：主聊天与回复浮窗共用同一份，修改后已显示的长消息按新值重新测量。
    /// </summary>
    public static int PreviewLines
    {
        get => previewLines;
        set
        {
            var next = Math.Clamp(value, MinPreviewLines, MaxPreviewLines);
            if (next == previewLines) return;
            previewLines = next;
            LinesChanged?.Invoke(null, EventArgs.Empty);
        }
    }

    /// <summary>行数变化通知；每个已加载的消息体订阅，卸载时退订。</summary>
    public static event EventHandler? LinesChanged;

    public static SelectableMessage? GetBody(DependencyObject element) => (SelectableMessage?)element.GetValue(BodyProperty);

    public static void SetBody(DependencyObject element, SelectableMessage? value) => element.SetValue(BodyProperty, value);

    public static bool GetIsolateExpandedState(DependencyObject element) => (bool)element.GetValue(IsolateExpandedStateProperty);

    public static void SetIsolateExpandedState(DependencyObject element, bool value) => element.SetValue(IsolateExpandedStateProperty, value);

    private static void OnBodyChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is ToggleButton toggle && args.NewValue is SelectableMessage { Parent: StackPanel viewport } body)
        {
            Attach(body, viewport, toggle);
        }
    }

    private static double EstimatedPreviewHeight(SelectableMessage body, int lines)
    {
        var lineHeight = double.IsFinite(body.LineHeight) && body.LineHeight > 0
            ? body.LineHeight
            : (double.IsFinite(body.FontSize) && body.FontSize > 0 ? body.FontSize * 1.5 : 21d);
        var extras = body.Padding.Top + body.Padding.Bottom
            + body.BorderThickness.Top + body.BorderThickness.Bottom
            + body.Document.PagePadding.Top + body.Document.PagePadding.Bottom;
        return lines * lineHeight + extras;
    }

    private static bool AreClose(double left, double right) =>
        (double.IsPositiveInfinity(left) && double.IsPositiveInfinity(right))
        || (double.IsFinite(left) && double.IsFinite(right) && Math.Abs(left - right) < 0.1);

    // Only the outer viewport is clipped. The native document retains its full layout, selection and links.
    public static void Attach(SelectableMessage body, StackPanel viewport, ToggleButton toggle)
    {
        if ((bool)toggle.GetValue(IsAttachedProperty)) return;
        toggle.SetValue(IsAttachedProperty, true);

        var pending = false;
        var measured = false;
        double previewHeight = double.PositiveInfinity;

        bool IsExpanded() => toggle.IsChecked == true
            || (!GetIsolateExpandedState(toggle) && body.DataContext is MessageItemViewModel { IsBodyExpanded: true });

        void Apply(bool holdScroll)
        {
            var nextVisibility = measured && double.IsFinite(previewHeight)
                ? Visibility.Visible
                : Visibility.Collapsed;
            var nextMaxHeight = IsExpanded()
                ? double.PositiveInfinity
                : (measured ? previewHeight : EstimatedPreviewHeight(body, PreviewLines));
            if (toggle.Visibility == nextVisibility && AreClose(viewport.MaxHeight, nextMaxHeight)) return;
            if (holdScroll)
            {
                using (ChatScroll.HoldContentUpdate(body))
                {
                    toggle.Visibility = nextVisibility;
                    viewport.MaxHeight = nextMaxHeight;
                }
            }
            else
            {
                toggle.Visibility = nextVisibility;
                viewport.MaxHeight = nextMaxHeight;
            }
        }

        void MeasureLines()
        {
            pending = false;
            if (!body.IsVisible || body.ActualWidth <= 0) return;
            var lines = PreviewLines;
            // The StackPanel measures its child at full height even when the preview
            // is clipped. A short single paragraph already fits the provisional cap.
            // Avoid asking PTS to format its lines again or changing the cap on scroll.
            if (body.ActualHeight > 0 && body.ActualHeight < EstimatedPreviewHeight(body, lines)
                && body.Document.Blocks.FirstBlock is Paragraph { NextBlock: null } paragraph
                && body.ActualHeight < lines * paragraph.LineHeight)
            {
                measured = false;
                Apply(holdScroll: toggle.IsVisible);
                return;
            }
            var start = body.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            var next = start.GetLineStartPosition(lines, out var moved);
            var rect = moved == lines && next is not null
                ? next.GetCharacterRect(LogicalDirection.Forward) : Rect.Empty;
            var finite = !rect.IsEmpty && rect.Top > 0;
            if (!finite && RichText.GetIsPreparing(body))
            {
                // Keep the provisional cap while progressive rendering has not yet filled the configured lines.
                Apply(holdScroll: false);
                return;
            }
            measured = true;
            previewHeight = finite ? rect.Top : double.PositiveInfinity;
            Apply(holdScroll: true);
        }

        void Schedule()
        {
            if (pending || !body.IsVisible) return;
            pending = true;
            body.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, MeasureLines);
        }

        var subscribed = false;
        void Subscribe()
        {
            if (subscribed) return;
            subscribed = true;
            LinesChanged += OnLinesChanged;
        }

        void Unsubscribe()
        {
            if (!subscribed) return;
            subscribed = false;
            LinesChanged -= OnLinesChanged;
        }

        // A saved setting change re-measures the messages already on screen instead of waiting for a reload.
        void OnLinesChanged(object? sender, EventArgs args)
        {
            measured = false;
            previewHeight = double.PositiveInfinity;
            Apply(holdScroll: false);
            Schedule();
        }

        body.Loaded += (_, _) =>
        {
            Subscribe();
            Schedule();
        };
        body.Unloaded += (_, _) => Unsubscribe();
        body.IsVisibleChanged += (_, _) => Schedule();
        body.SizeChanged += (_, _) => Schedule();
        body.TextChanged += (_, _) => Schedule();
        body.DataContextChanged += (_, _) =>
        {
            measured = false;
            previewHeight = double.PositiveInfinity;
            Apply(holdScroll: false);
            Schedule();
        };
        toggle.Checked += OnToggled;
        toggle.Unchecked += OnToggled;
        Subscribe();
        Apply(holdScroll: false);
        Schedule();
        void OnToggled(object sender, RoutedEventArgs args)
        {
            if (toggle.IsVisible) ChatScroll.HoldExpansion(toggle.IsChecked == true ? viewport : toggle);
            Apply(holdScroll: false);
        }
    }
}