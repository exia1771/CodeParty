using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// The list's single combined filter surface: 涉及我 / 待确认 switches, content-type multi-select,
/// detail level and reset. It only drives <see cref="ChatListFilterViewModel"/>; the shell decides
/// where the panel is hosted.
/// </summary>
public partial class ChatListFilterPanel : UserControl
{
    public static readonly DependencyProperty FilterProperty = DependencyProperty.Register(
        nameof(Filter), typeof(ChatListFilterViewModel), typeof(ChatListFilterPanel), new PropertyMetadata(null));

    public ChatListFilterPanel()
    {
        InitializeComponent();
    }

    public ChatListFilterViewModel? Filter
    {
        get => (ChatListFilterViewModel?)GetValue(FilterProperty);
        set => SetValue(FilterProperty, value);
    }

    private void OnResetClick(object sender, RoutedEventArgs args) => Filter?.Clear();
}
