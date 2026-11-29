using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;
using HarnessHub.Remote;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// "添加 Skill": queues a request for one receiver to add a local SKILL.md. The Hub does not read or
/// write receiver files; the window stays open and shows only the stages a real receipt supports.
/// </summary>
public sealed class AddSkillViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly Guid teamId;
    private readonly Action<ReceiverSkillRequestView> submitted;
    private SkillTarget? selectedTarget;
    private string skillPath = "", displayName = "", description = "";
    private string? error, attempt, key = Guid.NewGuid().ToString("N");
    private bool loading, busy;
    private ReceiverSkillRequestView? receipt;
    public AddSkillViewModel(ServiceGateway gateway, Guid teamId, Action<ReceiverSkillRequestView> submitted)
    {
        this.gateway = gateway; this.teamId = teamId; this.submitted = submitted;
        SubmitCommand = new RelayCommand(() => _ = SubmitAsync(), () => CanSubmit);
        RetryCommand = new RelayCommand(() => _ = SubmitAsync(), () => CanRetry);
        ReloadTargetsCommand = new RelayCommand(() => _ = LoadAsync(), () => !loading && !busy);
        RefreshReceiptCommand = new RelayCommand(() => _ = RefreshReceiptAsync(), () => CanRefreshReceipt);
    }
    public Guid TeamId => teamId;
    public string Title => Loc.T("Settings.0001");
    public ObservableCollection<SkillTarget> Targets { get; } = [];
    public SkillTarget? SelectedTarget
    {
        get => selectedTarget;
        set
        {
            if (SetProperty(ref selectedTarget, value))
            {
                OnPropertyChanged(nameof(TargetWarning));
                OnPropertyChanged(nameof(ShowTargetWarning));
                Changed();
            }
        }
    }
    public string SkillPath { get => skillPath; set { if (SetProperty(ref skillPath, value)) Changed(); } }
    public string DisplayName { get => displayName; set { if (SetProperty(ref displayName, value)) Changed(); } }
    public string Description { get => description; set { if (SetProperty(ref description, value)) Changed(); } }
    public string PathExample => Loc.T("Settings.0002");
    public bool IsLoadingTargets => loading;
    public bool IsBusy => busy;
    public bool HasTargets => Targets.Count > 0;
    public bool IsTargetListEmpty => !loading && !Targets.Any(item => item.IsSelectable);
    public bool CanSubmit => !busy && SelectedTarget is { IsSelectable: true } && !string.IsNullOrWhiteSpace(SkillPath);
    public bool CanRetry => !busy && Error is not null;
    public bool CanRefreshReceipt => !busy && receipt is not null;
    public string RefreshReceiptText => busy ? Loc.T("Settings.0003") : Loc.T("Settings.0004");
    public string SubmitText => busy ? Loc.T("Settings.0005") : receipt is not null ? Loc.T("Settings.0006") : Loc.T("Settings.0007");
    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value))
            {
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(CanRetry));
                OnPropertyChanged(nameof(ShowRetry));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }
    public bool HasError => Error is not null;
    public bool ShowRetry => Error is not null && !busy;
    public string TargetWarning => SelectedTarget switch
    {
        null => "",
        { HasActiveConnector: false } => Loc.T("Settings.0008"),
        { SupportsSkillRequests: false } => Loc.T("Settings.0009"),
        { IsOnline: false } => Loc.T("Settings.0010"),
        _ => Loc.T("Settings.0011")
    };
    public bool ShowTargetWarning => !string.IsNullOrEmpty(TargetWarning);
    public bool HasReceipt => receipt is not null;
    public bool IsPending => receipt?.Status == ReceiverSkillRequestStatuses.Pending;
    public bool IsSaved => receipt?.Status == ReceiverSkillRequestStatuses.Saved;
    public bool IsFailed => receipt?.Status == ReceiverSkillRequestStatuses.Failed;
    public bool IsUnsupported => receipt?.Status == ReceiverSkillRequestStatuses.Unsupported;
    public string StatusText => receipt is { } value ? value.Status switch
    {
        ReceiverSkillRequestStatuses.Pending => Loc.T("Settings.0012"),
        ReceiverSkillRequestStatuses.Saved => Loc.T("Settings.0013"),
        ReceiverSkillRequestStatuses.Failed => Loc.T("Settings.0014"),
        ReceiverSkillRequestStatuses.Unsupported => Loc.T("Settings.0015"),
        _ => Loc.T("Settings.0016")
    } : "";
    public string StatusDetail => receipt is { } value ? value.Status switch
    {
        ReceiverSkillRequestStatuses.Pending => Loc.T("Settings.0017"),
        ReceiverSkillRequestStatuses.Saved => Loc.T("Settings.0018"),
        ReceiverSkillRequestStatuses.Failed => string.IsNullOrWhiteSpace(value.Error) ? Loc.T("Settings.0019") : Loc.F("Settings.0020", value.Error),
        ReceiverSkillRequestStatuses.Unsupported => string.IsNullOrWhiteSpace(value.Error) ? Loc.T("Settings.0021") : Loc.F("Settings.0022", value.Error),
        _ => Loc.F("Settings.0023", value.Status)
    } : "";
    public string StageSentText => receipt is null ? Loc.T("Settings.0024") : Loc.T("Settings.0025");
    public string StageSavedText => receipt switch
    {
        null => Loc.T("Settings.0026"),
        { Status: ReceiverSkillRequestStatuses.Saved } => Loc.T("Settings.0027"),
        { Status: ReceiverSkillRequestStatuses.Failed } => Loc.T("Settings.0028"),
        { Status: ReceiverSkillRequestStatuses.Unsupported } => Loc.T("Settings.0029"),
        _ => Loc.T("Settings.0030")
    };
    public string StageCatalogText => receipt is { Status: ReceiverSkillRequestStatuses.Saved }
        ? Loc.T("Settings.0031")
        : Loc.T("Settings.0032");
    public string ReceiptPath => receipt?.Path ?? "";
    public bool ShowsResendHint => receipt is not null && attempt != Signature();
    public ICommand SubmitCommand { get; }
    public ICommand RetryCommand { get; }
    public ICommand ReloadTargetsCommand { get; }
    public ICommand RefreshReceiptCommand { get; }
    public async Task LoadAsync()
    {
        if (loading) return;
        var previous = SelectedTarget?.ConnectorId;
        loading = true; Changed();
        try
        {
            var agents = (await gateway.AdminAsync(admin => admin.GetTeamAgentsAsync(teamId))).Agents;
            var activeAgentIds = agents.Where(agent => !agent.Archived).Select(agent => agent.AgentId).ToHashSet();
            var connectors = (await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(teamId))).Connectors;
            var values = new List<SkillTarget>();
            foreach (var connector in connectors.Where(item => activeAgentIds.Contains(item.AgentId)))
            {
                var active = connector.RevokedAt is null;
                var online = false;
                var supports = false;
                if (active)
                {
                    try
                    {
                        var view = await gateway.AdminAsync(admin => admin.GetReceiverExtensionsAsync(connector.ConnectorId));
                        online = view.Online;
                        supports = view.SkillRequestsSupported;
                    }
                    catch (HarnessHubBusinessException exception) when (exception.Code is BusinessErrorCodes.TokenRevoked or BusinessErrorCodes.NotFound)
                    {
                        continue;
                    }
                    catch (Exception) { online = false; supports = false; }
                }
                values.Add(new SkillTarget(connector.ConnectorId, connector.AgentName ?? Loc.T("Ui.0046"),
                    connector.HarnessName ?? connector.EntryType, online, active, supports));
            }
            Targets.Clear();
            foreach (var value in values.OrderByDescending(item => item.IsOnline).ThenBy(item => item.Display, StringComparer.CurrentCulture))
                Targets.Add(value);
            SelectedTarget = Targets.FirstOrDefault(item => item.ConnectorId == previous)
                ?? Targets.FirstOrDefault(item => item.IsSelectable);
            Error = Targets.Any(item => item.IsSelectable) ? null : Loc.T("Settings.0033");
        }
        catch (Exception exception) { Error = UiError.From(exception).Message; }
        finally
        {
            loading = false;
            OnPropertyChanged(nameof(IsLoadingTargets));
            OnPropertyChanged(nameof(HasTargets));
            OnPropertyChanged(nameof(IsTargetListEmpty));
            Changed();
        }
    }
    public async Task SubmitAsync()
    {
        if (!CanSubmit || SelectedTarget is not { } target) return;
        var path = SkillPath.Trim();
        if (Validate(path) is { } localError) { Error = localError; return; }
        var signature = Signature();
        // A failed/unsupported request is terminal: "再次发送" must create a new request rather
        // than replay the old Add key. Pending/saved retries keep the same key.
        var terminal = receipt is { Status: ReceiverSkillRequestStatuses.Failed or ReceiverSkillRequestStatuses.Unsupported };
        if (attempt != signature || terminal)
        {
            attempt = signature;
            key = Guid.NewGuid().ToString("N");
            receipt = null;
        }
        var command = new AddReceiverSkillCommand
        {
            Path = path,
            DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? null : DisplayName.Trim(),
            Description = string.IsNullOrWhiteSpace(Description) ? null : Description.Trim()
        };
        busy = true; Error = null; Changed();
        try
        {
            var result = await gateway.AdminAsync(admin => admin.AddReceiverSkillAsync(target.ConnectorId, command,
                new CommandOptions { IdempotencyKey = $"receiver-skill-{key}" }));
            var value = result.Data;
            receipt = value;
            submitted(value);
        }
        catch (Exception exception) { Error = UiError.From(exception).Message; }
        finally { busy = false; Changed(); }
    }
    /// <summary>Reads the Hub row again so a later receiver report can advance stages without polling.</summary>
    private async Task RefreshReceiptAsync()
    {
        if (receipt is not { } current || busy) return;
        busy = true; Error = null; Changed();
        try
        {
            var view = await gateway.AdminAsync(admin => admin.GetReceiverSkillRequestsAsync(current.ConnectorId));
            var latest = view.Requests.FirstOrDefault(item => item.RequestId == current.RequestId);
            if (latest is null) Error = Loc.T("Settings.0034");
            else
            {
                receipt = latest;
                submitted(latest);
            }
        }
        catch (Exception exception) { Error = UiError.From(exception).Message; }
        finally { busy = false; Changed(); }
    }
    private string? Validate(string path)
    {
        if (path.Length == 0) return Loc.T("Settings.0035");
        if (path.Length > 4096) return Loc.T("Settings.0036");
        if (path.Any(char.IsControl)) return Loc.T("Settings.0037");
        var absolute = path.StartsWith('/') || path.StartsWith("\\\\", StringComparison.Ordinal) ||
            (path.Length >= 4 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');
        if (!absolute) return Loc.T("Settings.0038");
        var separator = path.LastIndexOfAny(['/', '\\']);
        var fileName = separator >= 0 ? path[(separator + 1)..] : path;
        if (!string.Equals(fileName, "SKILL.md", StringComparison.OrdinalIgnoreCase)) return Loc.T("Settings.0039");
        if (DisplayName.Length > 200) return Loc.T("Settings.0040");
        if (Description.Length > 1000) return Loc.T("Settings.0041");
        return null;
    }
    private string Signature() => JsonSerializer.Serialize(new
    {
        connector = SelectedTarget?.ConnectorId,
        path = SkillPath.Trim(),
        displayName = DisplayName.Trim(),
        description = Description.Trim()
    });
    private void Changed()
    {
        OnPropertyChanged(nameof(CanSubmit));
        OnPropertyChanged(nameof(IsLoadingTargets));
        OnPropertyChanged(nameof(HasTargets));
        OnPropertyChanged(nameof(IsTargetListEmpty));
        OnPropertyChanged(nameof(SubmitText));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(ShowRetry));
        OnPropertyChanged(nameof(CanRefreshReceipt));
        OnPropertyChanged(nameof(RefreshReceiptText));
        OnPropertyChanged(nameof(HasReceipt));
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(IsSaved));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsUnsupported));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusDetail));
        OnPropertyChanged(nameof(StageSentText));
        OnPropertyChanged(nameof(StageSavedText));
        OnPropertyChanged(nameof(StageCatalogText));
        OnPropertyChanged(nameof(ReceiptPath));
        OnPropertyChanged(nameof(ShowsResendHint));
        CommandManager.InvalidateRequerySuggested();
    }
}

/// <summary>One receiver offered as a Skill target; offline is selectable but warned, revoked is disabled.</summary>
public sealed class SkillTarget(Guid connectorId, string friendName, string harnessName, bool isOnline, bool hasActiveConnector, bool supportsSkillRequests)
{
    public Guid ConnectorId => connectorId;
    public string Display => $"{friendName} · {harnessName}";
    public string OnlineText => !hasActiveConnector ? Loc.T("Settings.0042")
        : !supportsSkillRequests ? (isOnline ? Loc.T("Settings.0043") : Loc.T("Settings.0044"))
        : isOnline ? Loc.T("Settings.0045") : Loc.T("Settings.0046");
    public bool IsOnline => isOnline;
    public bool HasActiveConnector => hasActiveConnector;
    public bool SupportsSkillRequests => supportsSkillRequests;
    public bool IsSelectable => hasActiveConnector && supportsSkillRequests;
    public string AccessibleName => $"{Display}，{OnlineText}";
}
