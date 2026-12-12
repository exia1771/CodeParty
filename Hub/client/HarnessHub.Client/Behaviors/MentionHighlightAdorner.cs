using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Colors recognised "@名字" mentions inside a composer. A TextBox cannot style parts of its text,
/// so each mention is repainted: the composer's own background covers the original glyphs and the
/// same characters are drawn again in the mention color, following wrapping and scrolling. No
/// background chip (the user found it heavy). Only names that will really be sent are marked.
/// </summary>
internal sealed class MentionHighlightAdorner : Adorner
{
    private readonly TextBox textBox;
    private readonly Func<IReadOnlyList<string>> names;

    public MentionHighlightAdorner(TextBox textBox, Func<IReadOnlyList<string>> names)
        : base(textBox)
    {
        this.textBox = textBox;
        this.names = names;
        IsHitTestVisible = false;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var text = textBox.Text;
        if (string.IsNullOrEmpty(text) || text.IndexOf('@') < 0)
        {
            return;
        }

        var (first, end) = VisibleRange(textBox);
        var color = TryFindResource("Brush.MentionText") as Brush ?? textBox.Foreground;
        var mask = OpaqueBackground(textBox);
        var typeface = new Typeface(textBox.FontFamily, textBox.FontStyle, textBox.FontWeight, textBox.FontStretch);
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var selectionStart = textBox.SelectionStart;
        var selectionEnd = selectionStart + textBox.SelectionLength;

        // Keep marks inside the visible text area when the composer scrolls.
        drawingContext.PushClip(new RectangleGeometry(new Rect(textBox.RenderSize)));
        foreach (var (start, length) in MentionText.Find(text, names(), fallback: false))
        {
            if (start >= end) break;
            if (start + length <= first) continue;
            // A selected mention keeps the TextBox's own rendering so the selection stays visible.
            if (textBox.SelectionLength > 0 && start < selectionEnd && selectionStart < start + length)
            {
                continue;
            }

            foreach (var (line, from, count) in LineRects(start, length))
            {
                if (mask is null)
                {
                    // Over a translucent or gradient surface the glyphs cannot be covered cleanly; underline instead.
                    drawingContext.DrawRectangle(color, null, new Rect(line.X, line.Bottom - 1.5, line.Width, 1.2));
                    continue;
                }

                var formatted = new FormattedText(
                    text.Substring(from, count),
                    System.Globalization.CultureInfo.CurrentUICulture,
                    textBox.FlowDirection,
                    typeface,
                    textBox.FontSize,
                    color,
                    null,
                    TextOptions.GetTextFormattingMode(textBox),
                    pixelsPerDip);
                drawingContext.DrawRectangle(mask, null, new Rect(line.X - 0.5, line.Y, line.Width + 1, line.Height));
                drawingContext.DrawText(formatted, new Point(line.X, line.Y + (line.Height - formatted.Height) / 2));
            }
        }

        drawingContext.Pop();
    }

    // Use complete visual lines, including partially visible lines. A clip alone still
    // makes TextBox format every offscreen line queried by GetRectFromCharacterIndex.
    internal static (int First, int End) VisibleRange(TextBox box)
    {
        if (box.ExtentHeight <= box.ViewportHeight) return (0, box.Text.Length);
        var first = box.GetFirstVisibleLineIndex();
        var last = box.GetLastVisibleLineIndex();
        // During reflow WPF can still report the previous viewport before line metrics exist.
        var lines = box.LineCount;
        if (first < 0 || last < first || last >= lines) return (0, 0);
        var start = box.GetCharacterIndexFromLineIndex(first);
        var end = last + 1 < lines ? box.GetCharacterIndexFromLineIndex(last + 1) : box.Text.Length;
        return start >= 0 && start <= end && end <= box.Text.Length ? (start, end) : (0, 0);
    }

    /// <summary>The first solid, fully opaque background behind the composer; null when there is none.</summary>
    internal static Brush? OpaqueBackground(TextBox textBox)
    {
        for (DependencyObject? node = textBox; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            var background = node switch
            {
                Control control => control.Background,
                Border border => border.Background,
                Panel panel => panel.Background,
                _ => null
            };

            if (background is null || background is SolidColorBrush { Color.A: 0 })
            {
                continue;
            }

            return background is SolidColorBrush { Color.A: 255, Opacity: 1 } ? background : null;
        }

        return null;
    }

    /// <summary>One rectangle per visual line the span covers (a long name may wrap), with its characters.</summary>
    private IEnumerable<(Rect Line, int From, int Count)> LineRects(int start, int length)
    {
        Rect? current = null;
        var from = start;
        for (var index = start; index < start + length; index++)
        {
            var leading = textBox.GetRectFromCharacterIndex(index);
            var trailing = textBox.GetRectFromCharacterIndex(index, trailingEdge: true);
            if (leading.IsEmpty || trailing.IsEmpty)
            {
                continue;
            }

            var glyph = new Rect(new Point(leading.Left, leading.Top), new Point(trailing.Right, leading.Bottom));

            // Same visual line when the glyph's middle falls inside the open box. "@" and Chinese
            // come from different fallback fonts with different heights, so tops never match exactly.
            var middle = (glyph.Top + glyph.Bottom) / 2;
            if (current is { } open && middle >= open.Top && middle <= open.Bottom)
            {
                current = Rect.Union(open, glyph);
            }
            else
            {
                if (current is { } done)
                {
                    yield return (done, from, index - from);
                }

                current = glyph;
                from = index;
            }
        }

        if (current is { } last)
        {
            yield return (last, from, start + length - from);
        }
    }
}
