using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using HarnessHub.Client.Controls;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Colour emoji inside a composer (2026-11-08 Exia：“这个 emoji 没颜色，没灵魂”). A TextBox cannot style parts of its text,
/// so — like <see cref="MentionHighlightAdorner"/> — each emoji's outline glyph is covered with the composer's own
/// background and the colour drawing is painted in its place, following wrapping and scrolling. The text itself is
/// untouched (caret, undo, copy and IME are the TextBox's own). A selected emoji keeps the TextBox rendering so the
/// selection stays visible; over a translucent surface nothing is painted and the outline glyph remains.
/// </summary>
internal sealed class ColorEmojiAdorner : Adorner
{
    private readonly TextBox textBox;
    private string? cachedText;
    private IReadOnlyList<(int Start, int Length, EmojiGlyph Glyph)> cachedEmoji = [];

    public ColorEmojiAdorner(TextBox textBox) : base(textBox)
    {
        this.textBox = textBox;
        IsHitTestVisible = false;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var text = textBox.Text;
        // Scroll / resize only invalidates visuals; the grapheme scan is only needed when the text changed.
        if (!string.Equals(text, cachedText, StringComparison.Ordinal))
        {
            cachedText = text;
            cachedEmoji = ColorEmoji.Find(text);
        }

        if (cachedEmoji.Count == 0) return;
        // Check the background first: a translucent composer never paints, so no scan is needed.
        if (MentionHighlightAdorner.OpaqueBackground(textBox) is not { } mask) return;
        var selectionStart = textBox.SelectionStart;
        var selectionEnd = selectionStart + textBox.SelectionLength;
        drawingContext.PushClip(new RectangleGeometry(new Rect(textBox.RenderSize)));
        foreach (var (start, length, glyph) in cachedEmoji)
        {
            if (textBox.SelectionLength > 0 && start < selectionEnd && selectionStart < start + length) continue;
            var leading = textBox.GetRectFromCharacterIndex(start);
            var trailing = textBox.GetRectFromCharacterIndex(start + length - 1, trailingEdge: true);
            if (leading.IsEmpty || trailing.IsEmpty) continue;
            // A cluster never wraps inside itself; if the trailing edge reports the next line, use the glyph's own width.
            var middle = (trailing.Top + trailing.Bottom) / 2;
            var width = middle >= leading.Top && middle <= leading.Bottom ? trailing.Right - leading.Left : glyph.WidthEm * textBox.FontSize;
            if (width <= 0) continue;
            var cell = new Rect(leading.Left, leading.Top, width, leading.Height);
            // Leave the edges uncovered so a caret beside the emoji is never hidden.
            drawingContext.DrawRectangle(mask, null, new Rect(cell.Left + 1, cell.Top, Math.Max(0, cell.Width - 2), cell.Height));
            ColorEmoji.Draw(drawingContext, glyph, cell, textBox.FontSize);
        }
        drawingContext.Pop();
    }
}
