using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace HarnessHub.Client.Views.Chat;

public partial class ThoughtFold : UserControl
{
    public ThoughtFold()
    {
        InitializeComponent();
        // Reading starts at the beginning: a freshly loaded or reopened text must not open scrolled to its end.
        Body.TextChanged += (_, _) => ScrollBodyToTop();
        Body.IsVisibleChanged += (_, eventArgs) =>
        {
            if (eventArgs.NewValue is true)
            {
                ScrollBodyToTop();
            }
        };
    }

    private void ScrollBodyToTop() =>
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            Body.CaretIndex = 0;
            Body.ScrollToHome();
        });

    /// <summary>
    /// The expanded region owns the wheel, including its padding and scroll boundaries.
    /// Moving the pointer outside the region returns scrolling to the conversation.
    /// </summary>
    private void OnBodyPreviewMouseWheel(object sender, MouseWheelEventArgs eventArgs)
    {
        if (eventArgs.Handled)
        {
            return;
        }

        eventArgs.Handled = true;
        if (FindScrollViewer(Body) is not { } viewer || eventArgs.Delta == 0)
        {
            return;
        }

        var steps = Math.Max(1, Math.Abs((long)eventArgs.Delta) / Mouse.MouseWheelDeltaForOneLine);
        var lines = SystemParameters.WheelScrollLines;
        for (var step = 0; step < steps; step++)
        {
            if (lines == -1)
            {
                if (eventArgs.Delta > 0) viewer.PageUp(); else viewer.PageDown();
                continue;
            }

            for (var line = 0; line < lines; line++)
            {
                if (eventArgs.Delta > 0) viewer.LineUp(); else viewer.LineDown();
            }
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is ScrollViewer viewer)
            {
                return viewer;
            }

            if (FindScrollViewer(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}
