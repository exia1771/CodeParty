using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HarnessHub.Client.Behaviors;

public static class ToggleSwitchInput
{
    public static readonly DependencyProperty CancelReleaseOutsidePillProperty = DependencyProperty.RegisterAttached(
        "CancelReleaseOutsidePill", typeof(bool), typeof(ToggleSwitchInput),
        new PropertyMetadata(false, OnCancelReleaseOutsidePillChanged));

    public static bool GetCancelReleaseOutsidePill(DependencyObject element) =>
        (bool)element.GetValue(CancelReleaseOutsidePillProperty);

    public static void SetCancelReleaseOutsidePill(DependencyObject element, bool value) =>
        element.SetValue(CancelReleaseOutsidePillProperty, value);

    private static void OnCancelReleaseOutsidePillChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not CheckBox toggle) return;

        if ((bool)args.NewValue)
            toggle.PreviewMouseLeftButtonUp += OnPreviewMouseLeftButtonUp;
        else
            toggle.PreviewMouseLeftButtonUp -= OnPreviewMouseLeftButtonUp;
    }

    private static void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs args)
    {
        // ButtonBase captures the whole CheckBox after a press, including the inert label.
        if (sender is CheckBox { IsMouseCaptured: true, IsPressed: true } toggle
            && toggle.Template.FindName("SwitchPill", toggle) is UIElement pill
            && pill.InputHitTest(args.GetPosition(pill)) is null)
        {
            toggle.ReleaseMouseCapture();
            args.Handled = true;
        }
    }
}
