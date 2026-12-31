using HarnessHub.Client.Presentation;
using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>Connector-wide draft. Only the profile's Save action submits it.</summary>
public sealed class FriendModelSettingsViewModel : ObservableObject, IModelEffortEditor
{
    private readonly ServiceGateway gateway;
    private readonly DispatcherTimer timer;
    private long? activeRead;
    private CancellationTokenSource? catalogRefresh;
    private string? catalogError;
    private long epoch;
    private long readSequence;
    private long generation;
    private bool opened;
    private Guid? currentAgentId;
    private Guid? currentTeamId;
    private bool loadingConnectors;
    private bool loadingSettings;
    private bool submitting;
    private bool updatingSelection;
    private bool userEditedSelection;
    private bool rebuildingConnectors;
    private Guid? defaultConnectorId;
    private ReceiverModelSettingsView? snapshot;
    private FriendConnectorChoice? selectedConnector;
    private FriendModelChoice? selectedModel;
    private FriendEffortChoice? selectedEffort;
    private SpeedDraft? speedDraft;
    private ModelPickerRowState? row;
    // A null draft leaves speed untouched. A draft with a null value clears the saved override.
    private sealed record SpeedDraft(long Revision, string? Value, string? Provider = null, string? ModelId = null);
    private string status = Loc.T("Settings.0246");
    private string? error;
    private string? requestSignature;
    private string requestKey = Guid.NewGuid().ToString("N");

