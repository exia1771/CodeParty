using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HarnessHub.Client.Controls;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Settings;

public partial class FontSizePicker : UserControl
{
    public FontSizePicker()
    {
        InitializeComponent();
        DataContextChanged += (_, args) =>
        {
            Presets.Children.Clear();
            if (args.NewValue is not FontPreference font) return;
            foreach (var size in font.SizePresets)
                Presets.Children.Add(new Button { Content = size, Style = (Style)FindResource("Preset") });
        };
        Unloaded += (_, _) => SizePopup.IsOpen = false;
    }

    private void OnPickerKeyDown(object sender, KeyEventArgs args)
    {
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        if (key == Key.F4 && Keyboard.Modifiers == ModifierKeys.None
            || key == Key.Down && Keyboard.Modifiers == ModifierKeys.Alt
            || key == Key.Enter && SizeToggle.IsKeyboardFocused)
        {
            args.Handled = true;
            SizePopup.IsOpen = !SizePopup.IsOpen;
        }
    }

    private void OnOpened(object? sender, EventArgs args)
    {
        if (DataContext is not FontPreference font) return;
        PickerDropDown.Watch(Frame, SizePopup, () => SizePopup.IsOpen = false);
        foreach (Button button in Presets.Children)
            button.Tag = font.Size == (double)button.Content ? "True" : null;
        Presets.Children.OfType<Button>().MinBy(b => Math.Abs((double)b.Content - font.Size))?.Focus();
    }

    private void OnPreset(object sender, RoutedEventArgs args)
    {
        if (args.OriginalSource is not Button { Content: double px } || DataContext is not FontPreference font) return;
        SizePopup.IsOpen = false;
        SizeToggle.Focus();
        font.Size = px;
    }

    private void OnPanelKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key is not (Key.Escape or Key.F4 or Key.Tab)) return;
        args.Handled = true;
        SizePopup.IsOpen = false;
        SizeToggle.Focus();
        if (args.Key == Key.Tab)
            SizeToggle.MoveFocus(new TraversalRequest(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next));
    }
}
