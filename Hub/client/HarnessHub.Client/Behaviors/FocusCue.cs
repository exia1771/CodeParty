using System.Windows;
using System.Windows.Input;

namespace HarnessHub.Client.Behaviors;

/// <summary>Keep keyboard focus cues visible for navigation, without Alt making a mouse click look keyboard-driven.</summary>
public sealed class FocusCue : DependencyObject
{
    public static readonly DependencyProperty IsKeyboardNavigationProperty = DependencyProperty.Register(
        nameof(IsKeyboardNavigation), typeof(bool), typeof(FocusCue), new PropertyMetadata(false));

    public static FocusCue Current { get; } = new();

    private FocusCue()
    {
        SetValue(IsKeyboardNavigationProperty, InputManager.Current.MostRecentInputDevice is KeyboardDevice
            && (Keyboard.Modifiers & ModifierKeys.Alt) == 0);
        InputManager.Current.PreProcessInput += (_, args) => Observe(args.StagingItem.Input);
    }

    public bool IsKeyboardNavigation => (bool)GetValue(IsKeyboardNavigationProperty);

    private void Observe(InputEventArgs input)
    {
        if (input is MouseButtonEventArgs mouse
            && (mouse.RoutedEvent == Mouse.PreviewMouseDownEvent || mouse.RoutedEvent == Mouse.MouseDownEvent))
        {
            SetValue(IsKeyboardNavigationProperty, false);
        }
        else if (input is KeyEventArgs key
            && (key.RoutedEvent == Keyboard.PreviewKeyDownEvent || key.RoutedEvent == Keyboard.KeyDownEvent))
        {
            var actual = key.Key == Key.System ? key.SystemKey : key.Key;
            if (actual is Key.LeftAlt or Key.RightAlt || (Keyboard.Modifiers & ModifierKeys.Alt) != 0)
                SetValue(IsKeyboardNavigationProperty, false);
            else if (actual is not (Key.ImeProcessed or Key.DeadCharProcessed or Key.None or Key.Escape))
                SetValue(IsKeyboardNavigationProperty, true);
        }
    }
}
