using System.Windows.Input;

namespace HarnessHub.Client.Views.Preview;

internal enum BrowserKeyForwardKind
{
    Suppress = 0,
    KeyDown = 1,
    KeyUp = 2
}

internal readonly record struct BrowserKeyForwardDecision(BrowserKeyForwardKind Kind, string? RemoteKey);

/// <summary>
/// Coordinates WPF keyboard events and Windows Chinese IME composition so IME candidate selection keys
/// (<see cref="Key.ImeProcessed"/>) are suppressed, committed composition text is emitted once, and plain
/// non-IME key presses do not double-fire in <c>PreviewTextInput</c>.
/// </summary>
internal sealed class BrowserPreviewImeTracker
{
    private bool isComposing;
    private bool sawImeProcessedKey;
    private bool pendingRawPrintableKeyDown;
    private string compositionText = string.Empty;

    public bool IsComposing => isComposing;
    public string CompositionText => compositionText;

    public void Reset()
    {
        isComposing = false;
        sawImeProcessedKey = false;
        pendingRawPrintableKeyDown = false;
        compositionText = string.Empty;
    }

    public void OnCompositionStarted(string? text)
    {
        compositionText = text ?? string.Empty;
        isComposing = compositionText.Length > 0 || sawImeProcessedKey;
    }

    public void OnCompositionUpdated(string? text)
    {
        compositionText = text ?? string.Empty;
        isComposing = compositionText.Length > 0;
    }

    public void OnCompositionCompleted()
    {
        isComposing = false;
        compositionText = string.Empty;
    }

    public BrowserKeyForwardDecision OnPreviewKeyDown(Key key, Key imeProcessedKey, ModifierKeys modifiers)
    {
        if (key is Key.ImeProcessed or Key.DeadCharProcessed)
        {
            sawImeProcessedKey = true;
            pendingRawPrintableKeyDown = false;
            return new BrowserKeyForwardDecision(BrowserKeyForwardKind.Suppress, null);
        }

        if (isComposing)
        {
            pendingRawPrintableKeyDown = false;
            return new BrowserKeyForwardDecision(BrowserKeyForwardKind.Suppress, null);
        }

        sawImeProcessedKey = false;
        var mapped = MapKeyName(key);
        if (mapped is null)
        {
            pendingRawPrintableKeyDown = false;
            return new BrowserKeyForwardDecision(BrowserKeyForwardKind.Suppress, null);
        }

        var hasCommandModifier = (modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0;
        pendingRawPrintableKeyDown = !hasCommandModifier && IsPrintableKey(key);
        return new BrowserKeyForwardDecision(BrowserKeyForwardKind.KeyDown, mapped);
    }

    public BrowserKeyForwardDecision OnPreviewKeyUp(Key key, Key imeProcessedKey)
    {
        if (key is Key.ImeProcessed or Key.DeadCharProcessed)
        {
            sawImeProcessedKey = false;
            return new BrowserKeyForwardDecision(BrowserKeyForwardKind.Suppress, null);
        }

        if (isComposing)
        {
            return new BrowserKeyForwardDecision(BrowserKeyForwardKind.Suppress, null);
        }

        var mapped = MapKeyName(key);
        return mapped is null
            ? new BrowserKeyForwardDecision(BrowserKeyForwardKind.Suppress, null)
            : new BrowserKeyForwardDecision(BrowserKeyForwardKind.KeyUp, mapped);
    }

    /// <summary>
    /// Evaluates <c>PreviewTextInput</c>; returns committed text only when it came from IME/emoji/direct text
    /// rather than duplicating an already-forwarded plain hardware key press.
    /// </summary>
    public string? OnTextInput(string? text)
    {
        var wasComposing = isComposing;
        var cameFromIme = wasComposing || sawImeProcessedKey;
        var hadRawKeyDown = pendingRawPrintableKeyDown;
        isComposing = false;
        sawImeProcessedKey = false;
        pendingRawPrintableKeyDown = false;
        compositionText = string.Empty;

        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (IsControlOnlyText(text))
        {
            return null;
        }

        // Plain single ASCII character immediately following non-IME KeyDown is handled by KeyDown+KeyUp.
        if (hadRawKeyDown && !cameFromIme && text.Length == 1 && text[0] <= 0x7F)
        {
            return null;
        }

        return text;
    }

    internal static string? MapKeyName(Key key) => key switch
    {
        >= Key.A and <= Key.Z => ((char)('a' + (key - Key.A))).ToString(),
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => ((char)('0' + (key - Key.NumPad0))).ToString(),
        >= Key.F1 and <= Key.F12 => $"F{1 + (key - Key.F1)}",
        Key.Enter or Key.Return => "Enter",
        Key.Tab => "Tab",
        Key.Back => "Backspace",
        Key.Delete => "Delete",
        Key.Escape => "Escape",
        Key.Space => " ",
        Key.Left => "ArrowLeft",
        Key.Right => "ArrowRight",
        Key.Up => "ArrowUp",
        Key.Down => "ArrowDown",
        Key.Home => "Home",
        Key.End => "End",
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.Insert => "Insert",
        Key.LeftShift or Key.RightShift => "Shift",
        Key.LeftCtrl or Key.RightCtrl => "Control",
        Key.LeftAlt or Key.RightAlt => "Alt",
        Key.LWin or Key.RWin => "Meta",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemPipe => "\\",
        Key.OemSemicolon => ";",
        Key.OemQuotes => "'",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        Key.OemTilde => "`",
        Key.Add => "+",
        Key.Subtract => "-",
        Key.Multiply => "*",
        Key.Divide => "/",
        Key.Decimal => ".",
        _ => null
    };

    private static bool IsPrintableKey(Key key) =>
        key is (>= Key.A and <= Key.Z)
            or (>= Key.D0 and <= Key.D9)
            or (>= Key.NumPad0 and <= Key.NumPad9)
            or Key.Space
            or Key.OemMinus or Key.OemPlus or Key.OemOpenBrackets or Key.OemCloseBrackets
            or Key.OemPipe or Key.OemSemicolon or Key.OemQuotes or Key.OemComma
            or Key.OemPeriod or Key.OemQuestion or Key.OemTilde
            or Key.Add or Key.Subtract or Key.Multiply or Key.Divide or Key.Decimal;

    private static bool IsControlOnlyText(string text)
    {
        foreach (var ch in text)
        {
            if (ch >= ' ' && ch != '\x7F')
            {
                return false;
            }
        }
        return true;
    }
}
