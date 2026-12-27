using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Settings;

/// <summary>One live Receiver instance; settings are Receiver-owned and Hub-scoped.</summary>
public sealed class ReceiverMemoryTarget
{
    internal ReceiverMemoryTarget(Guid connectorId, Guid receiverInstanceId, string displayName, string detail)
    {
        ConnectorId = connectorId;
        ReceiverInstanceId = receiverInstanceId;
        DisplayName = displayName;
        Detail = detail;
    }

    public Guid ConnectorId { get; }
    public Guid ReceiverInstanceId { get; }
    public string DisplayName { get; }
    public string Detail { get; }
    internal string Key => $"{ConnectorId:N}:{ReceiverInstanceId:N}";
}

/// <summary>
/// Receiver Memory switches. This page never requests a directory, note key,
/// source or body; it only reads and writes the user's local switch state.
/// </summary>
public sealed class ReceiverMemoryViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private bool opened;
    private bool refreshing;
    private bool loading;
    private bool saving;
    private bool updatingTargets;
    private int epoch;
    private CancellationTokenSource? refreshCts;
    private ReceiverMemoryTarget? selectedTarget;
    private ReceiverMemorySettingsState? confirmed;
    private bool hubUnsupported;
    private bool receiverUnsupported;
    private bool enabled = true;
    private bool conversation = true;
    private bool friend = true;
    private bool global = true;
    private string? error;
    private bool showsError;

    internal ReceiverMemoryViewModel(ServiceGateway gateway)
    {
        this.gateway = gateway;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => CanRefresh);
        // Dismissing the detail must not report a failed discovery or save as synchronized.
        DismissErrorCommand = new RelayCommand(() => ShowsError = false, () => ShowsError);
        ObserveLanguage<ReceiverMemoryViewModel>(static self =>
        {
            self.OnPropertyChanged(nameof(StatusText));
            self.OnPropertyChanged(nameof(DescriptionText));
            self.OnPropertyChanged(nameof(UnsupportedText));
            self.OnPropertyChanged(nameof(EmptyText));
            self.OnPropertyChanged(nameof(EnabledLabel));
            self.OnPropertyChanged(nameof(ConversationLabel));
            self.OnPropertyChanged(nameof(FriendLabel));
            self.OnPropertyChanged(nameof(GlobalLabel));
        });
    }

    public ObservableCollection<ReceiverMemoryTarget> Targets { get; } = [];

    public ICommand RefreshCommand { get; }
    public ICommand DismissErrorCommand { get; }

    public bool IsHubUnsupported
    {
        get => hubUnsupported;
        private set
        {
            if (SetProperty(ref hubUnsupported, value)) UpdateAvailability();
        }
    }

    public bool IsReceiverUnsupported
    {
        get => receiverUnsupported;
        private set
        {
            if (SetProperty(ref receiverUnsupported, value)) UpdateAvailability();
        }
    }

    public bool IsRefreshing
    {
        get => refreshing;
        private set
        {
            // CanEdit/CanEditScopes/CanChangeTarget all depend on this flag.
            // A plain CanRefresh/StatusText notification leaves the real controls
            // bound to their pre-refresh disabled state.
            if (SetProperty(ref refreshing, value)) UpdateAvailability();
        }
    }

    public bool IsLoading
    {
        get => loading;
        private set
        {
            if (SetProperty(ref loading, value)) UpdateAvailability();
        }
    }

    public bool IsSaving
    {
        get => saving;
        private set
        {
            if (SetProperty(ref saving, value)) UpdateAvailability();
        }
    }

    public ReceiverMemoryTarget? SelectedTarget
    {
        get => selectedTarget;
        set
        {
            if (updatingTargets) return;
            if (!SetProperty(ref selectedTarget, value)) return;
            // A target change fences every in-flight load/save for the old target.
            epoch++;
            refreshCts?.Cancel();
            IsRefreshing = false;
            IsSaving = false;
            IsLoading = false;
            confirmed = null;
            IsReceiverUnsupported = false;
            Error = null;
            HasSaveStatus = false;
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(SelectionDetail));
            OnPropertyChanged(nameof(HasSaveStatus));
            UpdateAvailability();
            if (value is not null && opened) _ = LoadAsync(value, epoch, CancellationToken.None);
        }
    }

    public bool HasTargets => Targets.Count > 0;
    public bool HasSelection => SelectedTarget is not null;
    public bool IsEmpty => !IsHubUnsupported && !IsRefreshing && !IsLoading && !HasTargets && !HasError;
    public string SelectionDetail => SelectedTarget?.Detail ?? string.Empty;

    public bool CanRefresh => opened && !IsRefreshing && !IsSaving;
    public bool CanChangeTarget => opened && !IsRefreshing && !IsSaving;
    public bool CanEdit => HasSelection && confirmed is not null && !IsLoading && !IsSaving && !IsRefreshing
        && !IsHubUnsupported && !IsReceiverUnsupported;
    public bool CanEditScopes => CanEdit && IsEnabled;

    public bool IsEnabled
    {
        get => enabled;
        set
        {
            if (!CanEdit || !SetProperty(ref enabled, value)) return;
            OnPropertyChanged(nameof(CanEditScopes));
            _ = SaveAsync();
        }
    }

    public bool IsConversationEnabled
    {
        get => conversation;
        set
        {
            if (!CanEditScopes || !SetProperty(ref conversation, value)) return;
            _ = SaveAsync();
        }
    }

    public bool IsFriendEnabled
    {
        get => friend;
        set
        {
            if (!CanEditScopes || !SetProperty(ref friend, value)) return;
            _ = SaveAsync();
        }
    }

    public bool IsGlobalEnabled
    {
        get => global;
        set
        {
            if (!CanEditScopes || !SetProperty(ref global, value)) return;
            _ = SaveAsync();
        }
    }

    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value))
            {
                ShowsError = HasError;
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(IsEmpty));
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    public bool ShowsError
    {
        get => showsError;
        private set => SetProperty(ref showsError, value);
    }

    public bool HasSaveStatus { get; private set; }

    public string StatusText
    {
        get
        {
            if (IsHubUnsupported) return Loc.T("Memory.Settings.HubUnsupported");
            if (IsRefreshing || IsLoading) return Loc.T("Memory.Settings.Loading");
            if (IsSaving) return Loc.T("Memory.Settings.Saving");
            if (IsReceiverUnsupported) return Loc.T("Memory.Settings.UnsupportedReceiver");
            if (HasError) return Loc.T("Memory.Settings.Unavailable");
            if (SelectedTarget is null) return Loc.T("Memory.Settings.NoReceiver");
            if (confirmed is null) return Loc.T("Memory.Settings.Unavailable");
            return HasSaveStatus ? Loc.T("Memory.Settings.Saved") : Loc.F("Memory.Settings.Synced", confirmed.Revision);
        }
    }

    public string DescriptionText => Loc.T("Memory.Settings.Description");
    public string UnsupportedText => IsHubUnsupported
        ? Loc.T("Memory.Settings.HubUnsupportedDetail")
        : Loc.T("Memory.Settings.UnsupportedReceiverDetail");
    public string EmptyText => Loc.T("Memory.Settings.Empty");
    public string EnabledLabel => Loc.T("Memory.Settings.Master");
    public string ConversationLabel => Loc.T("Memory.Settings.ScopeConversation");
    public string FriendLabel => Loc.T("Memory.Settings.ScopeFriend");
    public string GlobalLabel => Loc.T("Memory.Settings.ScopeGlobal");

    public async Task OpenAsync()
    {
        opened = true;
        await RefreshAsync();
    }

    public void Close()
    {
        opened = false;
        epoch++;
        refreshCts?.Cancel();
        refreshCts?.Dispose();
        refreshCts = null;
        IsRefreshing = false;
        IsLoading = false;
        IsSaving = false;
        confirmed = null;
        UpdateAvailability();
    }

    public async Task RefreshAsync()
    {
        if (!opened || IsRefreshing || IsSaving) return;
        var owner = ++epoch;
        refreshCts?.Cancel();
        refreshCts?.Dispose();
        var cts = new CancellationTokenSource();
        refreshCts = cts;
        IsRefreshing = true;
        // A newer discovery owns the page even if it finds no targets.
        IsLoading = false;
        IsReceiverUnsupported = false;
        confirmed = null;
        Error = null;
        try
        {
            if (!gateway.SupportsMemorySettings)
            {
                Targets.Clear();
                OnPropertyChanged(nameof(HasTargets));
                OnPropertyChanged(nameof(IsEmpty));
                IsHubUnsupported = true;
                SelectedTarget = null;
                return;
            }
            IsHubUnsupported = false;
            var discovered = await DiscoverAsync(cts.Token);
            if (owner != epoch) return;
            updatingTargets = true;
            try
            {
                Targets.Clear();
                foreach (var target in discovered) Targets.Add(target);
            }
            finally { updatingTargets = false; }
            OnPropertyChanged(nameof(HasTargets));
            OnPropertyChanged(nameof(IsEmpty));
            var keep = SelectedTarget?.Key;
            selectedTarget = discovered.FirstOrDefault(target => target.Key == keep) ?? discovered.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedTarget));
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(SelectionDetail));
            if (selectedTarget is null)
            {
                confirmed = null;
                return;
            }
            await LoadAsync(selectedTarget, owner, cts.Token);
        }
        catch (OperationCanceledException) when (owner != epoch)
        {
        }
        catch (Exception exception)
        {
            if (owner == epoch) Error = UiError.From(exception).Message;
        }
        finally
        {
            if (owner == epoch) IsRefreshing = false;
        }
    }

    private async Task<List<ReceiverMemoryTarget>> DiscoverAsync(CancellationToken cancellationToken)
    {
        var projects = await gateway.QueryAsync((queries, token) => queries.GetProjectsAsync(token), cancellationToken);
        var found = new Dictionary<Guid, ReceiverMemoryTarget>();
        foreach (var project in projects.Projects)
        {
            if (project.ArchivedAt is not null || project.TaskArchivedAt is not null) continue;
            IReadOnlyList<MemberView> members;
            try
            {
                var snapshot = await gateway.QueryAsync((queries, token) =>
                    queries.GetSnapshotAsync(project.ProjectId, token), cancellationToken);
                members = snapshot.Members;
            }
            catch (Exception exception) when (exception is HarnessHubBusinessException or NotSupportedException)
            {
                continue;
            }
            foreach (var member in members)
            {
                if (member.ScopeBranchId is not null || member.SourceAgentId is not null) continue;
                if (member.ParticipationConnectorId is not { } connectorId || member.Receiver is not { } receiver) continue;
                if (!string.Equals(receiver.Status, ReceiverStatuses.Live, StringComparison.Ordinal)
                    || receiver.StoppedAt is not null || receiver.ExpiresAt is null
                    || receiver.ExpiresAt <= DateTimeOffset.UtcNow
                    || receiver.ReceiverInstanceId is not { } instanceId || instanceId == Guid.Empty) continue;
                if (receiver.Capabilities?.GetValueOrDefault(ReceiverCapabilityKeys.MemorySettings)?.State
                    != ReceiverCapabilityStates.Supported) continue;
                if (found.ContainsKey(instanceId)) continue;
                var agent = string.IsNullOrWhiteSpace(member.Name) ? member.AgentId.ToString("N")[..8] : member.Name;
                found[instanceId] = new ReceiverMemoryTarget(connectorId, instanceId, agent,
                    $"{project.Name} · {instanceId.ToString("N")[..8]}");
            }
        }
        return found.Values.OrderBy(target => target.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task LoadAsync(ReceiverMemoryTarget target, int owner, CancellationToken cancellationToken)
    {
        if (owner != epoch || !ReferenceEquals(SelectedTarget, target)) return;
        IsLoading = true;
        Error = null;
        HasSaveStatus = false;
        OnPropertyChanged(nameof(HasSaveStatus));
        try
        {
            var view = await gateway.GetReceiverMemorySettingsAsync(target.ConnectorId, target.ReceiverInstanceId, cancellationToken);
            if (owner != epoch || !ReferenceEquals(SelectedTarget, target)) return;
            Apply(view);
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.UnsupportedCapability)
        {
            if (owner != epoch || !ReferenceEquals(SelectedTarget, target)) return;
            receiverUnsupported = true;
            confirmed = null;
            UpdateAvailability();
        }
        catch (Exception exception) when (exception is HarnessHubBusinessException or OperationCanceledException or ServerNotConnectedException)
        {
            if (owner != epoch || !ReferenceEquals(SelectedTarget, target)) return;
            confirmed = null;
            if (exception is not OperationCanceledException) Error = UiError.From(exception).Message;
            UpdateAvailability();
        }
        finally
        {
            if (owner == epoch && ReferenceEquals(SelectedTarget, target)) IsLoading = false;
        }
    }

    private void Apply(ReceiverMemorySettingsView view)
    {
        if (view.State != "ready" || view.Settings is not { } settings)
        {
            confirmed = null;
            IsReceiverUnsupported = view.ErrorCode == "unsupported";
            Error = view.ErrorCode switch
            {
                "unsupported" => null, // The dedicated banner already contains this detail.
                "unavailable" => Loc.T("Memory.Settings.UnavailableDetail"),
                "conflict" => Loc.T("Memory.Settings.ConflictDetail"),
                "corrupt" => Loc.T("Memory.Settings.CorruptDetail"),
                _ => Loc.T("Memory.Settings.UnavailableDetail")
            };
            UpdateAvailability();
            return;
        }
        ApplySettings(settings);
        IsReceiverUnsupported = false;
        HasSaveStatus = false;
        OnPropertyChanged(nameof(HasSaveStatus));
        Error = null;
    }

    private void ApplySettings(ReceiverMemorySettingsState settings)
    {
        confirmed = settings;
        enabled = settings.Enabled;
        conversation = settings.Scopes.Conversation;
        friend = settings.Scopes.Friend;
        global = settings.Scopes.Global;
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(IsConversationEnabled));
        OnPropertyChanged(nameof(IsFriendEnabled));
        OnPropertyChanged(nameof(IsGlobalEnabled));
        OnPropertyChanged(nameof(CanEditScopes));
        OnPropertyChanged(nameof(StatusText));
        UpdateAvailability();
    }

    private async Task SaveAsync()
    {
        if (!CanEdit || confirmed is not { } previous || SelectedTarget is not { } target) return;
        var owner = epoch;
        var desired = new ReceiverMemorySettingsUpdate
        {
            ExpectedRevision = previous.Revision,
            Enabled = enabled,
            Scopes = new ReceiverMemoryScopeSettings { Conversation = conversation, Friend = friend, Global = global }
        };
        IsSaving = true;
        Error = null;
        HasSaveStatus = false;
        OnPropertyChanged(nameof(HasSaveStatus));
        try
        {
            var view = await gateway.UpdateReceiverMemorySettingsAsync(target.ConnectorId, target.ReceiverInstanceId, desired);
            // A late receipt belongs to the old target/generation. It must not
            // overwrite the newly selected Receiver's confirmed switches.
            if (owner != epoch || !ReferenceEquals(SelectedTarget, target)) return;
            if (view.State != "ready" || view.Settings is not { } settings)
            {
                Revert(previous);
                Error = view.ErrorCode switch
                {
                    "conflict" => Loc.T("Memory.Settings.ConflictDetail"),
                    "busy" => Loc.T("Memory.Settings.BusyDetail"),
                    "unsupported" => Loc.T("Memory.Settings.UnsupportedReceiverDetail"),
                    "corrupt" => Loc.T("Memory.Settings.CorruptDetail"),
                    _ => Loc.T("Memory.Settings.SaveFailedDetail")
                };
                return;
            }
            ApplySettings(settings);
            HasSaveStatus = true;
            OnPropertyChanged(nameof(HasSaveStatus));
            OnPropertyChanged(nameof(StatusText));
        }
        catch (Exception exception) when (exception is HarnessHubBusinessException or ServerNotConnectedException or OperationCanceledException)
        {
            if (owner != epoch || !ReferenceEquals(SelectedTarget, target)) return;
            Revert(previous);
            Error = exception is OperationCanceledException
                ? Loc.T("Memory.Settings.SaveFailedDetail")
                : UiError.From(exception).Message;
        }
        finally
        {
            if (owner == epoch && ReferenceEquals(SelectedTarget, target)) IsSaving = false;
        }
    }

    private void Revert(ReceiverMemorySettingsState previous)
    {
        enabled = previous.Enabled;
        conversation = previous.Scopes.Conversation;
        friend = previous.Scopes.Friend;
        global = previous.Scopes.Global;
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(IsConversationEnabled));
        OnPropertyChanged(nameof(IsFriendEnabled));
        OnPropertyChanged(nameof(IsGlobalEnabled));
        OnPropertyChanged(nameof(CanEditScopes));
        OnPropertyChanged(nameof(StatusText));
    }

    private void UpdateAvailability()
    {
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanEditScopes));
        OnPropertyChanged(nameof(CanRefresh));
        CommandManager.InvalidateRequerySuggested();
        OnPropertyChanged(nameof(CanChangeTarget));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsEmpty));
    }
}
