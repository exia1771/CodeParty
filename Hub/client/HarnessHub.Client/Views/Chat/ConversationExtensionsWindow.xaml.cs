using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.ViewModels;

namespace HarnessHub.Client.Views.Chat;

public partial class ConversationExtensionsWindow : Window
{
    private static readonly Dictionary<ConversationExtensionsViewModel, ConversationExtensionsWindow> Windows = [];
    public ConversationExtensionsWindow(ConversationExtensionsViewModel model)
    {
        InitializeComponent(); DataContext = model;
        Loaded += async (_, _) => await model.OpenAsync();
        Closed += (_, _) => { model.Close(); Windows.Remove(model); };
        PreviewKeyDown += (_, args) => { if (args.Key == Key.Escape) { args.Handled = true; Close(); } };
    }
    public static void Open(ConversationExtensionsViewModel model, Window? owner)
    {
        if (Windows.TryGetValue(model, out var current)) { if (current.WindowState == WindowState.Minimized) current.WindowState = WindowState.Normal; current.Activate(); return; }
        var window = new ConversationExtensionsWindow(model) { Owner = owner };
        Windows.Add(model, window); window.Show();
    }
}
