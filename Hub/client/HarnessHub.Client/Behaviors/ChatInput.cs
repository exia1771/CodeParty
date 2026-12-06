using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Send-on-Enter for the composer that is safe with Chinese IME: while a composition is open
/// (candidate window showing), Enter only commits the composition and never sends.
/// </summary>
public static class ChatInput
{
    public static readonly DependencyProperty SendCommandProperty = DependencyProperty.RegisterAttached(
        "SendCommand",
        typeof(ICommand),
        typeof(ChatInput),
        new PropertyMetadata(null, OnSendCommandChanged));

    public static ICommand? GetSendCommand(DependencyObject element) => (ICommand?)element.GetValue(SendCommandProperty);

    public static void SetSendCommand(DependencyObject element, ICommand? value) => element.SetValue(SendCommandProperty, value);

    /// <summary>True: Enter sends, Shift+Enter breaks a line. False: Ctrl+Enter sends, Enter breaks a line.</summary>
    public static readonly DependencyProperty EnterSendsProperty = DependencyProperty.RegisterAttached(
        "EnterSends",
        typeof(bool),
        typeof(ChatInput),
        new PropertyMetadata(true));

    public static bool GetEnterSends(DependencyObject element) => (bool)element.GetValue(EnterSendsProperty);

    public static void SetEnterSends(DependencyObject element, bool value) => element.SetValue(EnterSendsProperty, value);

    /// <summary>Invoked when Enter is a send key but the send command cannot execute, so the view can explain why.</summary>
    public static readonly DependencyProperty BlockedSendCommandProperty = DependencyProperty.RegisterAttached(
        "BlockedSendCommand",
        typeof(ICommand),
        typeof(ChatInput),
        new PropertyMetadata(null));

    public static ICommand? GetBlockedSendCommand(DependencyObject element) => (ICommand?)element.GetValue(BlockedSendCommandProperty);

    public static void SetBlockedSendCommand(DependencyObject element, ICommand? value) => element.SetValue(BlockedSendCommandProperty, value);

    private static readonly DependencyPropertyKey IsComposingPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "IsComposing",
        typeof(bool),
        typeof(ChatInput),
        new PropertyMetadata(false));

    /// <summary>True while an IME composition is open; the send button is disabled meanwhile.</summary>
    public static readonly DependencyProperty IsComposingProperty = IsComposingPropertyKey.DependencyProperty;

    public static bool GetIsComposing(DependencyObject element) => (bool)element.GetValue(IsComposingProperty);

    private static void OnSendCommandChanged(DependencyObject element, DependencyPropertyChangedEventArgs eventArgs)
    {
        if (element is not TextBox textBox)
        {
            return;
        }

        textBox.PreviewKeyDown -= OnPreviewKeyDown;
        textBox.LostKeyboardFocus -= OnLostKeyboardFocus;
        TextCompositionManager.RemovePreviewTextInputStartHandler(textBox, OnCompositionStarted);
        TextCompositionManager.RemovePreviewTextInputUpdateHandler(textBox, OnCompositionUpdated);
        TextCompositionManager.RemovePreviewTextInputHandler(textBox, OnCompositionCompleted);
        if (eventArgs.NewValue is null)
        {
            textBox.SetValue(IsComposingPropertyKey, false);
            return;
        }

        textBox.PreviewKeyDown += OnPreviewKeyDown;
        textBox.LostKeyboardFocus += OnLostKeyboardFocus;
        TextCompositionManager.AddPreviewTextInputStartHandler(textBox, OnCompositionStarted);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(textBox, OnCompositionUpdated);
        TextCompositionManager.AddPreviewTextInputHandler(textBox, OnCompositionCompleted);
    }

    private static void OnCompositionStarted(object sender, TextCompositionEventArgs eventArgs) =>
        UpdateComposing((DependencyObject)sender, eventArgs.TextComposition);

    private static void OnCompositionUpdated(object sender, TextCompositionEventArgs eventArgs) =>
        UpdateComposing((DependencyObject)sender, eventArgs.TextComposition);

    private static void OnCompositionCompleted(object sender, TextCompositionEventArgs eventArgs) =>
        ((DependencyObject)sender).SetValue(IsComposingPropertyKey, false);

    // Some IMEs cancel without a final text event; never leave the composer stuck.
    private static void OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs eventArgs) =>
        ((DependencyObject)sender).SetValue(IsComposingPropertyKey, false);

    private static void UpdateComposing(DependencyObject element, TextComposition composition)
    {
        // An IME composition carries uncommitted text; plain keyboard input completes immediately.
        element.SetValue(IsComposingPropertyKey, composition.CompositionText.Length > 0);
    }

    private static void OnPreviewKeyDown(object sender, KeyEventArgs eventArgs)
    {
        var textBox = (TextBox)sender;

        // The @ list takes Enter while it is open; an Enter it already used must not also send.
        if (eventArgs.Handled || MentionPicker.GetIsOpen(textBox))
        {
            return;
        }

        // While the IME owns the key, WPF reports Key.ImeProcessed; that Enter commits the candidate.
        if (eventArgs.Key != Key.Enter || eventArgs.ImeProcessedKey != Key.None || (bool)textBox.GetValue(IsComposingProperty))
        {
            return;
        }

        var modifiers = Keyboard.Modifiers;
        var enterSends = GetEnterSends(textBox);
        var wantsSend = enterSends ? modifiers == ModifierKeys.None : modifiers == ModifierKeys.Control;
        var wantsNewLine = enterSends ? modifiers == ModifierKeys.Shift : modifiers is ModifierKeys.None or ModifierKeys.Shift;

        if (wantsSend)
        {
            eventArgs.Handled = true;
            var command = GetSendCommand(textBox);
            if (command?.CanExecute(null) == true)
            {
                command.Execute(null);
            }
            else
            {
                GetBlockedSendCommand(textBox)?.Execute(null);
            }
        }
        else if (wantsNewLine)
        {
            eventArgs.Handled = true;
            var caret = textBox.CaretIndex;
            textBox.SelectedText = Environment.NewLine;
            textBox.CaretIndex = caret + Environment.NewLine.Length;
            textBox.SelectionLength = 0;
        }
    }
}
