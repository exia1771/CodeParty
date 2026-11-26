using System.Windows;
using System.Windows.Media;

namespace HarnessHub.Client.Behaviors;

/// <summary>
/// Marks parts of a left-rail row that act on their own (row actions, the branch tree): a press inside them must not also
/// run the row's “open this conversation” click (2026-11-10 一期 branch tree).
/// </summary>
public static class RailTree
{
    public static readonly DependencyProperty IsActionProperty = DependencyProperty.RegisterAttached(
        "IsAction", typeof(bool), typeof(RailTree), new PropertyMetadata(false));

    public static bool GetIsAction(DependencyObject element) => (bool)element.GetValue(IsActionProperty);

    public static void SetIsAction(DependencyObject element, bool value) => element.SetValue(IsActionProperty, value);

    /// <summary>True when <paramref name="source"/> sits inside a marked part below <paramref name="root"/>.</summary>
    public static bool IsInsideAction(DependencyObject? source, DependencyObject root)
    {
        for (var node = source; node is not null && !ReferenceEquals(node, root); node = Parent(node))
        {
            if (GetIsAction(node)) return true;
        }
        return false;
    }

    private static DependencyObject? Parent(DependencyObject node) =>
        node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
}
