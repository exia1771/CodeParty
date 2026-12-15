using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.Controls;

namespace HarnessHub.Client.Views.Chat;

/// <summary>Centers the left title over the full header height while keeping right-hand actions clear of the window caption buttons.</summary>
public sealed class ChatHeaderPanel : Panel
{
    private const double Gap = 12;
    private const double CaptionSpace = CaptionArea.ButtonsHeight + 2;
    private const double MinimumHeading = 128; // Includes the 16 DIP leading margin.

    private UIElement? Heading => InternalChildren.Count > 0 ? InternalChildren[0] : null;
    private UIElement? Actions => InternalChildren.Count > 1 ? InternalChildren[1] : null;

    private double HeadingWidth(double width)
    {
        var actionsWidth = Actions?.DesiredSize.Width ?? 0;
        var reservedRight = Math.Max(actionsWidth, CaptionArea.ButtonsWidth);
        return Math.Max(0, width - reservedRight - Gap);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var actions = Actions;
        var heading = Heading;
        actions?.Measure(new Size(Math.Max(0, availableSize.Width - MinimumHeading - Gap), availableSize.Height));
        heading?.Measure(new Size(HeadingWidth(availableSize.Width), availableSize.Height));

        var actionsSize = actions?.DesiredSize ?? default;
        var headingSize = heading?.DesiredSize ?? default;
        var reservedRight = Math.Max(actionsSize.Width, CaptionArea.ButtonsWidth);
        var width = double.IsInfinity(availableSize.Width)
            ? headingSize.Width + Gap + reservedRight
            : Math.Min(availableSize.Width, Math.Max(headingSize.Width + Gap + reservedRight, actionsSize.Width));
        var height = Math.Max(CaptionSpace + actionsSize.Height, headingSize.Height);
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var heading = Heading;
        var actions = Actions;
        heading?.Arrange(new Rect(0, 0, HeadingWidth(finalSize.Width), finalSize.Height));
        if (actions is not null)
        {
            var actionsSize = actions.DesiredSize;
            actions.Arrange(new Rect(Math.Max(0, finalSize.Width - actionsSize.Width), CaptionSpace, actionsSize.Width, actionsSize.Height));
        }
        return finalSize;
    }
}
