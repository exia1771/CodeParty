using System.Windows;
using System.Windows.Controls;

namespace HarnessHub.Client.Controls;

/// <summary>
/// Shows its first child (the full form, e.g. “Step 3 of 8”) when it fits with <see cref="Reserve"/> to spare, else its second child
/// (the short form, “Step 3”). 2026-11-07 user: “药丸里如果 harness 正在任务中显示 Step 1 of 8 这类字样，如果挤，直接显示 Step 1”.
/// Decided from the width offered, never from what is shown now, so a short form does not stick once there is room again: asked
/// with unlimited width (a parent probing), it always reports the full form. The hidden child is arranged empty.
/// </summary>
public sealed class FitChoicePanel : Panel
{
    public static readonly DependencyProperty ReserveProperty = DependencyProperty.Register(nameof(Reserve), typeof(double), typeof(FitChoicePanel),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>Width that must stay free after the full form (for the content that follows it in the same line).</summary>
    public double Reserve
    {
        get => (double)GetValue(ReserveProperty);
        set => SetValue(ReserveProperty, value);
    }

    /// <summary>0 = the full form is shown, 1 = the short one.</summary>
    public int Chosen { get; private set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (InternalChildren.Count == 0) return default;
        var full = InternalChildren[0];
        full.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        Chosen = InternalChildren.Count > 1 && !double.IsInfinity(availableSize.Width) && full.DesiredSize.Width + Reserve > availableSize.Width ? 1 : 0;
        for (var index = 1; index < InternalChildren.Count; index++) InternalChildren[index].Measure(availableSize);
        if (Chosen == 0) full.Measure(availableSize);
        return InternalChildren[Chosen].DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        for (var index = 0; index < InternalChildren.Count; index++)
            InternalChildren[index].Arrange(index == Chosen ? new Rect(finalSize) : new Rect(-finalSize.Width - 10_000, 0, 0, 0));
        return finalSize;
    }

    /// <summary>Only the chosen form draws: the other one is arranged outside the clipped bounds.</summary>
    public FitChoicePanel() => ClipToBounds = true;
}
