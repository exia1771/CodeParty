using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace HarnessHub.Client.Controls;

/// <summary>Paint metadata around a Span; its original text remains in the message document.</summary>
internal sealed record InlineMessageBox(Thickness Padding, double CornerRadius, Brush? Background, bool IsKeyboardKey)
{
    internal void Draw(DrawingContext drawing, SelectableMessage owner, Span span, bool highContrast)
    {
        if (!span.ContentStart.HasValidLayout || !span.ContentEnd.HasValidLayout) return;
        var fill = highContrast ? SystemColors.WindowBrush : Background ??
            (IsKeyboardKey ? owner.TryFindResource("Brush.Surface.Sunken") as Brush : null);
        var border = IsKeyboardKey
            ? new Pen(highContrast ? SystemColors.WindowTextBrush : owner.TryFindResource("Brush.Border") as Brush, 1)
            : null;
        if (fill is null && border is null) return;
        var viewport = new Rect(owner.RenderSize);
        var current = span.ContentStart;
        // Walk visual lines rather than characters. This remains bounded for wrapped spans,
        // without attaching a LayoutUpdated handler to every run or every render pass.
        for (var count = 0; count < 2048 && current.CompareTo(span.ContentEnd) < 0; count++)
        {
            var next = current.GetLineStartPosition(1);
            var end = next is null || next.CompareTo(span.ContentEnd) > 0 ? span.ContentEnd : next;
            var firstRect = current.GetCharacterRect(LogicalDirection.Forward);
            // At a visual-line boundary explicitly ask for the preceding content. A
            // forward rectangle from a normalized caret could already be on the next line.
            var lastRect = end.GetCharacterRect(LogicalDirection.Backward);
            if (!firstRect.IsEmpty && !lastRect.IsEmpty)
            {
                var left = Math.Min(firstRect.Left, lastRect.Left);
                var right = Math.Max(firstRect.Right, lastRect.Right);
                var top = Math.Min(firstRect.Top, lastRect.Top);
                var bottom = Math.Max(firstRect.Bottom, lastRect.Bottom);
                // Endpoint spacers reserve the padded line height. Stay within those line
                // bounds so top-of-document boxes retain their rounded corners unclipped.
                var bounds = new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
                if (bounds.Width > 0 && bounds.Height > 0 && bounds.IntersectsWith(viewport))
                    drawing.DrawRoundedRectangle(fill, border, bounds, CornerRadius, CornerRadius);
            }
            if (next is null || next.CompareTo(current) <= 0 || next.CompareTo(span.ContentEnd) >= 0) break;
            current = next;
        }
    }
}

/// <summary>A non-interactive layout spacer, never a second text document or text control.</summary>
internal sealed class InlineMessageSpacer : FrameworkElement
{
    internal InlineMessageSpacer(double width, double height)
    {
        Width = width;
        Height = height;
        IsHitTestVisible = false;
        Focusable = false;
        System.Windows.Automation.AutomationProperties.SetName(this, string.Empty);
    }

    public override string ToString() => string.Empty;
}
