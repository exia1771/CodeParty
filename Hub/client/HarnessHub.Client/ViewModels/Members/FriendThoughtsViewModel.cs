using System.ComponentModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// The friend profile's activity thought preference (acp-participation §15.3) and clearing what
/// is stored. The switch shows the service's value; a save sends only the switch with the version last
/// read, and a version conflict re-reads and asks the user to switch again (never re-sent on its own).
/// </summary>
public sealed class FriendThoughtsViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly Func<Task> reload;
    private readonly Action<Guid> cleared;
    private MemberViewModel? friend;
    private bool? pending;
    private bool isBusy;
    private bool isConfirmingClear;
    private string? status;
    private string? error;
    private string clearKey = Guid.NewGuid().ToString("N");

    /// <param name="reload">Re-reads the friends (and the open conversation) so versions and switches are current.</param>
    /// <param name="cleared">Releases any historical message thought view models still on screen.</param>
    public FriendThoughtsViewModel(ServiceGateway gateway, Func<Task> reload, Action<Guid> cleared)
    {
        this.gateway = gateway;
        this.reload = reload;
        this.cleared = cleared;
        StartClearCommand = new RelayCommand(() =>
        {
            Error = null;
            Status = null;
            IsConfirmingClear = true;
        }, () => IsAvailable && !IsBusy);
        CancelClearCommand = new RelayCommand(() => IsConfirmingClear = false);
        ConfirmClearCommand = new RelayCommand(() => _ = ClearAsync(), () => IsAvailable && !IsBusy);
    }

    /// <summary>The friend shown in the profile; switching friends drops any half-finished confirmation and messages.</summary>
    public MemberViewModel? Friend
    {
        get => friend;
        set
        {
            if (ReferenceEquals(friend, value))
            {
                return;
            }

            if (friend is not null)
            {
                friend.PropertyChanged -= OnFriendChanged;
            }

            friend = value;
            if (friend is not null)
            {
                friend.PropertyChanged += OnFriendChanged;
            }

            pending = null;
            IsConfirmingClear = false;
            Status = null;
            Error = null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsAvailable));
            OnPropertyChanged(nameof(ShowThoughts));
        }
    }

    /// <summary>A service-backed friend (demo friends have no switch).</summary>
    public bool IsAvailable => Friend is { AgentId: not null, Version: > 0 };

    /// <summary>Bound two-way to the switch; a change saves right away.</summary>
    public bool ShowThoughts
    {
        get => pending ?? Friend?.ShowThoughts ?? true;
        set
        {
            if (value != ShowThoughts && !IsBusy)
            {
                _ = SaveAsync(value);
            }
        }
    }

    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            if (SetProperty(ref isBusy, value))
            {
                OnPropertyChanged(nameof(CanEdit));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool CanEdit => IsAvailable && !IsBusy;

    public bool IsConfirmingClear
    {
        get => isConfirmingClear;
        private set => SetProperty(ref isConfirmingClear, value);
    }

    /// <summary>What just happened, read out politely.</summary>
    public string? Status
    {
        get => status;
        private set => SetProperty(ref status, value);
    }

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    public ICommand StartClearCommand { get; }

    public ICommand CancelClearCommand { get; }

    public ICommand ConfirmClearCommand { get; }

    private void OnFriendChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is null or "" or nameof(MemberViewModel.ShowThoughts) or nameof(MemberViewModel.Version))
        {
            OnPropertyChanged(nameof(ShowThoughts));
            OnPropertyChanged(nameof(IsAvailable));
            OnPropertyChanged(nameof(CanEdit));
        }
    }

    // Suppress immediately on switch-off, but never enable display before the service confirms it.
    internal event Action<Guid, bool?, bool>? DisplayPreferenceChanged;

    private async Task SaveAsync(bool value)
    {
        if (Friend is not { AgentId: { } agentId, Version: { } version and > 0 } target)
        {
            return;
        }

        if (!value) DisplayPreferenceChanged?.Invoke(agentId, null, true);
        var saved = false;
        pending = value;
        IsBusy = true;
        Status = null;
        Error = null;
        OnPropertyChanged(nameof(ShowThoughts));
        try
        {
            var result = await gateway.AdminAsync(admin => admin.UpdateAgentAsync(
                agentId,
                new UpdateAgentCommand { ExpectedVersion = version, ShowThoughts = value },
                new CommandOptions { IdempotencyKey = $"friend-thoughts-{agentId:N}-v{version}-{(value ? "on" : "off")}" }));
            target.SetShowThoughts(result.Data.ShowThoughts);
            saved = true;
            DisplayPreferenceChanged?.Invoke(agentId, result.Data.ShowThoughts, false);
            Status = result.Data.ShowThoughts
                ? Loc.T("Member.0268")
                : Loc.T("Member.0269");
            await reload();
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.VersionConflict)
        {
            // Someone saved first: show the latest value and let the user decide again.
            await reload();
            Error = Loc.T("Member.0270");
        }
        catch (Exception exception)
        {
            Error = UiError.From(exception).Message;
        }
        finally
        {
            if (!value && !saved) DisplayPreferenceChanged?.Invoke(agentId, null, false);
            pending = null;
            IsBusy = false;
            OnPropertyChanged(nameof(ShowThoughts));
        }
    }

    private async Task ClearAsync()
    {
        if (Friend is not { AgentId: { } agentId })
        {
            return;
        }

        IsBusy = true;
        Status = null;
        Error = null;
        try
        {
            var key = clearKey;
            await gateway.AdminAsync(admin => admin.ClearAgentThoughtsAsync(agentId, new CommandOptions { IdempotencyKey = $"friend-thoughts-clear-{key}" }));
            clearKey = Guid.NewGuid().ToString("N");
            IsConfirmingClear = false;
            cleared(agentId);
            Status = Loc.T("Member.0271");
        }
        catch (Exception exception)
        {
            // The same key is kept, so trying again replays rather than repeats.
            Error = UiError.From(exception).Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
