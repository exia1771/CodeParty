using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// Chooses the compact list row for each real timeline item type. A null result keeps the normal
/// implicit bubble/card template for anything the list does not know yet.
/// </summary>
public sealed class ChatListRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? MessageTemplate { get; set; }
    public DataTemplate? InteractionTemplate { get; set; }
    public DataTemplate? ApprovalRunTemplate { get; set; }
    public DataTemplate? TaskTemplate { get; set; }
    public DataTemplate? DecisionTemplate { get; set; }
    public DataTemplate? PhaseTemplate { get; set; }
    public DataTemplate? CollapsedPhaseTemplate { get; set; }
    public DataTemplate? BackgroundTemplate { get; set; }
    public DataTemplate? ActivityTemplate { get; set; }
    public DataTemplate? ActivityGroupTemplate { get; set; }
    public DataTemplate? SystemTemplate { get; set; }
    public DataTemplate? DayTemplate { get; set; }
    public DataTemplate? HistoryEdgeTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) => item switch
    {
        MessageItemViewModel => MessageTemplate,
        ApprovalRunViewModel => ApprovalRunTemplate,
        InteractionCardViewModel => InteractionTemplate,
        TaskCardViewModel => TaskTemplate,
        DecisionCardViewModel => DecisionTemplate,
        ChatListPhaseRowViewModel => PhaseTemplate,
        ChatListCollapsedPhaseViewModel => CollapsedPhaseTemplate,
        ChatListBackgroundRowViewModel => BackgroundTemplate,
        ChatListActivityRowViewModel => ActivityTemplate,
        ChatListActivityGroupViewModel => ActivityGroupTemplate,
        SystemEventViewModel => SystemTemplate,
        DayDividerViewModel => DayTemplate,
        HistoryEdgeViewModel => HistoryEdgeTemplate,
        _ => null
    };
}

/// <summary>Shows the @me chip only when the body really mentions the user's call name.</summary>
public sealed class MentionsSelfVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length >= 2 && values[0] is string text && MentionText.MentionsSelf(text, values[1] as string)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Shows the "涉及我" mark using the list filter's own rule, so the mark and the filter never disagree:
/// @me, a reply to one of my messages, or a card waiting on me.
/// </summary>
public sealed class InvolvesSelfVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length >= 2 && values[0] is { } item && values[1] is ChatListFilterViewModel filter && filter.Involves(item)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>True to Visible; used for the small right-column pieces that only some rows carry.</summary>
public sealed class TrueToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// True when the row is narrower than the converter parameter (DIP). Used to reduce gutters and quote width in narrow windows.
/// </summary>
public sealed class NarrowRowConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double width && width > 0
        && double.TryParse(parameter as string, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold)
        && width < threshold;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Mute the identity color while keeping small white initials readable.</summary>
public sealed class TimelineAvatarBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not Color source || SystemParameters.HighContrast) return SystemColors.WindowBrush;
        // Normalize linear luminance to 0.18 (white contrast > 4.5:1), retaining the hue.
        var light = .2126f * source.ScR + .7152f * source.ScG + .0722f * source.ScB;
        var scale = Math.Min(.72f, .18f / Math.Max(.18f, light));
        float Tone(float channel) => .18f + scale * (channel - light);
        var result = new SolidColorBrush(Color.FromScRgb(1, Tone(source.ScR), Tone(source.ScG), Tone(source.ScB)));
        result.Freeze();
        return result;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
