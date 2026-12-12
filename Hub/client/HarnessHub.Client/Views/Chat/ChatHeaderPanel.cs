using System.Windows;
using System.Windows.Controls;

namespace HarnessHub.Client.Views.Chat;

/// <summary>Keep the tabs centered on the conversation, moving actions above them when space is tight.</summary>
public sealed class ChatHeaderPanel : Panel
{
    private const double CompactWidth = 480;
    private const double Gap = 12;

    private UIElement Tabs => InternalChildren[0];
    private UIElement Actions => InternalChildren[1];

    private bool StackRows(double width) =>
        width <= CompactWidth || width < Tabs.DesiredSize.Width + 2 * (Actions.DesiredSize.Width + Gap);

    protected override Size MeasureOverride(Size availableSize)
    {
        Tabs.Measure(availableSize);
        Actions.Measure(availableSize);
        var tabs = Tabs.DesiredSize;
        var actions = Actions.DesiredSize;
        return StackRows(availableSize.Width)
            ? new Size(Math.Max(tabs.Width, actions.Width), tabs.Height + actions.Height)
            : new Size(tabs.Width + 2 * (actions.Width + Gap), Math.Max(tabs.Height, actions.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var tabs = Tabs.DesiredSize;
        var actions = Actions.DesiredSize;
        var top = StackRows(finalSize.Width) ? actions.Height : finalSize.Height - tabs.Height;
        Tabs.Arrange(new Rect((finalSize.Width - tabs.Width) / 2, top, tabs.Width, tabs.Height));
        Actions.Arrange(new Rect(finalSize.Width - actions.Width, 0, actions.Width, actions.Height));
        return finalSize;
    }
}
