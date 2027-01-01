using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;

namespace HarnessHub.Client.Views.Chat;

public partial class ConversationBranchesWindow
{
    private bool FormOpen => FormLayer.Content is BranchForm;

    private bool DismissForm()
    {
        if (FormLayer.Content is not BranchForm form) return false;
        form.Cancel();
        return true;
    }

    private void CancelForms() => (FormLayer.Content as BranchForm)?.Cancel(force: true);

    private async Task<bool> PresentAsync(BranchForm form)
    {
        if (FormOpen || !IsOpen) return false;
        var focus = Keyboard.FocusedElement as UIElement;
        FormLayer.Content = form;
        FormLayer.Visibility = Visibility.Visible;
        Workspace.IsEnabled = false;
        try { return await form.ShowAsync(); }
        finally
        {
            FormLayer.Visibility = Visibility.Collapsed;
            FormLayer.Content = null;
            Workspace.IsEnabled = true;
            if (Owner?.IsActive == true && focus is { IsVisible: true, IsEnabled: true } && IsAncestorOf(focus))
                focus.Focus();
        }
    }

    private async void ShowCreateForm()
    {
        if (!Model.CanCreate || FormOpen) return;
        var next = Model.Branches.Select(item => item.Ordinal).DefaultIfEmpty().Max() + 1;
        ConversationBranchItemViewModel? created = null;
        var form = new BranchForm(null, Loc.F("Branch.DefaultTitleFormat", next), async title =>
        {
            created = await Model.CreateForPreviewAsync(title);
            return created is not null ? null : Model.Error ?? Model.BlockedReason ?? Loc.T("Branch.0082");
        });
        if (await PresentAsync(form) && created is not null && IsOpen && Model.PreviewBranch == created)
            ShowPreview(created);
    }

    private void ShowRenameForm(ConversationBranchItemViewModel item)
    {
        if (!Model.CanChange || item.IsSaving || FormOpen) return;
        _ = PresentAsync(new BranchForm(item, item.Title, async title =>
        {
            if (!Model.Branches.Contains(item)) return Loc.T("Branch.0124");
            if (!Model.CanChange) return Model.BlockedReason ?? Loc.T("Branch.0082");
            await Model.RenameForPreviewAsync(item, title);
            return item.RenameError;
        }));
    }

    private Task<bool> AskDeleteAsync(ConfirmRequest request) => PresentAsync(new BranchForm(request));
}
