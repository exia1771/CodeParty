using System.Windows;

namespace HarnessHub.Client.Controls;

/// <summary>
/// The main window draws its own minimize / maximize / close buttons in the top-right corner instead of a title bar.
/// The window sets <see cref="InsetProperty"/> on whichever pane currently reaches that corner; the value inherits down
/// so the pane's header can keep a matching empty slot (bind a spacer's Width to it) and never sits under the buttons.
/// </summary>
public static class CaptionArea
{
    /// <summary>Width of the window's caption buttons, so headers can reserve exactly that much.</summary>
    public const double ButtonsWidth = 138;

    /// <summary>Height shared by the custom window buttons and the conversation title row.</summary>
    public const double ButtonsHeight = 34;

    public static readonly DependencyProperty InsetProperty = DependencyProperty.RegisterAttached(
        "Inset", typeof(double), typeof(CaptionArea),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.Inherits));

    public static double GetInset(DependencyObject element) => (double)element.GetValue(InsetProperty);

    public static void SetInset(DependencyObject element, double value) => element.SetValue(InsetProperty, value);
}
