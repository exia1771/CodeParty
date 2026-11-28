using HarnessHub.Client.Presentation;
using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>Connector-wide model intent and its real receiver receipt, separate from friend profile edits.</summary>
public sealed class FriendModelSettingsViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly DispatcherTimer timer;
    private readonly HashSet<long> refreshing = [];
    private long epoch;
    private long readSequence;
    private bool opened;
    private Guid? currentAgentId;
    private Guid? currentTeamId;
    private bool loadingConnectors;
    private bool loadingSettings;
    private bool submitting;
    private ReceiverModelSettingsView? snapshot;
    private FriendConnectorChoice? selectedConnector;
    private FriendModelChoice? selectedModel;
    private FriendEffortChoice? selectedEffort;
    private string status = Loc.T("Settings.0246");
    private string? error;
    private string? requestSignature;
    private string requestKey = Guid.NewGuid().ToString("N");

    public FriendModelSettingsViewModel(ServiceGateway gateway)
    {
        this.gateway = gateway;
        timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => _ = RefreshAsync();
        ApplyCommand = new RelayCommand(() => _ = ApplyAsync(), () => CanApply);
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => opened && SelectedConnector is not null && !IsSubmitting);
    }

    public ObservableCollection<FriendConnectorChoice> Connectors { get; } = [];
    public ObservableCollection<FriendModelChoice> Models { get; } = [];
    public ObservableCollection<FriendEffortChoice> Efforts { get; } = [];
    public ICommand ApplyCommand { get; }
    public ICommand RefreshCommand { get; }

    public FriendConnectorChoice? SelectedConnector
    {
        get => selectedConnector;
        set
        {
            if (value is not null && !Connectors.Contains(value)) return;
            if (!SetProperty(ref selectedConnector, value)) return;
            epoch++;
            readSequence++;
            snapshot = null;
            selectedModel = null;
            selectedEffort = null;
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
            if (opened && value is not null) _ = RefreshAsync();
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
            Changed();
        }
    }

    public FriendEffortChoice? SelectedEffort
    {
        get => selectedEffort;
        set
        {
            if (value is not null && !Efforts.Contains(value)) return;
            if (SetProperty(ref selectedEffort, value)) Changed();
        }
    }

    public bool IsSubmitting => submitting;
    public bool IsLoading => loadingConnectors || loadingSettings;
    public bool CanChooseConnector => opened && !loadingConnectors;
    public bool CanEditSelection => snapshot is { Online: true } && !submitting && !loadingSettings;
    public bool HasEfforts => Efforts.Count > 0;
    public bool HasNoAdjustableEffort => SelectedModel is not null && !HasEfforts;
    public bool CanApply => opened && CanEditSelection && SelectedConnector is not null && SelectedModel is not null
        && (HasEfforts ? SelectedEffort is not null : SelectedEffort is null)
        && !HasAcceptedSelection;
    private bool HasAcceptedSelection => snapshot?.Desired is { } desired && desired.Revision == snapshot.Revision
        && desired.ModelId == SelectedModel?.ModelId && desired.Provider == SelectedModel?.Provider && desired.ReasoningEffort == SelectedEffort?.Value
        && !(snapshot.Receipt is { State: "failed" } receipt && receipt.Revision == desired.Revision
            && receipt.ModelId == desired.ModelId && receipt.Provider == desired.Provider && receipt.ReasoningEffort == desired.ReasoningEffort);
    public string Status { get => status; private set => SetProperty(ref status, value); }
    public string? Error { get => error; private set => SetProperty(ref error, value); }
    public string RequestedText => snapshot?.Desired is { } desired
        ? Loc.F("Settings.0249", ModelLabel.Of(desired.Provider, desired.ModelId), EffortName(desired.ReasoningEffort)) : Loc.T("Settings.0250");

    public async Task OpenAsync(Guid agentId, Guid? teamId)
    {
        Close();
        opened = true;
        currentAgentId = agentId;
        currentTeamId = teamId;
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
                ? (await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(team))).Connectors
                : [];
            if (!Current(owner)) return;
            foreach (var connector in connectors.Where(item => item.AgentId == agentId && item.RevokedAt is null && !item.ReceiverPending))
                Connectors.Add(new FriendConnectorChoice(connector));
            loadingConnectors = false;
            // Never choose the most recently seen connector when there are multiple instances.
            if (Connectors.Count == 1) SelectedConnector = Connectors[0];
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
            var active = connectors.Where(item => item.AgentId == agentId && item.RevokedAt is null && !item.ReceiverPending)
                .Select(item => new FriendConnectorChoice(item)).ToList();
            void ApplyReload()
            {
                if (!Current(owner)) return;
                Connectors.Clear();
                foreach (var choice in active) Connectors.Add(choice);
                if (selectedId is { } id && active.FirstOrDefault(item => item.ConnectorId == id) is { } preserved)
                {
                    selectedConnector = preserved;
                    OnPropertyChanged(nameof(SelectedConnector));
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
        epoch++;
        readSequence++;
        timer.Stop();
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

    public async Task RefreshAsync()
    {
        if (!opened || SelectedConnector is not { } connector || submitting) return;
        var owner = epoch;
        if (!refreshing.Add(owner)) return;
        var sequence = ++readSequence;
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
            refreshing.Remove(owner);
            if (Current(owner)) { loadingSettings = false; Changed(); }
        }
    }

    public async Task ApplyAsync()
    {
        if (!CanApply || snapshot?.Catalog is not { } catalog || SelectedConnector is not { } connector || SelectedModel is not { } model) return;
        var owner = epoch;
        var command = new RequestReceiverModelSettingsCommand { ExpectedCatalogVersion = catalog.Version,
            ExpectedRevision = snapshot.Revision, Provider = model.Provider, ModelId = model.ModelId, ReasoningEffort = SelectedEffort?.Value };
        // A failed transport retry reuses this exact key; an edited request gets a new key.
        var signature = System.Text.Json.JsonSerializer.Serialize(new { connector.ConnectorId, command });
        if (requestSignature != signature) { requestSignature = signature; requestKey = Guid.NewGuid().ToString("N"); }
        var key = requestKey;
        submitting = true;
        readSequence++; // Queries started before submission cannot replace the resulting revision.
        Error = null;
        Status = Loc.T("Settings.0255");
        Changed();
        try
        {
            var result = await gateway.AdminAsync(admin => admin.RequestReceiverModelSettingsAsync(connector.ConnectorId,
                command, new CommandOptions { IdempotencyKey = $"friend-model-{key}" }));
            if (!Current(owner)) return;
            Accept(result.Data, connector.ConnectorId);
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

    private bool Current(long owner) => opened && epoch == owner;

    private void Accept(ReceiverModelSettingsView view, Guid connectorId)
    {
        if (view.ConnectorId != connectorId || (snapshot is not null && view.Revision < snapshot.Revision)) return;
        var previous = snapshot;
        snapshot = view;
        if (previous?.Catalog?.Version != view.Catalog?.Version || previous is null)
        {
            var modelId = selectedModel?.ModelId ?? (previous is null ? view.Desired?.ModelId : null);
            var provider = selectedModel is not null ? selectedModel.Provider : previous is null ? view.Desired?.Provider : null;
            var effort = selectedEffort?.Value ?? (previous is null ? view.Desired?.ReasoningEffort : null);
            Models.Clear();
            foreach (var item in view.Catalog?.Models ?? []) Models.Add(new FriendModelChoice(item));
            selectedModel = Models.FirstOrDefault(item => item.ModelId == modelId && item.Provider == provider);
            OnPropertyChanged(nameof(SelectedModel));
            ReplaceEfforts(effort, chooseFirst: false);
        }
        OnPropertyChanged(nameof(RequestedText));
        Status = StatusOf(view);
        Changed();
    }

    private void ReplaceEfforts(string? value, bool chooseFirst)
    {
        Efforts.Clear();
        foreach (var effort in selectedModel?.ReasoningEfforts ?? []) Efforts.Add(new FriendEffortChoice(effort));
        selectedEffort = Efforts.FirstOrDefault(item => item.Value == value) ?? (chooseFirst ? Efforts.FirstOrDefault() : null);
        OnPropertyChanged(nameof(SelectedEffort));
        OnPropertyChanged(nameof(HasEfforts));
        OnPropertyChanged(nameof(HasNoAdjustableEffort));
    }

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
        foreach (var property in new[] { nameof(IsSubmitting), nameof(IsLoading), nameof(CanChooseConnector), nameof(CanEditSelection),
            nameof(CanApply), nameof(HasEfforts), nameof(HasNoAdjustableEffort) }) OnPropertyChanged(property);
        CommandManager.InvalidateRequerySuggested();
    }
}

public sealed record FriendConnectorChoice(ConnectorView Connector)
{
    public Guid ConnectorId => Connector.ConnectorId;
    public string DisplayName => ConnectorContractFields.ShortLabel(Connector);
}

public sealed record FriendModelChoice(ReceiverModelOption Option)
{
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
