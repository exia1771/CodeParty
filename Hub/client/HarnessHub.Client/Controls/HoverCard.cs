using System.Windows;

namespace HarnessHub.Client.Controls;

/// <summary>
/// Settings for the shared avatar hover cards (<c>Themes/HoverCards.xaml</c>). <see cref="HintProperty"/> is
/// inherited: set it on the ToolTip and the friend runtime section shows it under its facts, so the chat can
/// say "点头像查看完整详情" while places where clicking does something else leave it unset.
/// </summary>
public static class HoverCard
{
    public static readonly DependencyProperty HintProperty = DependencyProperty.RegisterAttached(
        "Hint", typeof(string), typeof(HoverCard), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    public static string? GetHint(DependencyObject element) => (string?)element.GetValue(HintProperty);

    public static void SetHint(DependencyObject element, string? value) => element.SetValue(HintProperty, value);
}
