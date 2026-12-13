using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Threading;
using HarnessHub.Client.Controls;

namespace HarnessHub.Client.Behaviors;

internal static class MessageBodyFold
{
    private const int PreviewLines = 10;

    // Only the outer viewport is clipped. The native document retains its full layout, selection and links.
    public static void Attach(SelectableMessage body, StackPanel viewport, ToggleButton toggle)
    {
        var pending = false;
        double previewHeight = double.PositiveInfinity;

        void Apply()
        {
            toggle.Visibility = double.IsFinite(previewHeight) ? Visibility.Visible : Visibility.Collapsed;
            viewport.MaxHeight = toggle.IsChecked == true ? double.PositiveInfinity : previewHeight;
        }

        void MeasureLines()
        {
            pending = false;
            if (!body.IsVisible || body.ActualWidth <= 0) return;
            var start = body.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
            var next = start.GetLineStartPosition(PreviewLines, out var moved);
            var rect = moved == PreviewLines && next is not null
                ? next.GetCharacterRect(LogicalDirection.Forward) : Rect.Empty;
            previewHeight = rect.IsEmpty || rect.Top <= 0 ? double.PositiveInfinity : rect.Top;
            Apply();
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
            previewHeight = double.PositiveInfinity;
            Apply();
            Schedule();
        };
        toggle.Checked += OnToggled;
        toggle.Unchecked += OnToggled;
        Schedule();
        void OnToggled(object sender, RoutedEventArgs args)
        {
            if (!toggle.IsVisible) return;
            ChatScroll.HoldExpansion(toggle.IsChecked == true ? viewport : toggle);
            Apply();
        }
    }
}
