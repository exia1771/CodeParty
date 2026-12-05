using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Behaviors;

public static partial class RichText
{
    /// <summary>
    /// A code block: a header with the author's language word and a copy button, then the
    /// code as selectable runs colored by the lexical highlighter. Long code stays folded to
    /// six lines until expanded; copying always takes the complete original source.
    /// </summary>
    private static Paragraph AddCode(BlockCollection blocks, string source, int key, MarkdownRender markdown,
        string? info = null, string? label = null)
    {
        var lines = source.Split('\n');
        var themeOwner = SelectableMessage.CurrentThemeTarget;
        blocks.Add(CodeHeader(label ?? CodeHighlighter.Label(info), source, Loc.T("Chat.0021")));
        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 7), Padding = new Thickness(8, 6, 8, 8), FontSize = 13, LineHeight = 19 };
        SetThemeResource(paragraph, TextElement.FontFamilyProperty, "Font.Code");
        SetThemeResource(paragraph, TextElement.ForegroundProperty, "Brush.Text");
        SetThemeResource(paragraph, TextElement.BackgroundProperty, "Brush.Surface.Sunken");
        var longCode = lines.Length > 6;
        void UpdateCode()
        {
            using var _ = SelectableMessage.UseThemeTarget(themeOwner);
            paragraph.Inlines.Clear();
            AppendHighlighted(paragraph.Inlines, longCode && !markdown.ExpandedCode.Contains(key) ? string.Join('\n', lines.Take(6)) : source, info);
        }
        UpdateCode();
        blocks.Add(paragraph);
        if (!longCode) return paragraph;
        var button = new Button { HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(7, 2, 7, 2) };
        button.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
        void UpdateButton()
        {
            var text = markdown.ExpandedCode.Contains(key) ? Loc.T("Chat.0022") : Loc.F("Chat.0023", lines.Length);
            button.Content = text;
            AutomationProperties.SetName(button, text);
        }
        UpdateButton();
        button.Click += (_, _) =>
        {
            if (!markdown.ExpandedCode.Add(key)) markdown.ExpandedCode.Remove(key);
            UpdateCode();
            UpdateButton();
        };
        blocks.Add(new BlockUIContainer(button) { Margin = new Thickness(0, 0, 0, 8) });
        return paragraph;
    }

    /// <summary>Plain runs for unknown languages; known languages get per-token palette colors.</summary>
    private static void AppendHighlighted(InlineCollection inlines, string text, string? info)
    {
        var position = 0;
        if (CodeHighlighter.Normalize(info) is not null)
        {
            foreach (var token in CodeHighlighter.Tokenize(text, info))
            {
                if (token.Start < position || token.Length <= 0) continue;
                if (token.Start > position) inlines.Add(new Run(text[position..token.Start]));
                var run = new Run(text.Substring(token.Start, token.Length));
                SetThemeResource(run, TextElement.ForegroundProperty, CodeBrushKey(token.Kind));
                if (token.Kind == CodeTokenKind.Comment) run.FontStyle = FontStyles.Italic;
                inlines.Add(run);
                position = token.Start + token.Length;
            }
        }
        if (position < text.Length || inlines.Count == 0) inlines.Add(new Run(text[position..]));
    }

    internal static string CodeBrushKey(CodeTokenKind kind) => "Brush.Code." + kind;

    private static BlockUIContainer CodeHeader(string label, string source, string automationName)
    {
        var title = new TextBlock
        {
            Text = label, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0)
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
        title.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Code");
        var copy = new Button { Content = Loc.T("Chat.0024"), Padding = new Thickness(8, 1, 8, 1), FontSize = 12 };
        copy.SetResourceReference(FrameworkElement.StyleProperty, "GhostButton");
        AutomationProperties.SetName(copy, automationName);
        AutomationProperties.SetHelpText(copy, Loc.T("Chat.0025"));
        DispatcherTimer? reset = null;
        copy.Click += (_, _) =>
        {
            var copied = Presentation.ClipboardText.TrySet(source);
            copy.Content = copied ? Loc.T("Chat.0026") : Loc.T("Chat.0027");
            AutomationProperties.SetHelpText(copy, copied ? Loc.T("Chat.0028") : Presentation.ClipboardText.BusyMessage);
            reset?.Stop();
            reset = new DispatcherTimer(TimeSpan.FromSeconds(1.6), DispatcherPriority.Background, (_, _) =>
            {
                reset?.Stop();
                copy.Content = Loc.T("Chat.0024");
                AutomationProperties.SetHelpText(copy, Loc.T("Chat.0025"));
            }, copy.Dispatcher);
        };
        DockPanel.SetDock(copy, Dock.Right);
        var row = new DockPanel { LastChildFill = true };
        row.Children.Add(copy);
        row.Children.Add(title);
        var header = new Border { Child = row, Padding = new Thickness(8, 2, 3, 2), BorderThickness = new Thickness(0, 0, 0, 1) };
        header.SetResourceReference(Border.BackgroundProperty, "Brush.Surface.Sunken");
        header.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        return new BlockUIContainer(header) { Margin = new Thickness(0, 3, 0, 0) };
    }
}
