using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// <c>behaviors:CommandHighlight.Text="{Binding ActionSummary}"</c> on a TextBlock: shows the command with dangerous fragments
/// (<see cref="DangerousCommand"/>) on a soft red background, bold and underlined — shape plus color, so it still reads in high
/// contrast where the background brushes become system colors.
/// </summary>
public static class CommandHighlight
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(CommandHighlight), new PropertyMetadata(null, OnTextChanged));

    public static string? GetText(DependencyObject element) => (string?)element.GetValue(TextProperty);

    public static void SetText(DependencyObject element, string? value) => element.SetValue(TextProperty, value);

    private static void OnTextChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not TextBlock block) return;
        block.Inlines.Clear();
        var text = args.NewValue as string ?? string.Empty;
        var position = 0;
        foreach (var hit in DangerousCommand.Find(text))
        {
            if (hit.Start > position) block.Inlines.Add(new Run(text[position..hit.Start]));
            var danger = new Run(text.Substring(hit.Start, hit.Length)) { FontWeight = FontWeights.Bold, TextDecorations = TextDecorations.Underline, ToolTip = hit.Reason };
            danger.SetResourceReference(TextElement.BackgroundProperty, "Brush.DangerSoft");
            danger.SetResourceReference(TextElement.ForegroundProperty, "Brush.Danger");
            block.Inlines.Add(danger);
            position = hit.Start + hit.Length;
        }
        if (position < text.Length) block.Inlines.Add(new Run(text[position..]));
    }
}
