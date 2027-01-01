using System.Windows;
using System.Windows.Controls;

namespace HarnessHub.Client.Views.Chat;

/// <summary>The member panel and friend details share the live row and its metric buttons.</summary>
public partial class MemberActivityView : UserControl
{
    public MemberActivityView() => InitializeComponent();

    public event RoutedEventHandler StepClick
    {
        add => StepButton.Click += value;
        remove => StepButton.Click -= value;
    }

    public event RoutedEventHandler ActivityClick
    {
        add => CurrentSummaryButton.Click += value;
        remove => CurrentSummaryButton.Click -= value;
    }

    internal void UseDetailLayout()
    {
        // The large avatar already has a name. Leave room for the full task on narrow cards.
        OverflowName.Visibility = Visibility.Collapsed;
        StepButton.Margin = new Thickness(-4, 0, 0, 0);
        StepNameText.TextWrapping = TextWrapping.Wrap;
        OverflowStateFallback.Margin = new Thickness(0);
    }
}
