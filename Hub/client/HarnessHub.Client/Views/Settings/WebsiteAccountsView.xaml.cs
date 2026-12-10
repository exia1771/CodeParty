using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.KeyVault;

namespace HarnessHub.Client.Views.Settings;

public partial class WebsiteAccountsView : UserControl
{
    private KeyVaultWebsiteViewModel? model;

    public WebsiteAccountsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => AttachConfirm();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) model?.ClearSensitiveDraft();
        };
        Unloaded += (_, _) =>
        {
            model?.ClearSensitiveDraft();
            Detach();
        };
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        model?.ClearSensitiveDraft();
        Detach();
        model = args.NewValue as KeyVaultWebsiteViewModel;
        AttachConfirm();
    }

    private void AttachConfirm()
    {
        if (model is not null && model.ConfirmDelete is null)
        {
            model.ConfirmDelete = request => Shell.ConfirmWindow.AskAsync(Window.GetWindow(this), request);
        }
    }

    private void Detach()
    {
        model = null;
    }
}
