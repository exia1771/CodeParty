using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace HarnessHub.Client.Behaviors;

/// <summary>A placement button owns its popup's presentation and consumes only the press that already dismissed it.</summary>
public static class PopupToggle
{
    public static readonly DependencyProperty TargetProperty = DependencyProperty.RegisterAttached(
        "Target", typeof(Popup), typeof(PopupToggle), new PropertyMetadata(null, OnTargetChanged));
    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached("State", typeof(State), typeof(PopupToggle));
    private static readonly DependencyPropertyDescriptor OpenDescriptor = DependencyPropertyDescriptor.FromProperty(Popup.IsOpenProperty, typeof(Popup));
    public static Popup? GetTarget(DependencyObject element) => (Popup?)element.GetValue(TargetProperty);
    public static void SetTarget(DependencyObject element, Popup? value) => element.SetValue(TargetProperty, value);

    private static void OnTargetChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not Button button) return;
        if (button.GetValue(StateProperty) is not State state)
        {
            state = new State(button);
            button.SetValue(StateProperty, state);
        }
        // Descriptor listeners keep their source alive. A template that was never hosted must not acquire one.
        state.SetPopup(button.IsLoaded ? args.NewValue as Popup : null);
    }

    internal enum CloseInput { Other, PlacementPress }

    // Supplies only the next close's input classification; the same synchronous IsOpen observer handles it in tests and production.
    internal static void SetNextCloseInput(Button button, CloseInput input) => (button.GetValue(StateProperty) as State)?.SetNextCloseInput(input);

    private sealed class State
    {
        private readonly Button button;
        private Popup? popup;
        private UIElement? child;
        private bool suppressClick;
        private bool explicitClose;
        private CloseInput? nextCloseInput;
        private int inputVersion;

        public State(Button button)
        {
            this.button = button;
            button.Click += OnClick;
            button.PreviewKeyDown += OnKeyDown;
            button.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(OnMouseUp), true);
            button.LostMouseCapture += (_, _) => QueueGestureEnd();
            button.Loaded += (_, _) => SetPopup(GetTarget(button));
            button.Unloaded += (_, _) => { CloseExplicitly(); SetPopup(null); };
        }

        public void SetPopup(Popup? value)
        {
            if (ReferenceEquals(popup, value)) return;
            if (popup is not null)
            {
                CloseExplicitly();
                OpenDescriptor.RemoveValueChanged(popup, OnIsOpenChanged);
                popup.Opened -= OnOpened;
                popup.Closed -= OnClosed;
            }
            if (child is not null) child.RemoveHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnKeyDown));
            child = null;
            popup = value;
            suppressClick = false;
            nextCloseInput = null;
            inputVersion++;
            if (popup is null) return;
            popup.Opened += OnOpened;
            popup.Closed += OnClosed;
            OpenDescriptor.AddValueChanged(popup, OnIsOpenChanged);
        }

        private void OnClick(object sender, RoutedEventArgs args)
        {
            if (popup is null) return;
            inputVersion++;
            if (suppressClick) { suppressClick = false; return; }
            if (popup.IsOpen) CloseExplicitly();
            else popup.SetCurrentValue(Popup.IsOpenProperty, true);
        }

        private void OnOpened(object? sender, EventArgs args)
        {
            if (!ReferenceEquals(sender, popup) || popup?.IsOpen != true) return;
            if (child is not null) child.RemoveHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnKeyDown));
            child = popup?.Child;
            child?.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnKeyDown), true);
        }

        private void CloseExplicitly()
        {
            explicitClose = true;
            suppressClick = false;
            inputVersion++;
            popup?.SetCurrentValue(Popup.IsOpenProperty, false);
        }

        private void OnClosed(object? sender, EventArgs args)
        {
            // Closed is deferred even without an animation; input may already have consumed the guard or reopened this view.
            if (!ReferenceEquals(sender, popup) || popup?.IsOpen == true) return;
            if (child is not null) child.RemoveHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnKeyDown));
            child = null;
        }

        private void OnIsOpenChanged(object? sender, EventArgs args)
        {
            if (!ReferenceEquals(sender, popup) || popup is null) return;
            inputVersion++;
            if (popup.IsOpen)
            {
                suppressClick = false;
                explicitClose = false;
                return;
            }
            var placementPress = !explicitClose && (nextCloseInput is { } classified
                ? classified == CloseInput.PlacementPress
                : ReferenceEquals(popup.PlacementTarget, button) && Mouse.LeftButton == MouseButtonState.Pressed && button.IsVisible
                    && new Rect(button.RenderSize).Contains(Mouse.GetPosition(button)));
            nextCloseInput = null;
            explicitClose = false;
            suppressClick = placementPress;
        }

        public void SetNextCloseInput(CloseInput input) => nextCloseInput = input;

        private void OnMouseUp(object sender, MouseButtonEventArgs args)
        {
            if (args.ChangedButton != MouseButton.Left || !suppressClick) return;
            QueueGestureEnd();
        }

        private void QueueGestureEnd()
        {
            if (!suppressClick) return;
            var current = inputVersion;
            // ButtonBase may release capture before raising Click. Cleanup waits until that same input has finished.
            button.Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (current == inputVersion) suppressClick = false; });
        }

        private void OnKeyDown(object sender, KeyEventArgs args)
        {
            suppressClick = false;
            inputVersion++;
            if (args.Key != Key.Escape || popup?.IsOpen != true) return;
            CloseExplicitly();
            button.Focus();
            args.Handled = true;
        }
    }
}
