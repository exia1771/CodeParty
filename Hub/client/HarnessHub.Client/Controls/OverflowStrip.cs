using System.Windows;
using System.Windows.Controls;

namespace HarnessHub.Client.Controls;

/// <summary>
/// A single row that shows as many children as fit. When some do not fit it keeps
/// <see cref="ReservedWidth"/> free at the right end for an overlaid "show all" button and
/// reports how many children it hid. Hidden children are set to Visibility.Hidden, so Tab and
/// UI Automation skip them; the "show all" list stays the way to reach them.
/// </summary>
public sealed class OverflowStrip : Panel
{
    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(OverflowStrip), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty ReservedWidthProperty = DependencyProperty.Register(
        nameof(ReservedWidth), typeof(double), typeof(OverflowStrip), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    /// <summary>Also set on the owning ItemsControl, so a sibling "show all" button can bind to it.</summary>
    private static readonly DependencyPropertyKey HiddenCountKey = DependencyProperty.RegisterAttachedReadOnly(
        "HiddenCount", typeof(int), typeof(OverflowStrip), new FrameworkPropertyMetadata(0));
    public static readonly DependencyProperty HiddenCountProperty = HiddenCountKey.DependencyProperty;

    private int shown;

    public double Spacing { get => (double)GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }
    public double ReservedWidth { get => (double)GetValue(ReservedWidthProperty); set => SetValue(ReservedWidthProperty, value); }
    public int HiddenCount => (int)GetValue(HiddenCountProperty);
    public static int GetHiddenCount(DependencyObject element) => (int)element.GetValue(HiddenCountProperty);

    protected override Size MeasureOverride(Size availableSize)
    {
        var children = InternalChildren;
        var height = 0d;
        var total = 0d;
        foreach (UIElement child in children)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
            total += child.DesiredSize.Width;
        }
        total += Spacing * Math.Max(0, children.Count - 1);

        var limit = availableSize.Width;
        if (double.IsInfinity(limit) || total <= limit)
        {
            shown = children.Count;
        }
        else
        {
            var budget = limit - ReservedWidth;
            var used = 0d;
            shown = 0;
            foreach (UIElement child in children)
            {
                var next = used + (shown > 0 ? Spacing : 0) + child.DesiredSize.Width;
                if (next > budget) break;
                used = next;
                shown++;
            }
        }

        SetValue(HiddenCountKey, children.Count - shown);
        if (ItemsControl.GetItemsOwner(this) is { } owner && GetHiddenCount(owner) != children.Count - shown)
            owner.SetValue(HiddenCountKey, children.Count - shown);
        var width = shown == children.Count ? total : limit;
        return new Size(Math.Max(0, width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0d;
        for (var index = 0; index < InternalChildren.Count; index++)
        {
            var child = InternalChildren[index];
            if (index < shown)
            {
                if (child.Visibility == Visibility.Hidden) child.SetCurrentValue(VisibilityProperty, Visibility.Visible);
                child.Arrange(new Rect(x, (finalSize.Height - child.DesiredSize.Height) / 2, child.DesiredSize.Width, child.DesiredSize.Height));
                x += child.DesiredSize.Width + Spacing;
            }
            else
            {
                if (child.Visibility == Visibility.Visible) child.SetCurrentValue(VisibilityProperty, Visibility.Hidden);
                child.Arrange(new Rect(0, 0, 0, 0));
            }
        }
        return finalSize;
    }
}
