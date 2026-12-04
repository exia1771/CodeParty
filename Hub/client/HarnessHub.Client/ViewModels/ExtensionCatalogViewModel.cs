using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Remote;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// Read-only view of MCP servers and Skills installed locally on each Receiver in the active team.
/// Hub no longer creates, edits, toggles, deletes, or distributes shared MCP/Skill definitions.
/// </summary>
public sealed class ExtensionCatalogViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly Func<Task<Guid?>> resolveTeam;
    private bool opened, loading;
    private long epoch;
    private string? error;
    private Guid? teamId;
    private DateTimeOffset? lastRefreshed;
    private bool hasRefreshed;

    public ExtensionCatalogViewModel(ServiceGateway gateway, Func<Task<Guid?>> resolveTeam)
    {
        this.gateway = gateway;
        this.resolveTeam = resolveTeam;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => CanRefresh);
        DismissErrorCommand = new RelayCommand(() => Error = null);
        ObserveLanguage(nameof(RefreshText), nameof(LastRefreshedText));
    }

    public ObservableCollection<ExtensionCatalogSource> Sources { get; } = [];

    public ICommand RefreshCommand { get; }
    public ICommand DismissErrorCommand { get; }

    public event Action? CatalogChanged;

    public Guid? TeamId => teamId;
    public int McpCount => Sources.Sum(source => source.McpCount);
    public int SkillCount => Sources.Sum(source => source.SkillCount);
    public bool HasAnyMcp => McpCount > 0;
    public bool HasAnySkill => SkillCount > 0;
    public bool IsMcpEmpty => !loading && Sources.Count == 0 && Error is null;
    public bool IsSkillEmpty => !loading && Sources.Count == 0 && Error is null;
    public bool IsLoading => loading && Sources.Count == 0;
    public bool IsRefreshing => loading;
    public string RefreshText => loading ? Loc.T("Settings.0003") : Loc.T("Common.Refresh");
    public string LastRefreshedText => lastRefreshed is { } value ? Loc.F("Settings.0061", value.ToLocalTime()) : "";
    public bool HasRefreshed => hasRefreshed;
    public bool CanRefresh => opened && !loading;
    public bool IsEmpty => !loading && Sources.Count == 0 && Error is null;

    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value))
            {
                OnPropertyChanged(nameof(HasError));
                Changed();
            }
        }
    }

    public bool HasError => Error is not null;

    public async Task OpenAsync()
    {
        opened = true;
        Changed();
        await RefreshAsync();
    }

    public void Close()
    {
        opened = false;
        epoch++;
        loading = false;
        Changed();
    }

    public async Task RefreshAsync()
    {
        if (!opened || loading) return;
        var owner = epoch;
        loading = true;
        Changed();
        try
        {
            var team = await resolveTeam();
            if (!Current(owner)) return;
            if (teamId != team)
            {
                teamId = team;
                Sources.Clear();
                lastRefreshed = null;
                hasRefreshed = false;
            }

            var agents = team is { } agentTeam
                ? (await gateway.AdminAsync(admin => admin.GetTeamAgentsAsync(agentTeam))).Agents
                : [];
            if (!Current(owner)) return;
            var activeAgentIds = agents.Where(agent => !agent.Archived).Select(agent => agent.AgentId).ToHashSet();

            var connectors = team is { } id
                ? (await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(id))).Connectors
                : [];
            if (!Current(owner)) return;
            var active = connectors.Where(item => item.RevokedAt is null && activeAgentIds.Contains(item.AgentId)).ToArray();

            var values = new List<ExtensionCatalogSource>(active.Length);
            var failures = new List<string>();
            foreach (var connector in active)
            {
                var previous = Sources.FirstOrDefault(source => source.ConnectorId == connector.ConnectorId);
                ReceiverExtensionsView? view = null;
                string? readError = null;
                try
                {
                    view = await gateway.AdminAsync(admin => admin.GetReceiverExtensionsAsync(connector.ConnectorId));
                    if (!Current(owner)) return;
                }
                catch (HarnessHubBusinessException exception) when (exception.Code is BusinessErrorCodes.TokenRevoked or BusinessErrorCodes.NotFound)
                {
                    if (!Current(owner)) return;
                    continue;
                }
                catch (Exception exception)
                {
                    if (!Current(owner)) return;
                    readError = UiError.From(exception).Message;
                    view = previous?.View;
                    failures.Add($"{connector.AgentName ?? Loc.T("Ui.0046")}：{readError}");
                }

                values.Add(new ExtensionCatalogSource(
                    connector.ConnectorId,
                    connector.AgentName ?? Loc.T("Ui.0046"),
                    connector.HarnessName ?? connector.EntryType,
                    view,
                    readError));
            }

            Sources.Clear();
            foreach (var item in values) Sources.Add(item);

            if (failures.Count == 0)
            {
                lastRefreshed = DateTimeOffset.Now;
                hasRefreshed = true;
                Error = null;
            }
            else
            {
                Error = Loc.T("Settings.0062") + string.Join("；", failures);
            }

            CatalogChanged?.Invoke();
        }
        catch (Exception exception)
        {
            if (Current(owner)) Error = UiError.From(exception).Message;
        }
        finally
        {
            if (Current(owner))
            {
                loading = false;
                Changed();
            }
        }
    }

    private bool Current(long owner) => opened && epoch == owner;

    private void Changed()
    {
        foreach (var name in new[]
        {
            nameof(McpCount), nameof(SkillCount), nameof(HasAnyMcp), nameof(HasAnySkill),
            nameof(IsMcpEmpty), nameof(IsSkillEmpty), nameof(IsLoading), nameof(IsEmpty),
            nameof(IsRefreshing), nameof(RefreshText), nameof(LastRefreshedText),
            nameof(HasRefreshed), nameof(CanRefresh)
        })
        {
            OnPropertyChanged(name);
        }

        CommandManager.InvalidateRequerySuggested();
    }
}

