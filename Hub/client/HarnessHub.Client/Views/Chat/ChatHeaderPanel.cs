using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.Controls;

namespace HarnessHub.Client.Views.Chat;

/// <summary>Center the left title over the full header height. Tabs stay centered on the conversation.</summary>
public sealed class ChatHeaderPanel : Panel
{
    private const double CompactWidth = 480;
    private const double Gap = 12;
    private const double CaptionSpace = CaptionArea.ButtonsHeight + 2;
    private const double MinimumHeading = 128; // Includes the 16 DIP leading margin.

    private UIElement Heading => InternalChildren[0];
    private UIElement Tabs => InternalChildren[1];
    private UIElement Actions => InternalChildren[2];

    private bool StackRows(double width) =>
        width <= CompactWidth || width < Tabs.DesiredSize.Width + 2 * (Actions.DesiredSize.Width + Gap);

    private double HeadingWidth(double width)
    {
        // Stacked tabs are below the title, so only the right-hand actions constrain its width.
        var right = StackRows(width) ? width - Actions.DesiredSize.Width : (width - Tabs.DesiredSize.Width) / 2;
        return Math.Max(0, right - Gap);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Tabs.Measure(availableSize);
        Actions.Measure(new Size(Math.Max(0, availableSize.Width - MinimumHeading - Gap), availableSize.Height));
        Heading.Measure(new Size(HeadingWidth(availableSize.Width), availableSize.Height));
        var tabs = Tabs.DesiredSize;
        var actions = Actions.DesiredSize;
        var stacked = StackRows(availableSize.Width);
        var width = stacked
            ? Math.Max(tabs.Width, Heading.DesiredSize.Width + Gap + actions.Width)
            : tabs.Width + 2 * (Math.Max(Heading.DesiredSize.Width, actions.Width) + Gap);
        var height = CaptionSpace + (stacked ? tabs.Height + actions.Height : Math.Max(tabs.Height, actions.Height));
        return new Size(width, Math.Max(height, Heading.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var tabs = Tabs.DesiredSize;
        var actions = Actions.DesiredSize;
        Heading.Arrange(new Rect(0, 0, HeadingWidth(finalSize.Width), finalSize.Height));
        Tabs.Arrange(new Rect((finalSize.Width - tabs.Width) / 2, finalSize.Height - tabs.Height, tabs.Width, tabs.Height));
        Actions.Arrange(new Rect(finalSize.Width - actions.Width, CaptionSpace, actions.Width, actions.Height));
        return finalSize;
    }
}
