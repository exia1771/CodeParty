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
    private const int PreviewLines = 10;

    public static readonly DependencyProperty BodyProperty = DependencyProperty.RegisterAttached(
        "Body", typeof(SelectableMessage), typeof(MessageBodyFold), new PropertyMetadata(null, OnBodyChanged));

    private static readonly DependencyProperty IsAttachedProperty = DependencyProperty.RegisterAttached(
        "IsAttached", typeof(bool), typeof(MessageBodyFold), new PropertyMetadata(false));

    public static SelectableMessage? GetBody(DependencyObject element) => (SelectableMessage?)element.GetValue(BodyProperty);

    public static void SetBody(DependencyObject element, SelectableMessage? value) => element.SetValue(BodyProperty, value);

    private static void OnBodyChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is ToggleButton toggle && args.NewValue is SelectableMessage { Parent: StackPanel viewport } body)
        {
            Attach(body, viewport, toggle);
        }
    }

    private static double EstimatedPreviewHeight(SelectableMessage body)
    {
        var lineHeight = double.IsFinite(body.LineHeight) && body.LineHeight > 0
            ? body.LineHeight
            : (double.IsFinite(body.FontSize) && body.FontSize > 0 ? body.FontSize * 1.5 : 21d);
        var extras = body.Padding.Top + body.Padding.Bottom
            + body.BorderThickness.Top + body.BorderThickness.Bottom
            + body.Document.PagePadding.Top + body.Document.PagePadding.Bottom;
        return PreviewLines * lineHeight + extras;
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
            || body.DataContext is MessageItemViewModel { IsBodyExpanded: true };

        void Apply(bool holdScroll)
        {
            var nextVisibility = measured && double.IsFinite(previewHeight)
                ? Visibility.Visible
                : Visibility.Collapsed;
            var nextMaxHeight = IsExpanded()
                ? double.PositiveInfinity
                : (measured ? previewHeight : EstimatedPreviewHeight(body));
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
            // The StackPanel measures its child at full height even when the preview
            // is clipped. A short single paragraph already fits the provisional cap.
            // Avoid asking PTS to format its lines again or changing the cap on scroll.
            if (body.ActualHeight > 0 && body.ActualHeight < EstimatedPreviewHeight(body)
                && body.Document.Blocks.FirstBlock is Paragraph { NextBlock: null } paragraph
                && body.ActualHeight < PreviewLines * paragraph.LineHeight)
            {
                measured = false;
                Apply(holdScroll: toggle.IsVisible);
                return;
            }
            var start = body.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            var next = start.GetLineStartPosition(PreviewLines, out var moved);
            var rect = moved == PreviewLines && next is not null
                ? next.GetCharacterRect(LogicalDirection.Forward) : Rect.Empty;
            var finite = !rect.IsEmpty && rect.Top > 0;
            if (!finite && RichText.GetIsPreparing(body))
            {
                // Keep the provisional ten-line cap while progressive rendering has not yet filled ten lines.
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

        body.Loaded += (_, _) => Schedule();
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
        Apply(holdScroll: false);
        Schedule();
        void OnToggled(object sender, RoutedEventArgs args)
        {
            if (toggle.IsVisible) ChatScroll.HoldExpansion(toggle.IsChecked == true ? viewport : toggle);
            Apply(holdScroll: false);
        }
    }
}
