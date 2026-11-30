using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels.KeyVault;

namespace HarnessHub.Client.Views.Settings;

public partial class KeyVaultView : UserControl
{
    private KeyVaultViewModel? model;

    public KeyVaultView()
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
        model = args.NewValue as KeyVaultViewModel;
    }

    private void Detach()
    {
        model = null;
    }
}
