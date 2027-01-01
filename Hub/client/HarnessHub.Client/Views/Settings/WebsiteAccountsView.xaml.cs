using System.Windows;
using System.Windows.Controls;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.KeyVault;
using HarnessHub.Client.Views.Chat;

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
        if (IsLoaded) AttachConfirm();
    }

    private void AttachConfirm()
    {
        model = DataContext as KeyVaultWebsiteViewModel;
        if (model is not null) model.ConfirmDelete ??= AskDeleteAsync;
    }

    private Task<bool> AskDeleteAsync(ConfirmRequest request) =>
        BranchForm.AskDeleteAsync(Window.GetWindow(this), request);

    private void Detach()
    {
        if (model is not null && model.ConfirmDelete == AskDeleteAsync) model.ConfirmDelete = null;
        model = null;
    }
}