    public FriendModelSettingsViewModel(ServiceGateway gateway)
    {
        this.gateway = gateway;
        timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) =>
        {
            if (activeRead is null && catalogRefresh is null) _ = RefreshAsync();
        };
        RefreshCommand = new RelayCommand(() => _ = ReadCatalogAsync(manual: true),
            () => opened && SelectedConnector is not null && !IsSubmitting && catalogRefresh is null);
        InheritSpeedCommand = new RelayCommand(InheritSpeed, () => CanEditSelection && ShowInheritSpeed);
    }

    public ObservableCollection<FriendConnectorChoice> Connectors { get; } = [];
    public ObservableCollection<FriendModelChoice> Models { get; } = [];
    public ObservableCollection<FriendEffortChoice> Efforts { get; } = [];
    internal Func<Guid, Guid, bool>? IsResponding { get; init; }
    public ICommand RefreshCommand { get; }
    public ICommand InheritSpeedCommand { get; }

    public FriendConnectorChoice? SelectedConnector
    {
        get => selectedConnector;
        set
        {
            if (rebuildingConnectors) return;
            if (value is not null && !Connectors.Contains(value)) return;
            if (selectedConnector?.ConnectorId == value?.ConnectorId && selectedConnector?.IsDefault == value?.IsDefault
                && ReferenceEquals(selectedConnector, value))
                return;
            if (!SetProperty(ref selectedConnector, value)) return;
            CancelCatalogRead();
            epoch++;
            readSequence++;
            snapshot = null;
            updatingSelection = true;
            userEditedSelection = false;
            speedDraft = null;
            selectedModel = null;
            selectedEffort = null;
            updatingSelection = false;
            submitting = false;
            loadingSettings = value is not null;
            Error = null;
            Models.Clear();
            Efforts.Clear();
            OnPropertyChanged(nameof(SelectedModel));
            OnPropertyChanged(nameof(SelectedEffort));
            OnPropertyChanged(nameof(RequestedText));
            Status = value is null ? Loc.T("Settings.0247") : Loc.T("Settings.0248");
            Changed();
            if (opened && value is not null) _ = ReadCatalogAsync(manual: false);
        }
    }

    public FriendModelChoice? SelectedModel
    {
        get => selectedModel;
        set
        {
            if (value is not null && !Models.Contains(value)) return;
            if (!SetProperty(ref selectedModel, value)) return;
            var previous = selectedEffort?.Value;
            ReplaceEfforts(previous, chooseFirst: true);
            if (!updatingSelection)
            {
                userEditedSelection = !HasAcceptedSelection;
                if (speedDraft?.Value is not null) speedDraft = null;
            }
            Changed();
        }
    }

    public FriendEffortChoice? SelectedEffort
    {
        get => selectedEffort;
        set
        {
            if (value is not null && !Efforts.Contains(value)) return;
            if (!SetProperty(ref selectedEffort, value)) return;
            if (!updatingSelection) userEditedSelection = !HasAcceptedSelection;
            Changed();
        }
    }

    public bool IsSubmitting => submitting;
    public bool IsLoading => loadingConnectors || loadingSettings;
    public bool CanChooseConnector => opened && !loadingConnectors && !submitting;
    public bool HasModels => Models.Count > 0;
    public bool ShowConnector => Connectors.Count > 1;
    public bool IsDeferred => (speedDraft is null || HasModelDraft) && snapshot is { Online: true } && (MatchingReceipt?.State == "deferred"
        || (currentAgentId is Guid agent && IsResponding?.Invoke(agent, snapshot.ConnectorId) == true));
    private ReceiverModelReceipt? MatchingReceipt => snapshot is { ReceiverInstanceId: not null, Desired: { } target, Receipt: { } receipt }
        && receipt.Revision == snapshot.Revision && target.Revision == snapshot.Revision
        && receipt.Provider == target.Provider && receipt.ModelId == target.ModelId && receipt.ReasoningEffort == target.ReasoningEffort
        ? receipt : null;
    public string? Hint => Error is not null ? null : SelectedConnector is null || IsLoading ? Status :
        snapshot is { Online: false } ? Loc.T("Settings.0258") : !HasModels ? Loc.T("Settings.0259") : null;
    public string? Failure => Error ?? catalogError ?? (SpeedConflict ? Loc.T("Settings.0256")
        : MatchingReceipt is { State: "failed" } failed ? Loc.F("Settings.ModelRejected", FailureName(failed.ErrorCode)) : null);
    private bool HasModelDraft => userEditedSelection && !HasAcceptedSelection;
    public bool HasDraft => HasModelDraft || speedDraft is not null;
    internal string? DraftError => HasDraft && !CanApply ? Error ?? Hint ?? Loc.T("Settings.0256") : null;

    internal sealed record Draft(Guid ConnectorId, RequestReceiverModelSettingsCommand Command);

    internal Draft? CaptureDraft() => HasDraft && CanApply && snapshot?.Catalog is { } catalog
        && SelectedConnector is { } connector
        ? new Draft(connector.ConnectorId, new RequestReceiverModelSettingsCommand
        {
            ExpectedCatalogVersion = catalog.Version, ExpectedRevision = snapshot.Revision,
            // A speed-only edit must leave the connector model revision and existing conversations untouched.
            Provider = HasModelDraft ? SelectedModel?.Provider : null,
            ModelId = HasModelDraft ? SelectedModel?.ModelId : null,
            ReasoningEffort = HasModelDraft ? SelectedEffort?.Value : null,
            ExpectedNewConversationServiceTierRevision = speedDraft?.Revision,
            NewConversationServiceTier = speedDraft?.Value
        }) : null;

    internal async Task<string?> SaveDraftAsync(Draft? draft)
    {
        // Do not rebase an edit on a new catalog or submit a later selection after the profile write.
        if (draft != CaptureDraft()) return Loc.T("Settings.0256");
        if (draft is null) return DraftError;
        await ApplyAsync(draft);
        return Error ?? (HasDraft ? Loc.T("Settings.0257") : null);
    }

    public bool CanEditSelection => snapshot is { Online: true } && !submitting && !loadingSettings;
    public bool HasEfforts => Efforts.Count > 0;
    public bool HasNoAdjustableEffort => SelectedModel is not null && !HasEfforts;
    public bool CanApply => opened && CanEditSelection && SelectedConnector is not null && snapshot?.Catalog is not null
        && !SpeedConflict && (!HasAcceptedSelection || speedDraft is not null)
        && (!HasModelDraft && speedDraft is { Value: null }
            || SelectedModel is { } model && ModelSelection.Allowed(model.Option, SelectedEffort?.Value));
    private bool HasAcceptedSelection => snapshot?.Desired is { } desired
        ? desired.Revision == snapshot.Revision && desired.ModelId == SelectedModel?.ModelId
            && desired.Provider == SelectedModel?.Provider && desired.ReasoningEffort == SelectedEffort?.Value
            && MatchingReceipt?.State != "failed"
        : snapshot?.Catalog?.NativeDefault is { } native && SelectedModel is { } model
            && model == FindModel(native.ModelId, native.Provider)
            && SelectedEffort == MatchEffort(native.ReasoningEffort, fallbackNativeDefault: true);
    public Guid? DefaultConnectorId => defaultConnectorId;

    private bool IsDefaultReceiver => SelectedConnector is { } connector &&
        (connector.ConnectorId == defaultConnectorId || defaultConnectorId is null && Connectors.Count == 1);
    private bool SupportsSpeed => IsDefaultReceiver && snapshot is { Catalog: not null, NewConversationServiceTierRevision: not null };
    private IReadOnlyList<string> SpeedModes => ModelSpeedPresentation.AvailableModes(SelectedModel?.Option);
    private string? SpeedUnavailable => !IsDefaultReceiver ? Loc.T("Settings.FriendSpeedDefaultOnly")
        : snapshot is not { Online: true } ? Loc.T("Settings.0258")
        : !SupportsSpeed ? Loc.T("Settings.FriendSpeedUnavailable")
        : SelectedModel is null || !ModelSelection.Allowed(SelectedModel.Option, SelectedEffort?.Value)
            ? Loc.T("Settings.FriendSpeedEffort") : null;
    private bool SpeedConflict => speedDraft is { } draft &&
        (!SupportsSpeed || draft.Revision != snapshot?.NewConversationServiceTierRevision
         || draft.Value is { } value && (draft.ModelId != SelectedModel?.ModelId
             || draft.Provider != SelectedModel?.Provider || !SpeedModes.Contains(value)));

    public bool ShowInheritSpeed => SupportsSpeed && (speedDraft?.Value is not null
        || snapshot?.NewConversationServiceTier is not null && (speedDraft is null || SpeedConflict));

    private void InheritSpeed()
    {
        if (!CanEditSelection || !ShowInheritSpeed || snapshot?.NewConversationServiceTierRevision is not { } revision) return;
        // Even a withdrawn model may have left a connector speed preference behind.
        speedDraft = snapshot.NewConversationServiceTier is null ? null : new(revision, null);
        Changed();
    }

    private string NativeSpeed(IReadOnlyList<string> modes) =>
        SelectedModel?.Option.DefaultServiceTier is { } inherited && modes.Contains(inherited) ? inherited : ModelServiceTiers.Standard;

    private string SavedSpeed(IReadOnlyList<string> modes) =>
        snapshot?.NewConversationServiceTier is { } saved && modes.Contains(saved) ? saved : NativeSpeed(modes);

    private string CurrentSpeed(IReadOnlyList<string> modes) =>
        !SpeedConflict && speedDraft is { } draft ? draft.Value ?? NativeSpeed(modes) : SavedSpeed(modes);

    private string NextSpeed(IReadOnlyList<string> modes)
    {
        var current = CurrentSpeed(modes);
        for (var i = 0; i < modes.Count; i++)
            if (modes[i] == current) return modes[(i + 1) % modes.Count];
        return modes[0];
    }

    void IModelEffortEditor.CycleSpeed()
    {
        if (!CanEditSelection || SpeedUnavailable is not null || snapshot?.NewConversationServiceTierRevision is not { } revision
            || SelectedModel is not { } model || SpeedModes is not { Count: > 0 } modes) return;
        var next = NextSpeed(modes);
        speedDraft = next == SavedSpeed(modes) ? null : new(revision, next, model.Provider, model.ModelId);
        Changed();
    }

    void IModelEffortEditor.SelectEffort(string value)
    {
        if (CanEditSelection && Efforts.FirstOrDefault(choice => choice.Value == value) is { } option)
            SelectedEffort = option;
    }

    public ModelPickerRowState? Row => row ??= DescribeModel();

    private ModelPickerRowState? DescribeModel()
    {
        if (SelectedModel is not { } model || SelectedConnector is not { } connector) return null;
        RouteServiceTierChoice? speed = null;
        if (SpeedModes is { Count: > 0 } modes)
        {
            var mode = CurrentSpeed(modes);
            speed = new(mode, ModelSpeedPresentation.Name(mode),
                SpeedUnavailable ?? Loc.F("Settings.FriendModelSpeedHint", ModelSpeedPresentation.Name(NextSpeed(modes)))
                + "\n" + ModelSpeedPresentation.Describe(model.Option, snapshot?.Catalog?.SpeedBilling, mode),
                IsSelected: true, IsConfirmed: false);
        }
        if (!HasEfforts && speed is null) return null;
        var choices = RouteModelPickerViewModel.OrderEfforts(Efforts, option => option.Value)
            .Select(option => new RouteEffortChoice(option.Value, option == SelectedEffort)).ToArray();
        return new(connector.ConnectorId, model.ModelId, model.Provider, connector.Connector.HarnessName,
            choices, speed, CanEditSelection) { SpeedAvailable = speed is not null && SpeedUnavailable is null };
    }

    public string Status { get => status; private set => SetProperty(ref status, value); }
    public string? Error { get => error; private set => SetProperty(ref error, value); }
    public string RequestedText => snapshot?.Desired is { } desired
        ? Loc.F("Settings.0249", ModelLabel.Of(desired.Provider, desired.ModelId), EffortName(desired.ReasoningEffort))
        : snapshot?.Catalog?.NativeDefault is { ModelId.Length: > 0 } native
            ? native.ReasoningEffort is not null
                ? Loc.F("Settings.FriendModelNativeDefaultFormat", ModelLabel.Of(native.Provider, native.ModelId), EffortName(native.ReasoningEffort))
                : Loc.F("Settings.FriendModelNativeDefaultOnlyFormat", ModelLabel.Of(native.Provider, native.ModelId))
            : Loc.T("Settings.0250");

    public Task OpenAsync(Guid agentId, Guid? teamId) => OpenAsync(agentId, teamId, null);

    public async Task OpenAsync(Guid agentId, Guid? teamId, Guid? defaultConnectorId,
        Task<ConnectorsResult>? sharedConnectors = null)
    {
        Close();
        generation = gateway.Generation;
        opened = true;
        currentAgentId = agentId;
        currentTeamId = teamId;
        this.defaultConnectorId = defaultConnectorId;
        loadingConnectors = true;
        Status = Loc.T("Settings.0251");
        Changed();
        var owner = epoch;
        try
        {
            if (teamId is null)
            {
                var teams = await gateway.AdminAsync(admin => admin.GetTeamsAsync());
                if (!Current(owner)) return;
                teamId = currentTeamId = teams.Teams.FirstOrDefault()?.TeamId;
            }
            var connectors = teamId is { } team
                ? (await (sharedConnectors ?? gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(team)))).Connectors
                : [];
            if (!Current(owner)) return;
            foreach (var connector in connectors
                .Where(item => item.AgentId == agentId && item.RevokedAt is null && !item.ReceiverPending)
                .OrderByDescending(item => item.ConnectorId == this.defaultConnectorId))
            {
                Connectors.Add(new FriendConnectorChoice(connector, connector.ConnectorId == this.defaultConnectorId));
            }
            loadingConnectors = false;
            var preferred = this.defaultConnectorId is { } defId
                ? Connectors.FirstOrDefault(item => item.ConnectorId == defId)
                : null;
            // Choose the friend's saved default receiver if present; never pick arbitrarily among multiple receivers without a default.
            if (preferred is not null) SelectedConnector = preferred;
            else if (Connectors.Count == 1) SelectedConnector = Connectors[0];
            else Status = Connectors.Count == 0 ? Loc.T("Settings.0252") : Loc.T("Settings.0247");
            timer.Start();
            Changed();
        }
        catch (Exception exception)
        {
            if (!Current(owner)) return;
            loadingConnectors = false;
            Status = Loc.T("Settings.0253");
            Error = UiError.From(exception).Message;
            Changed();
        }
    }

    public void SetDefaultConnectorId(Guid? connectorId, bool selectIfPresent = false)
    {
        defaultConnectorId = connectorId;
        OnPropertyChanged(nameof(DefaultConnectorId));
        if (!opened) return;

        var selectedId = selectedConnector?.ConnectorId;
        var reordered = Connectors
            .Select(item => new FriendConnectorChoice(item.Connector, item.ConnectorId == connectorId))
            .OrderByDescending(item => item.IsDefault)
            .ToList();
        rebuildingConnectors = true;
        try
        {
            Connectors.Clear();
            foreach (var choice in reordered) Connectors.Add(choice);
        }
        finally
        {
            rebuildingConnectors = false;
        }

        if (selectIfPresent && connectorId is { } targetId
            && Connectors.FirstOrDefault(item => item.ConnectorId == targetId) is { } target)
        {
            if (selectedId != targetId)
            {
                SelectedConnector = target;
            }
            else
            {
                selectedConnector = target;
                OnPropertyChanged(nameof(SelectedConnector));
                if (snapshot is null && !IsLoading) _ = RefreshAsync();
            }
            Changed();
            return;
        }

        if (selectedId is { } currentId && Connectors.FirstOrDefault(item => item.ConnectorId == currentId) is { } preserved)
        {
            selectedConnector = preserved;
            OnPropertyChanged(nameof(SelectedConnector));
        }
        if (!IsDefaultReceiver) speedDraft = null;
        Changed();
    }

    public async Task ReloadConnectorsAsync()
    {
        if (!opened || currentAgentId is not { } agentId || loadingConnectors || submitting) return;
        var owner = epoch;
        var selectedId = selectedConnector?.ConnectorId;
        try
        {
            var teamId = currentTeamId;
            if (teamId is null)
            {
                var teams = await gateway.AdminAsync(admin => admin.GetTeamsAsync());
                if (!Current(owner)) return;
                teamId = currentTeamId = teams.Teams.FirstOrDefault()?.TeamId;
            }
            var connectors = teamId is { } team
                ? (await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(team))).Connectors
                : [];
            if (!Current(owner)) return;
            var active = connectors
                .Where(item => item.AgentId == agentId && item.RevokedAt is null && !item.ReceiverPending)
                .OrderByDescending(item => item.ConnectorId == defaultConnectorId)
                .Select(item => new FriendConnectorChoice(item, item.ConnectorId == defaultConnectorId))
                .ToList();
            void ApplyReload()
            {
                if (!Current(owner)) return;
                rebuildingConnectors = true;
                try
                {
                    Connectors.Clear();
                    foreach (var choice in active) Connectors.Add(choice);
                }
                finally
                {
                    rebuildingConnectors = false;
                }

                var preferred = defaultConnectorId is { } defId
                    ? active.FirstOrDefault(item => item.ConnectorId == defId)
                    : null;
                if (selectedId is { } id && active.FirstOrDefault(item => item.ConnectorId == id) is { } preserved)
                {
                    selectedConnector = preserved;
                    OnPropertyChanged(nameof(SelectedConnector));
                }
                else if (preferred is not null)
                {
                    SelectedConnector = preferred;
                }
                else if (selectedId is not null)
                {
                    SelectedConnector = active.Count == 1 ? active[0] : null;
                }
                else if (active.Count == 1)
                {
                    SelectedConnector = active[0];
                }
                else
                {
                    Status = active.Count == 0 ? Loc.T("Settings.0252") : Loc.T("Settings.0247");
                }
                Changed();
            }
            if (timer.Dispatcher.CheckAccess()) ApplyReload();
            else timer.Dispatcher.Invoke(ApplyReload);
        }
        catch
        {
            // Keep existing model settings view intact if connector reload fails.
        }
    }

    public void Close()
    {
        opened = false;
        currentAgentId = null;
        currentTeamId = null;
        defaultConnectorId = null;
        epoch++;
        readSequence++;
        timer.Stop();
        CancelCatalogRead();
        rebuildingConnectors = false;
        updatingSelection = false;
        userEditedSelection = false;
        speedDraft = null;
        selectedConnector = null;
        selectedModel = null;
        selectedEffort = null;
        snapshot = null;
        loadingConnectors = loadingSettings = submitting = false;
        requestSignature = null;
        Error = null;
        Connectors.Clear();
        Models.Clear();
        Efforts.Clear();
        OnPropertyChanged(nameof(SelectedConnector));
        OnPropertyChanged(nameof(SelectedModel));
        OnPropertyChanged(nameof(SelectedEffort));
        OnPropertyChanged(nameof(RequestedText));
        Changed();
    }

    private void CancelCatalogRead()
    {
        catalogRefresh?.Cancel();
        catalogRefresh = null;
        catalogError = null;
        activeRead = null;
    }

    // A warm snapshot may have come from startup or any conversation picker.
    // Receipt polling never wakes the receiver. Manual refresh always can.
    private async Task ReadCatalogAsync(bool manual)
    {
        var owner = epoch;
        if (!Current(owner) || SelectedConnector is not { } connector || submitting || catalogRefresh is not null) return;
        var demand = gateway.SupportsFriendCatalogRefresh && (manual || connector.Connector.IsReceiverOnline != false);
        if (!manual || !demand) await RefreshAsync();
        if (!demand || !Current(owner) || submitting || catalogRefresh is not null) return;
        if (!manual && snapshot is { Online: true, CatalogFresh: true, Catalog: not null }) return;

        using var cancellation = catalogRefresh = new CancellationTokenSource();
        catalogError = null;
        var sequence = ++readSequence;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            var view = await gateway.AdminAsync(generation, cancellation.Token,
                admin => admin.RefreshReceiverModelCatalogAsync(connector.ConnectorId, cancellation.Token));
            if (!Current(owner) || sequence != readSequence || cancellation.IsCancellationRequested) return;
            Accept(view, connector.ConnectorId);
            Error = null;
        }
        catch (Exception exception)
        {
            if (manual && Current(owner) && sequence == readSequence && !cancellation.IsCancellationRequested)
                catalogError = RouteModelPickerViewModel.DescribeCatalogRefreshError(exception);
        }
        finally
        {
            if (ReferenceEquals(catalogRefresh, cancellation)) catalogRefresh = null;
            if (Current(owner)) Changed();
        }
    }

    public async Task RefreshAsync()
    {
        var owner = epoch;
        if (!Current(owner) || SelectedConnector is not { } connector || submitting) return;
        var sequence = ++readSequence;
        activeRead = sequence;
        try
        {
            var view = await gateway.AdminAsync(admin => admin.GetReceiverModelSettingsAsync(connector.ConnectorId));
            if (!Current(owner) || sequence != readSequence) return;
            Accept(view, connector.ConnectorId);
            Error = null;
        }
        catch (Exception exception)
        {
            if (!Current(owner) || sequence != readSequence) return;
            Error = UiError.From(exception).Message;
            Status = Loc.T("Settings.0254");
            // A failed refresh cannot leave a formerly online snapshot writable.
            if (snapshot is not null) snapshot = snapshot with { Online = false };
        }
        finally
        {
            if (activeRead == sequence)
            {
                activeRead = null;
                if (Current(owner)) { loadingSettings = false; Changed(); }
            }
        }
    }

    internal Task ApplyAsync() => CaptureDraft() is { } draft ? ApplyAsync(draft) : Task.CompletedTask;

    private async Task ApplyAsync(Draft draft)
    {
        var owner = epoch;
        var command = draft.Command;
        // A failed transport retry reuses this exact key; an edited request gets a new key.
        var signature = System.Text.Json.JsonSerializer.Serialize(new { draft.ConnectorId, command });
        if (requestSignature != signature) { requestSignature = signature; requestKey = Guid.NewGuid().ToString("N"); }
        var key = requestKey;
        submitting = true;
        CancelCatalogRead();
        readSequence++; // Queries started before submission cannot replace the resulting revision.
        Error = null;
        Status = Loc.T("Settings.0255");
        Changed();
        try
        {
            var result = await gateway.AdminAsync(admin => admin.RequestReceiverModelSettingsAsync(draft.ConnectorId,
                command, new CommandOptions { IdempotencyKey = $"friend-model-{key}" }));
            if (!Current(owner)) return;
            userEditedSelection = false;
            speedDraft = null;
            Accept(result.Data, draft.ConnectorId);
            requestSignature = null;
        }
        catch (Exception exception)
        {
            if (!Current(owner)) return;
            var failure = UiError.From(exception);
            Error = failure.IsVersionConflict ? Loc.T("Settings.0256") : failure.Message;
            Status = Loc.T("Settings.0257");
            if (snapshot is not null) snapshot = snapshot with { Online = false };
        }
        finally
        {
            if (Current(owner)) { submitting = false; Changed(); }
        }
    }

    private bool Current(long owner) => opened && epoch == owner && generation == gateway.Generation;

    private void Accept(ReceiverModelSettingsView view, Guid connectorId)
    {
        if (view.ConnectorId != connectorId || (snapshot is not null && view.Revision < snapshot.Revision)) return;
        var previous = snapshot;
        snapshot = view;
        if (speedDraft is { } speed && view.NewConversationServiceTierRevision > speed.Revision
            && speed.Value == view.NewConversationServiceTier) speedDraft = null;
        var catalogChanged = previous is null || previous.Catalog?.Version != view.Catalog?.Version;
        var nativeChanged = !Equals(previous?.Catalog?.NativeDefault, view.Catalog?.NativeDefault);
        var desiredChanged = !Equals(previous?.Desired, view.Desired);
        if (catalogChanged || (!userEditedSelection && (nativeChanged || desiredChanged || selectedModel is null)))
        {
            string? modelId;
            string? provider;
            string? effort;
            var fromCatalogTarget = false;
            if (userEditedSelection)
            {
                modelId = selectedModel?.ModelId;
                provider = selectedModel?.Provider;
                effort = selectedEffort?.Value;
            }
            else if (view.Desired is { } desired)
            {
                modelId = desired.ModelId;
                provider = desired.Provider;
                effort = desired.ReasoningEffort;
                fromCatalogTarget = true;
            }
            else if (view.Catalog?.NativeDefault is { ModelId.Length: > 0 } native)
            {
                modelId = native.ModelId;
                provider = native.Provider;
                effort = native.ReasoningEffort;
                fromCatalogTarget = true;
            }
            else
            {
                modelId = selectedModel?.ModelId;
                provider = selectedModel?.Provider;
                effort = selectedEffort?.Value;
            }

            updatingSelection = true;
            if (catalogChanged)
            {
                Models.Clear();
                foreach (var item in view.Catalog?.Models ?? [])
                    Models.Add(new FriendModelChoice(item) { Harness = SelectedConnector?.Connector.HarnessName });
            }

            try
            {
                selectedModel = FindModel(modelId, provider);
                OnPropertyChanged(nameof(SelectedModel));
                ReplaceEfforts(effort, chooseFirst: false, fallbackNativeDefault: fromCatalogTarget && view.Desired is null);
            }
            finally
            {
                updatingSelection = false;
            }
        }
        OnPropertyChanged(nameof(RequestedText));
        Status = StatusOf(view);
        Changed();
    }

    private FriendModelChoice? FindModel(string? modelId, string? provider)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        if (Models.FirstOrDefault(item => item.ModelId == modelId && item.Provider == provider) is { } exact)
            return exact;
        if (string.IsNullOrWhiteSpace(provider))
        {
            var byId = Models.Where(item => item.ModelId == modelId).Take(2).ToList();
            if (byId.Count == 1) return byId[0];
        }
        else
        {
            var providerless = Models.Where(item => item.ModelId == modelId && string.IsNullOrWhiteSpace(item.Provider)).Take(2).ToList();
            if (providerless.Count == 1 && !Models.Any(item => item.ModelId == modelId && !string.IsNullOrWhiteSpace(item.Provider)))
                return providerless[0];
        }
        return null;
    }

    private void ReplaceEfforts(string? value, bool chooseFirst, bool fallbackNativeDefault = false)
    {
        Efforts.Clear();
        foreach (var effort in selectedModel?.ReasoningEfforts ?? []) Efforts.Add(new FriendEffortChoice(effort));
        selectedEffort = MatchEffort(value, fallbackNativeDefault) ?? (chooseFirst ? Efforts.FirstOrDefault() : null);
        OnPropertyChanged(nameof(SelectedEffort));
        OnPropertyChanged(nameof(HasEfforts));
        OnPropertyChanged(nameof(HasNoAdjustableEffort));
    }

    private FriendEffortChoice? MatchEffort(string? value, bool fallbackNativeDefault)
    {
        if (Efforts.Count == 0) return null;
        if (value is not null)
        {
            if (Efforts.FirstOrDefault(item => string.Equals(item.Value, value, StringComparison.Ordinal)) is { } exact)
                return exact;
            if (string.Equals(value, "default", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "provider default", StringComparison.OrdinalIgnoreCase)
                || value.Length == 0)
            {
                if (FindDefaultEffort() is { } fallback) return fallback;
            }
            if (Efforts.FirstOrDefault(item => string.Equals(item.Value, value, StringComparison.OrdinalIgnoreCase)) is { } ignoreCase)
                return ignoreCase;
            return null;
        }
        return fallbackNativeDefault ? FindDefaultEffort() : null;
    }

    private FriendEffortChoice? FindDefaultEffort() =>
        Efforts.FirstOrDefault(item => item.Value.Length == 0)
        ?? Efforts.FirstOrDefault(item => string.Equals(item.Value, "default", StringComparison.OrdinalIgnoreCase))
        ?? Efforts.FirstOrDefault(item => string.Equals(item.Value, "provider default", StringComparison.OrdinalIgnoreCase));

    private static string StatusOf(ReceiverModelSettingsView view)
    {
        if (!view.Online) return Loc.T("Settings.0258");
        if (view.Desired is not { } desired) return view.Catalog is null || view.Catalog.Models.Count == 0
            ? Loc.T("Settings.0259") : Loc.T("Settings.0260");
        var receipt = view.Receipt;
        if (view.ReceiverInstanceId is null || receipt is null || receipt.Revision != view.Revision || desired.Revision != view.Revision
            || receipt.ModelId != desired.ModelId || receipt.Provider != desired.Provider || receipt.ReasoningEffort != desired.ReasoningEffort)
            return Loc.T("Settings.0261");
        var counts = Loc.F("Settings.0262", receipt.AppliedRoutes, receipt.PendingRoutes);
        return receipt.State switch
        {
            "applied" when receipt.AppliedRoutes > 0 && receipt.PendingRoutes == 0 => Loc.F("Settings.0263", receipt.AppliedRoutes),
            "deferred" => Loc.F("Settings.0264", counts),
            "applying" => Loc.F("Settings.0265", counts),
            "pending" when receipt.AppliedRoutes == 0 && receipt.PendingRoutes == 0 => Loc.T("Settings.0266"),
            "pending" => Loc.F("Settings.0267", counts),
            "failed" => Loc.F("Settings.0268", FailureName(receipt.ErrorCode), counts),
            _ => Loc.T("Settings.0261")
        };
    }

    private static string FailureName(string? code) => code switch
    {
        "unsupported" => Loc.T("Chat.0462"), "native_rejected" => Loc.T("Chat.0463"),
        "unconfirmed" => Loc.T("Chat.0464"), "catalog_changed" => Loc.T("Settings.0269"), _ => Loc.T("Chat.0466")
    };

    private static string EffortName(string? value) => value switch { null => Loc.T("Settings.0270"), "" => Loc.T("Settings.0271"), _ => value };

    private void Changed()
    {
        row = null;
        foreach (var property in new[] { nameof(IsSubmitting), nameof(IsLoading), nameof(CanChooseConnector), nameof(CanEditSelection),
            nameof(CanApply), nameof(HasDraft), nameof(Row), nameof(ShowInheritSpeed), nameof(HasEfforts), nameof(HasNoAdjustableEffort), nameof(IsDeferred),
            nameof(HasModels), nameof(ShowConnector), nameof(Hint), nameof(Failure) }) OnPropertyChanged(property);
        CommandManager.InvalidateRequerySuggested();
    }
}

public sealed record FriendConnectorChoice(ConnectorView Connector, bool IsDefault = false)
{
    public Guid ConnectorId => Connector.ConnectorId;
    public string DisplayName => IsDefault
        ? Loc.F("Settings.FriendModelConnectorDefaultFormat", ConnectorContractFields.ShortLabel(Connector))
        : ConnectorContractFields.ShortLabel(Connector);
}

public sealed record FriendModelChoice(ReceiverModelOption Option)
{
    internal string? Harness { get; init; }
    public string Brand => ModelPickerRowState.ResolveBrand(Provider, ModelId, Harness);
    public string Title => ModelLabel.Of(Provider, ModelLabel.PickerTitle(ModelId));
    public string ModelId => Option.ModelId;
    public string? Provider => Option.Provider;
    /// <summary>"provider · model", or the model alone when the harness reports no provider.</summary>
    public string Label => ModelLabel.Of(Option.Provider, Option.ModelId);
    public IReadOnlyList<string> ReasoningEfforts => Option.ReasoningEfforts;
}

public sealed record FriendEffortChoice(string Value)
{
    public string DisplayName => Value.Length == 0 ? Loc.T("Settings.0271") : Value;
}
