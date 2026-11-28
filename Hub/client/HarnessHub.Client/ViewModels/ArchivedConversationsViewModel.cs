using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Queries;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// "全部设置 → 已删除": groups the user deleted. Deleting only archives them, so their messages and
/// history are still on this computer and 恢复 brings them back to the lists. A deleted friend's direct
/// chat is archived with them and cannot come back on its own, so it is not listed.
/// </summary>
public sealed class ArchivedConversationsViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly Func<Task<Guid?>> resolveTeam;
    private bool isLoading;
    private string? error;

    public ArchivedConversationsViewModel(ServiceGateway gateway, Func<Task<Guid?>> resolveTeam)
    {
        this.gateway = gateway;
        this.resolveTeam = resolveTeam;
        RestoreCommand = new RelayCommand(
            parameter => _ = RestoreAsync((ArchivedConversation)parameter!),
            parameter => parameter is ArchivedConversation { IsBusy: false });
    }

    public ObservableCollection<ArchivedConversation> Items { get; } = [];

    public bool IsLoading
    {
        get => isLoading;
        private set => SetProperty(ref isLoading, value);
    }

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    public bool IsEmpty => !IsLoading && Error is null && Items.Count == 0;

    public ICommand RestoreCommand { get; }

    /// <summary>Called after a restore so the shell reloads its lists and opens the conversation.</summary>
    public Func<Guid, Task>? Restored { get; set; }

    public async Task LoadAsync()
    {
        IsLoading = true;
        Error = null;
        try
        {
            var items = await resolveTeam() is { } teamId
                ? (await gateway.AdminAsync(admin => admin.GetArchivedProjectsAsync(teamId))).Projects
                : [];
            Items.Clear();
            foreach (var project in items.Where(project => project.ConversationKind != ConversationKinds.Direct))
            {
                Items.Add(new ArchivedConversation(project));
            }
        }
        catch (Exception exception)
        {
            Error = UiError.From(exception).Message;
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    private async Task RestoreAsync(ArchivedConversation item)
    {
        item.IsBusy = true;
        item.Error = null;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            await gateway.AdminAsync(admin => admin.RestoreProjectAsync(
                item.ProjectId,
                new CommandOptions { IdempotencyKey = $"restore-{item.Key}" }));
            Items.Remove(item);
            OnPropertyChanged(nameof(IsEmpty));
            if (Restored is not null)
            {
                await Restored(item.ProjectId);
            }
        }
        catch (Exception exception)
        {
            item.Error = UiError.From(exception).Message;
        }
        finally
        {
            item.IsBusy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }
}

/// <summary>One deleted group or direct chat as the restore list shows it.</summary>
public sealed class ArchivedConversation(ProjectView project) : ObservableObject
{
    private bool isBusy;
    private string? error;

    public Guid ProjectId { get; } = project.ProjectId;

    public string Name { get; } = project.Name;

    public bool IsDirect { get; } = project.ConversationKind == ConversationKinds.Direct;

    public string KindText => IsDirect ? Loc.T("Ui.0153") : Loc.T("Ui.0154");

    public string ArchivedText { get; } = project.ArchivedAt is { } at
        ? Loc.F("Ui.0155", at.ToLocalTime().ToString(Loc.T("Usage.0048"), CultureInfo.InvariantCulture))
        : Loc.T("Ui.0156");

    /// <summary>One key per listed item, so a retried restore replays instead of running twice.</summary>
    public string Key { get; } = Guid.NewGuid().ToString("N");

    public string AccessibleName => $"{KindText}，{Name}，{ArchivedText}";

    public bool IsBusy
    {
        get => isBusy;
        set => SetProperty(ref isBusy, value);
    }

    public string? Error
    {
        get => error;
        set => SetProperty(ref error, value);
    }
}
