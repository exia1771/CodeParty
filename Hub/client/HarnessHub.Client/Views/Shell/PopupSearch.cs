using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using HarnessHub.Client.Behaviors;

namespace HarnessHub.Client.Views.Shell;

/// <summary>Replaces a popup heading with its search field, keeping the heading's layout slot.</summary>
internal sealed class PopupSearch(FrameworkElement slot, UIElement heading, FrameworkElement field, TextBox editor, UIElement button)
{
    private const double InitialWidth = 32;

    public void Open()
    {
        if (field.Visibility != Visibility.Visible)
        {
            heading.Visibility = Visibility.Hidden;
            field.Visibility = Visibility.Visible;
            if (!Motion.IsReduced && slot.ActualWidth > InitialWidth)
            {
                field.BeginAnimation(FrameworkElement.WidthProperty, new DoubleAnimation(InitialWidth, slot.ActualWidth, Motion.Expand)
                    { EasingFunction = Motion.EaseOut, FillBehavior = FillBehavior.Stop });
            }
        }
        editor.Focus();
        editor.SelectAll();
    }

    public bool Close()
    {
        if (field.Visibility != Visibility.Visible) return false;
        field.BeginAnimation(FrameworkElement.WidthProperty, null);
        editor.Clear();
        field.Visibility = Visibility.Collapsed;
        heading.Visibility = Visibility.Visible;
        if (button.IsVisible) button.Focus();
        return true;
    }
}
