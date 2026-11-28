using System.ComponentModel;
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

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel) OwnedWindowFocus.ReturnToOwner(this);
    }

    public static void Open(ConversationExtensionsViewModel model, Window? owner)
    {
        if (Windows.TryGetValue(model, out var current))
        {
            OwnedWindowFocus.ActivateAndFocus(current, owner);
            return;
        }
        var window = new ConversationExtensionsWindow(model);
        if (owner is { IsLoaded: true })
        {
            window.Owner = owner;
            window.ShowActivated = owner.ShowActivated;
        }
        Windows.Add(model, window);
        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, owner);
    }
}
