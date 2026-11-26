using System.Windows;
using System.Windows.Controls;

namespace HarnessHub.Client.Controls;

public sealed record MetricValue(string Label, string Value);

/// <summary>The same two-column readout is used in hover tips and expanded metric lists.</summary>
public static class MetricReadout
{
    public static Grid Row(MetricValue item, bool expanded = false, string? colorKey = null)
    {
        var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        if (expanded) row.Width = 220;
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = expanded ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        var label = new TextBlock { Text = item.Label, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = expanded ? 110 : double.PositiveInfinity, TextWrapping = TextWrapping.Wrap };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
        var value = new TextBlock { Text = item.Value, TextAlignment = TextAlignment.Right, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        value.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        Grid.SetColumn(value, 1);
        if (colorKey is not null)
        {
            var caption = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var swatch = new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 0, 7, 0) };
            swatch.SetResourceReference(Border.BackgroundProperty, colorKey);
            label.SetResourceReference(TextBlock.ForegroundProperty, colorKey);
            caption.Children.Add(swatch);
            caption.Children.Add(label);
            row.Children.Add(caption);
        }
        else row.Children.Add(label);
        row.Children.Add(value);
        return row;
    }

    public static ToolTip Tip()
    {
        return new ToolTip { Content = Row(new("", "--")) };
    }

    public static void Update(ToolTip tip, MetricValue value)
    {
        if (Equals(tip.Tag, value)) return;
        tip.Tag = value;
        tip.Content = Row(value);
    }
}