public sealed class ExtensionCatalogSource : ObservableObject
{
    public ExtensionCatalogSource(
        Guid connectorId,
        string name,
        string harness,
        ReceiverExtensionsView? view,
        string? readError = null)
    {
        ConnectorId = connectorId;
        Name = name;
        Harness = harness;
        View = view;
        ReadError = readError;
        Entries = view?.Catalog?.Entries
            .Where(item => !LocalExtensionIds.IsLegacySharedId(item.ExtensionId))
            .OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.ExtensionId, StringComparer.Ordinal)
            .Select(item => new ExtensionChoice(item))
            .ToArray() ?? [];
        McpEntries = Entries.Where(item => item.IsMcp).ToArray();
        SkillEntries = Entries.Where(item => item.IsSkill).ToArray();
    }

    public Guid ConnectorId { get; }
    public string Name { get; }
    public string Harness { get; }
    public ReceiverExtensionsView? View { get; }
    public string? ReadError { get; }
    public bool HasReadError => ReadError is not null;
    public IReadOnlyList<ExtensionChoice> Entries { get; }
    public IReadOnlyList<ExtensionChoice> McpEntries { get; }
    public IReadOnlyList<ExtensionChoice> SkillEntries { get; }
    public int McpCount => McpEntries.Count;
    public int SkillCount => SkillEntries.Count;
    public bool HasMcpEntries => McpEntries.Count > 0;
    public bool HasSkillEntries => SkillEntries.Count > 0;
    public bool IsOffline => View is { Online: false };
    public bool IsStale => IsOffline || HasReadError;
    public double ContentOpacity => IsStale ? 0.55 : 1.0;

    public string Status => HasReadError
        ? View?.Catalog is null ? Loc.T("Settings.0065") : Loc.T("Settings.0066")
        : View?.Catalog is null ? Loc.T("Settings.0067")
        : !View.Online ? Loc.T("Settings.0068")
        : Loc.F("Settings.0070", Entries.Count);

    public string McpStatus => HasReadError
        ? View?.Catalog is null ? Loc.T("Settings.0065") : Loc.T("Settings.0066")
        : View?.Catalog is null ? Loc.T("Settings.0067")
        : !View.Online ? Loc.T("Settings.0068")
        : Loc.F("Settings.SharedMcpCountFormat", McpCount);

    public string SkillStatus => HasReadError
        ? View?.Catalog is null ? Loc.T("Settings.0065") : Loc.T("Settings.0066")
        : View?.Catalog is null ? Loc.T("Settings.0067")
        : !View.Online ? Loc.T("Settings.0068")
        : Loc.F("Settings.SkillCountFormat", SkillCount);

    public string ReadErrorText => ReadError ?? "";
}
