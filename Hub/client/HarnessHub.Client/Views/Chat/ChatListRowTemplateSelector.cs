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
    public DataTemplate? BackgroundTemplate { get; set; }
    public DataTemplate? ActivityTemplate { get; set; }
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
        ChatListBackgroundRowViewModel => BackgroundTemplate,
        ChatListActivityRowViewModel => ActivityTemplate,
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
