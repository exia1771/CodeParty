using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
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
/// True when the row is narrower than the converter parameter (DIP). The compact confirm row uses it to move
/// its real actions below the text instead of squeezing the title and the explanation into a thin column.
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

/// <summary>
/// A pending confirm card is shown as one compact horizontal row with its real approve/decline actions.
/// Anything else (choices, text, tool approvals, multi-step) keeps the full card and expands on demand.
/// A Markdown explanation is not flattened into the compact row: that card keeps its original rendering.
/// </summary>
public sealed class SimpleConfirmVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var pending = values.Length >= 1 && values[0] is true;
        var confirm = values.Length >= 2 && values[1] is true;
        // 第三路是可选的：正文是 Markdown 时不走紧凑行，说明不被降级成纯文本。
        var markdown = values.Length >= 3 && values[2] is true;
        var compact = pending && confirm && !markdown;
        var invert = string.Equals(parameter as string, "invert", StringComparison.OrdinalIgnoreCase);
        return compact ^ invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
