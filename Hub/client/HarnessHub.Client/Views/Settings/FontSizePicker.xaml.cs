using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Settings;

public partial class FontSizePicker : UserControl
{
    public static readonly DependencyProperty PreviewSizeProperty = DependencyProperty.Register(
        nameof(PreviewSize), typeof(double), typeof(FontSizePicker), new PropertyMetadata(13d));

    public double PreviewSize => (double)GetValue(PreviewSizeProperty);

    private bool dragging;
    private double openingValue;

    public FontSizePicker()
    {
        InitializeComponent();
        SizePopup.Placement = PlacementMode.Custom;
        SizePopup.CustomPopupPlacementCallback = (popup, target, _) =>
        [
            new CustomPopupPlacement(new Point(target.Width - popup.Width, target.Height), PopupPrimaryAxis.Vertical),
            new CustomPopupPlacement(new Point(target.Width - popup.Width, -popup.Height), PopupPrimaryAxis.Vertical)
        ];
        foreach (var size in SizeSlider.Ticks)
        {
            Presets.Children.Add(new Button
            {
                Content = (int)size,
                Style = (Style)FindResource("Preset"),
                FontSize = 13
            });
        }
        // The host persists every preference change. During a drag only the local
        // sample should resize; release commits once, without moving the rail.
        SetValue(PreviewSizeProperty, SizeSlider.Value);
        SizeSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => dragging = true), true);
        SizeSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, e) =>
        {
            dragging = false;
            var value = SizeSlider.GetBindingExpression(RangeBase.ValueProperty);
            if (e.Canceled || !SizePopup.IsOpen) value?.UpdateTarget();
            else value?.UpdateSource();
        }), true);
        SizeSlider.ValueChanged += (_, _) =>
        {
            SetValue(PreviewSizeProperty, SizeSlider.Value);
            if (!SizePopup.IsOpen) return;
            if (!dragging) SizeSlider.GetBindingExpression(RangeBase.ValueProperty)?.UpdateSource();
            UpdatePresets();
        };
        Unloaded += (_, _) => SizePopup.IsOpen = false;
    }

    private void OnPixelsLostFocus(object sender, KeyboardFocusChangedEventArgs args) =>
        FontPixels.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();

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
        else if (key == Key.Enter && FontPixels.IsKeyboardFocused)
        {
            args.Handled = true;
            FontPixels.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
            FontPixels.SelectAll();
        }
    }

    private void OnOpened(object? sender, EventArgs args)
    {
        if (DataContext is not FontPreference font) return;
        openingValue = font.Size;
        UpdatePresets();
        SizeSlider.Focus();
    }

    private void UpdatePresets()
    {
        foreach (Button button in Presets.Children)
            button.Tag = SizeSlider.Value.Equals((double)(int)button.Content) ? "True" : null;
    }

    private void OnPreset(object sender, RoutedEventArgs args)
    {
        if (args.OriginalSource is Button { Content: int px } && DataContext is FontPreference font)
        {
            font.Size = px;
            SizeSlider.Focus();
        }
    }

    private void OnPanelKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key is not (Key.Escape or Key.Enter or Key.F4 or Key.Tab)) return;
        args.Handled = true;
        if (args.Key == Key.Escape && DataContext is FontPreference font)
            font.Size = openingValue;
        SizePopup.IsOpen = false;
        SizeToggle.Focus();
        if (args.Key == Key.Tab)
            SizeToggle.MoveFocus(new TraversalRequest(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next));
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        if (IsVisible && Keyboard.FocusedElement is null) SizeToggle.Focus();
    }
}
