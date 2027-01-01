using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using HarnessHub.Client.ViewModels;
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
    public DataTemplate? ThoughtTemplate { get; set; }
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
        ChatListThoughtRowViewModel => ThoughtTemplate,
        ChatListActivityGroupViewModel => ActivityGroupTemplate,
        SystemEventViewModel => SystemTemplate,
        DayDividerViewModel => DayTemplate,
        HistoryEdgeViewModel => HistoryEdgeTemplate,
        _ => null
    };
}

/// <summary>Keep the stored author for history, but use the viewed branch's member for the live card.</summary>
public sealed class MessageHoverMemberConverter : IMultiValueConverter
{
    public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values[0] is not MessageItemViewModel { Author: { } author }) return null;
        return values[1] is GroupViewModel group ? group.ResolveCurrentMember(author) : author;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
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
        values.Length >= 2 && values[0] is { } item && values[1] is ChatListFilterViewModel filter
            && (item is ChatListActivityGroupViewModel group ? group.Items.Any(filter.Involves) : filter.Involves(item))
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
