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
    }

    private void Detach()
    {
        model = null;
    }
}
