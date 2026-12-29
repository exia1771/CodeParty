using System.Globalization;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels;

public enum UsageQuotaQuickFilter
{
    All,
    Attention,
    ResetWithin24h,
    Issues
}

public enum UsageQuotaSortOption
{
    Urgency,
    NearestReset,
    LastUpdated,
    Name
}

public enum UsageQuotaConnectionState
{
    Online,
    Offline,
    Error
}

public enum QuotaBadgeKind
{
    Neutral,
    Warning,
    Danger,
    Plan
}

public sealed record UsageQuotaHarnessOption(string? HarnessName, string Label, int Count)
{
    public bool IsAll => HarnessName is null;
    public override string ToString() => Label;
}

public sealed record UsageQuotaStatusBadge(string Text, QuotaBadgeKind Kind, string? TooltipText = null);

public sealed record UsageQuotaKpiCard(
    UsageQuotaQuickFilter Filter,
    string Label,
    string PrimaryText,
    string? UnitText,
    string Subtitle,
    bool IsSelected,
    bool IsDanger,
    bool IsWarning,
    bool HasShareBar,
    GridLength OkBarWidth,
    GridLength IssueBarWidth,
    GridLength EmptyBarWidth,
    GridLength RemainingBarWidth,
    string TooltipText)
{
    public bool HasUnitText => !string.IsNullOrWhiteSpace(UnitText);
}

public sealed record UsageQuotaMeterRow(
    string Id,
    string Label,
    double Ratio,
    bool HasRatio,
    QuotaLevel Level,
    string LevelText,
    bool HasLevelText,
    string? StateTag,
    bool HasStateTag,
    bool IsInactive,
    bool IsUrgentRow,
    bool IsCriticalRow,
    string ValueText,
    bool IsUnknown,
    string ResetRelativeText,
    string ResetDateText,
    bool HasResetText,
    bool IsResetSoon,
    string AccessibleText);

public sealed class UsageQuotaSource
{
    public required Guid ConnectorId { get; init; }
    public required string HarnessName { get; init; }
    public string? DisplayTag { get; init; }
    public bool HasDisplayTag => !string.IsNullOrWhiteSpace(DisplayTag);
    public string? Plan { get; init; }
    public bool HasPlan => !string.IsNullOrWhiteSpace(Plan);
    public required UsageQuotaConnectionState ConnectionState { get; init; }
    public required string ConnectionTooltip { get; init; }
    public required IReadOnlyList<UsageQuotaStatusBadge> StatusBadges { get; init; }
    public bool HasStatusBadges => StatusBadges.Count > 0;
    public required string UpdatedText { get; init; }
    public required string UpdatedTooltip { get; init; }
    public string? CollapsedTightText { get; init; }
    public QuotaLevel CollapsedTightLevel { get; init; }
    public bool HasMeters => Meters.Count > 0;
    public required string EmptyText { get; init; }
    public required IReadOnlyList<UsageQuotaMeterRow> Meters { get; init; }
    public required string AccessibleText { get; init; }
}

public sealed class UsageQuotaFriendCard(MemberViewModel friend, IReadOnlyList<UsageQuotaSource> sources) : ObservableObject
{
    private bool isCollapsed;
    private readonly UsageQuotaSource? tightest = sources.MaxBy(source => source.CollapsedTightLevel);

    public MemberViewModel Friend { get; } = friend;
    public IReadOnlyList<UsageQuotaSource> Sources { get; } = sources;
    public bool HasMultipleSources => Sources.Count > 1;
    public UsageQuotaSource? SingleSource => HasMultipleSources ? null : Sources[0];
    public bool HasSingleSourcePlan => SingleSource?.HasPlan == true;
    public bool HasStatusBadges => SingleSource?.HasStatusBadges == true;
    public string? CollapsedTightText => tightest?.CollapsedTightText;
    public QuotaLevel CollapsedTightLevel => tightest?.CollapsedTightLevel ?? QuotaLevel.Unknown;
    public bool HasCollapsedTightBadge => !string.IsNullOrWhiteSpace(CollapsedTightText);
    public string AccessibleText => Friend.Name + " · " + string.Join(" · ", Sources.Select(source => source.AccessibleText));

    public bool IsCollapsed
    {
        get => isCollapsed;
        set => SetProperty(ref isCollapsed, value);
    }
}

public sealed record UsageQuotaUnreportedItem(
    Guid ConnectorId,
    MemberViewModel Friend,
    string HarnessName,
    string? DisplayTag,
    bool HasDisplayTag,
    string AccessibleText);

public sealed partial class UsageDashboardViewModel
{
    private static readonly TimeSpan DefaultQuotaStaleAfter = TimeSpan.FromSeconds(900);
    private static readonly TimeSpan Reset24hHorizon = TimeSpan.FromHours(24);
    private static readonly TimeSpan ResetSoonThreshold = TimeSpan.FromHours(2);

    // Pending policy switches kept centralized for one-line alignment if Exia changes defaults.
    private const bool ExcludeArchivedAgentConnectorsFromQuotas = true;
    private const bool ExcludeRefreshErrorFromReset24h = true;

    private readonly AvatarStore? quotaAvatars;
    private readonly HashSet<Guid> collapsedQuotaFriendIds = [];
    private Dictionary<Guid, MemberViewModel> quotaFriends = [];
    private List<CachedQuotaConnector> cachedReportedQuotas = [];
    private List<CachedUnreportedConnector> cachedUnreportedQuotas = [];

    private int quotaSequence;
    private Guid? quotaLoadedTeamId;
    private long quotaLoadedGeneration = -1;
    private bool quotaScopeDirty = true;
    private bool isQuotasLoading;
    private bool isQuotaUnsupported;
    private string? quotaError;

    private IReadOnlyList<UsageQuotaHarnessOption> quotaHarnessOptions = [];
    private UsageQuotaHarnessOption? selectedQuotaHarness;
    private string quotaSearchText = string.Empty;
    private UsageQuotaQuickFilter selectedQuotaQuickFilter = UsageQuotaQuickFilter.All;
    private IReadOnlyList<UsageFilterOption<UsageQuotaSortOption>> quotaSortOptions = [];
    private UsageFilterOption<UsageQuotaSortOption>? selectedQuotaSortOption;
    private bool showUnreportedQuotas = true;
    private bool isQuotaCompact;
    private bool showQuotaResetDate = true;
    private bool isUnreportedQuotasExpanded;
    private bool suppressQuotaProjection;

    private UsageQuotaKpiCard quotaReportedKpi = EmptyQuotaKpi(UsageQuotaQuickFilter.All, "Usage.Quota.Kpi.Reported");
    private UsageQuotaKpiCard quotaAttentionKpi = EmptyQuotaKpi(UsageQuotaQuickFilter.Attention, "Usage.Quota.Kpi.Attention");
    private UsageQuotaKpiCard quotaReset24hKpi = EmptyQuotaKpi(UsageQuotaQuickFilter.ResetWithin24h, "Usage.Quota.Kpi.Reset24h");
    private UsageQuotaKpiCard quotaIssuesKpi = EmptyQuotaKpi(UsageQuotaQuickFilter.Issues, "Usage.Quota.Kpi.Issues");
    private string quotaListMetaText = string.Empty;
    private IReadOnlyList<UsageQuotaFriendCard> quotaCards = [];
    private IReadOnlyList<UsageQuotaUnreportedItem> unreportedQuotaConnectors = [];
    private bool areAllQuotaCardsCollapsed;

    internal Func<DateTimeOffset> QuotaClock { get; set; } = static () => DateTimeOffset.UtcNow;

    public ICommand SelectQuotaQuickFilterCommand { get; private set; } = null!;
    public ICommand ClearQuotaSearchCommand { get; private set; } = null!;
    public ICommand ResetQuotaFiltersCommand { get; private set; } = null!;
    public ICommand ToggleQuotaCardCommand { get; private set; } = null!;
    public ICommand ToggleAllQuotaCardsCommand { get; private set; } = null!;
    public ICommand ToggleUnreportedQuotasCommand { get; private set; } = null!;

    private void InitializeQuotas()
    {
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SelectedFriend))
                RebuildQuotaPools(QuotaClock());
        };
        quotaSortOptions = BuildQuotaSortOptions();
        selectedQuotaSortOption = quotaSortOptions[0];
        quotaHarnessOptions = [new UsageQuotaHarnessOption(null, Loc.T("Usage.Quota.AllHarnesses"), 0)];
        selectedQuotaHarness = quotaHarnessOptions[0];

        SelectQuotaQuickFilterCommand = new RelayCommand(p =>
        {
            if (p is UsageQuotaQuickFilter filter)
                ToggleQuotaQuickFilter(filter);
            else if (p is string raw && Enum.TryParse<UsageQuotaQuickFilter>(raw, true, out var parsed))
                ToggleQuotaQuickFilter(parsed);
        });
        ClearQuotaSearchCommand = new RelayCommand(() => QuotaSearchText = string.Empty, () => HasQuotaSearchText);
        ResetQuotaFiltersCommand = new RelayCommand(ResetQuotaFilters);
        ToggleQuotaCardCommand = new RelayCommand(p =>
        {
            if (p is Guid connectorId) ToggleQuotaCard(connectorId);
        });
        ToggleAllQuotaCardsCommand = new RelayCommand(ToggleAllQuotaCards, () => QuotaCards.Count > 0);
        ToggleUnreportedQuotasCommand = new RelayCommand(() => IsUnreportedQuotasExpanded = !IsUnreportedQuotasExpanded);

        RebuildQuotaProjection();
    }

    public bool IsQuotasTab
    {
        get => ActiveTab == UsageDashboardViewTab.Quotas;
        set { if (value) ActiveTab = UsageDashboardViewTab.Quotas; }
    }

    public bool IsQuotasLoading
    {
        get => isQuotasLoading;
        private set
        {
            if (SetProperty(ref isQuotasLoading, value))
            {
                OnPropertyChanged(nameof(IsAnyLoading));
                OnPropertyChanged(nameof(ShowQuotaEmptyState));
                OnPropertyChanged(nameof(QuotaGridStatus));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsQuotaUnsupported
    {
        get => isQuotaUnsupported;
        private set
        {
            if (SetProperty(ref isQuotaUnsupported, value))
            {
                OnPropertyChanged(nameof(ShowQuotaEmptyState));
                OnPropertyChanged(nameof(QuotaUnsupportedText));
            }
        }
    }

    public string QuotaUnsupportedText => Loc.T("Usage.Quota.Unsupported");

    public string? QuotaError
    {
        get => quotaError;
        private set
        {
            if (SetProperty(ref quotaError, value))
            {
                OnPropertyChanged(nameof(HasQuotaError));
                OnPropertyChanged(nameof(ShowQuotaEmptyState));
            }
        }
    }

    public bool HasQuotaError => !string.IsNullOrWhiteSpace(QuotaError);

    public bool ShowQuotaEmptyState => !IsQuotasLoading
        && !HasQuotaError
        && QuotaCards.Count == 0
        && !ShowUnreportedSection
        && !(IsQuotaUnsupported && cachedReportedQuotas.Count == 0);

    public IReadOnlyList<UsageQuotaHarnessOption> QuotaHarnessOptions
    {
        get => quotaHarnessOptions;
        private set => SetProperty(ref quotaHarnessOptions, value);
    }

    public UsageQuotaHarnessOption? SelectedQuotaHarness
    {
        get => selectedQuotaHarness;
        set
        {
            var next = value ?? QuotaHarnessOptions.FirstOrDefault();
            if (!EqualityComparer<UsageQuotaHarnessOption?>.Default.Equals(selectedQuotaHarness, next))
            {
                selectedQuotaHarness = next;
                OnPropertyChanged();
                NotifyQuotaFilterSummaryChanged();
                if (!suppressQuotaProjection) RebuildQuotaProjection();
            }
        }
    }

    public string QuotaSearchText
    {
        get => quotaSearchText;
        set
        {
            var normalized = value ?? string.Empty;
            if (SetProperty(ref quotaSearchText, normalized))
            {
                OnPropertyChanged(nameof(HasQuotaSearchText));
                NotifyQuotaFilterSummaryChanged();
                CommandManager.InvalidateRequerySuggested();
                if (!suppressQuotaProjection) RebuildQuotaProjection();
            }
        }
    }

    public bool HasQuotaSearchText => !string.IsNullOrWhiteSpace(QuotaSearchText);

    public UsageQuotaQuickFilter SelectedQuotaQuickFilter
    {
        get => selectedQuotaQuickFilter;
        set
        {
            if (SetProperty(ref selectedQuotaQuickFilter, value))
            {
                NotifyQuotaFilterSummaryChanged();
                if (!suppressQuotaProjection) RebuildQuotaProjection();
            }
        }
    }

    public IReadOnlyList<UsageFilterOption<UsageQuotaSortOption>> QuotaSortOptions
    {
        get => quotaSortOptions;
        private set => SetProperty(ref quotaSortOptions, value);
    }

    public UsageFilterOption<UsageQuotaSortOption>? SelectedQuotaSortOption
    {
        get => selectedQuotaSortOption;
        set
        {
            var next = value ?? QuotaSortOptions.FirstOrDefault();
            if (!EqualityComparer<UsageFilterOption<UsageQuotaSortOption>?>.Default.Equals(selectedQuotaSortOption, next))
            {
                selectedQuotaSortOption = next;
                OnPropertyChanged();
                if (!suppressQuotaProjection) RebuildQuotaProjection();
            }
        }
    }

    public bool ShowUnreportedQuotas
    {
        get => showUnreportedQuotas;
        set
        {
            if (SetProperty(ref showUnreportedQuotas, value))
            {
                OnPropertyChanged(nameof(HasQuotaNonDefaultPrefs));
                OnPropertyChanged(nameof(HasLowFrequencyFilters));
                OnPropertyChanged(nameof(ShowUnreportedSection));
                OnPropertyChanged(nameof(ShowQuotaEmptyState));
            }
        }
    }

    public bool IsQuotaCompact
    {
        get => isQuotaCompact;
        set
        {
            if (SetProperty(ref isQuotaCompact, value))
            {
                OnPropertyChanged(nameof(HasQuotaNonDefaultPrefs));
                OnPropertyChanged(nameof(HasLowFrequencyFilters));
            }
        }
    }

    public bool ShowQuotaResetDate
    {
        get => showQuotaResetDate;
        set
        {
            if (SetProperty(ref showQuotaResetDate, value))
            {
                OnPropertyChanged(nameof(HasQuotaNonDefaultPrefs));
                OnPropertyChanged(nameof(HasLowFrequencyFilters));
                if (!suppressQuotaProjection) RebuildQuotaProjection();
            }
        }
    }

    public bool IsUnreportedQuotasExpanded
    {
        get => isUnreportedQuotasExpanded;
        set => SetProperty(ref isUnreportedQuotasExpanded, value);
    }

    public bool HasQuotaNonDefaultPrefs => !ShowUnreportedQuotas || IsQuotaCompact || !ShowQuotaResetDate;

    public string QuotaActiveFilterSummaryText
    {
        get
        {
            var parts = new List<string>();
            if (SelectedQuotaHarness is { IsAll: false } harness)
                parts.Add(Loc.F("Usage.Quota.FilterHarness", harness.HarnessName!));
            if (SelectedQuotaQuickFilter != UsageQuotaQuickFilter.All)
                parts.Add(QuotaQuickFilterLabel(SelectedQuotaQuickFilter));
            if (HasQuotaSearchText)
                parts.Add(Loc.F("Usage.Quota.FilterSearch", QuotaSearchText.Trim()));
            return string.Join(" · ", parts);
        }
    }

    public bool HasQuotaActiveFilters => !string.IsNullOrWhiteSpace(QuotaActiveFilterSummaryText);

    public UsageQuotaKpiCard QuotaReportedKpi
    {
        get => quotaReportedKpi;
        private set => SetProperty(ref quotaReportedKpi, value);
    }

    public UsageQuotaKpiCard QuotaAttentionKpi
    {
        get => quotaAttentionKpi;
        private set => SetProperty(ref quotaAttentionKpi, value);
    }

    public UsageQuotaKpiCard QuotaReset24hKpi
    {
        get => quotaReset24hKpi;
        private set => SetProperty(ref quotaReset24hKpi, value);
    }

    public UsageQuotaKpiCard QuotaIssuesKpi
    {
        get => quotaIssuesKpi;
        private set => SetProperty(ref quotaIssuesKpi, value);
    }

    public string QuotaListMetaText
    {
        get => quotaListMetaText;
        private set => SetProperty(ref quotaListMetaText, value);
    }

    public IReadOnlyList<UsageQuotaFriendCard> QuotaCards
    {
        get => quotaCards;
        private set
        {
            if (SetProperty(ref quotaCards, value))
            {
                OnPropertyChanged(nameof(ShowQuotaEmptyState));
                UpdateAreAllQuotaCardsCollapsed();
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public IReadOnlyList<UsageQuotaUnreportedItem> UnreportedQuotaConnectors
    {
        get => unreportedQuotaConnectors;
        private set
        {
            if (SetProperty(ref unreportedQuotaConnectors, value))
            {
                OnPropertyChanged(nameof(ShowUnreportedSection));
                OnPropertyChanged(nameof(UnreportedHeaderText));
                OnPropertyChanged(nameof(ShowQuotaEmptyState));
            }
        }
    }

    public bool ShowUnreportedSection => ShowUnreportedQuotas
        && SelectedQuotaQuickFilter == UsageQuotaQuickFilter.All
        && UnreportedQuotaConnectors.Count > 0;

    public string UnreportedHeaderText => Loc.F("Usage.Quota.UnreportedHeader", UnreportedQuotaConnectors.Count);

    public bool AreAllQuotaCardsCollapsed
    {
        get => areAllQuotaCardsCollapsed;
        private set => SetProperty(ref areAllQuotaCardsCollapsed, value);
    }

    private void OnActiveTabChangedForQuotas()
    {
        if (!IsQuotasTab) return;
        if (SelectedTeam is { } team
            && (quotaScopeDirty
                || quotaLoadedTeamId != team.TeamId
                || quotaLoadedGeneration != gateway.Generation))
        {
            _ = RefreshQuotasAsync();
        }
    }

    private void OnSelectedTeamChangedForQuotas()
    {
        ++quotaSequence;
        IsQuotasLoading = false;
        quotaScopeDirty = true;
        quotaLoadedTeamId = null;
        quotaLoadedGeneration = -1;
        cachedReportedQuotas = [];
        cachedUnreportedQuotas = [];
        quotaFriends.Clear();
        collapsedQuotaFriendIds.Clear();
        QuotaError = null;
        IsQuotaUnsupported = false;

        suppressQuotaProjection = true;
        try
        {
            quotaHarnessOptions = [new UsageQuotaHarnessOption(null, Loc.T("Usage.Quota.AllHarnesses"), 0)];
            OnPropertyChanged(nameof(QuotaHarnessOptions));
            selectedQuotaHarness = quotaHarnessOptions[0];
            OnPropertyChanged(nameof(SelectedQuotaHarness));
            selectedQuotaQuickFilter = UsageQuotaQuickFilter.All;
            OnPropertyChanged(nameof(SelectedQuotaQuickFilter));
            quotaSearchText = string.Empty;
            OnPropertyChanged(nameof(QuotaSearchText));
            OnPropertyChanged(nameof(HasQuotaSearchText));
        }
        finally
        {
            suppressQuotaProjection = false;
        }

        NotifyQuotaFilterSummaryChanged();
        RebuildQuotaProjection();
    }

    public async Task RefreshQuotasAsync()
    {
        if (SelectedTeam is not { } team)
        {
            await LoadInitialAsync();
            return;
        }

        var teamId = team.TeamId;
        var generation = gateway.Generation;
        var seq = ++quotaSequence;
        IsQuotasLoading = true;
        QuotaError = null;

        // If connection generation switched away from what we cached, drop cross-connection cache immediately.
        if (quotaLoadedTeamId != teamId || quotaLoadedGeneration != generation)
        {
            cachedReportedQuotas = [];
            cachedUnreportedQuotas = [];
            quotaFriends.Clear();
            collapsedQuotaFriendIds.Clear();
            RebuildQuotaProjection();
        }

        if (!gateway.SupportsReceiverQuotas)
        {
            if (!IsCurrentQuotaRequest(seq, teamId, generation)) return;
            IsQuotaUnsupported = true;
            quotaScopeDirty = false;
            quotaLoadedTeamId = teamId;
            quotaLoadedGeneration = generation;
            RebuildQuotaProjection();
            IsQuotasLoading = false;
            return;
        }

        try
        {
            var agentsTask = gateway.AdminAsync(admin => admin.GetTeamAgentsAsync(teamId));
            var connectorsTask = TryLoadTeamConnectorsAsync(teamId);

            await Task.WhenAll(agentsTask, connectorsTask);
            if (!IsCurrentQuotaRequest(seq, teamId, generation)) return;

            var agentsResult = await agentsTask;
            var (connectorsAvailable, connectors) = await connectorsTask;
            if (!IsCurrentQuotaRequest(seq, teamId, generation)) return;

            ApplyQuotaSnapshotData(teamId, generation, agentsResult.Agents, connectorsAvailable, connectors);
        }
        catch (NotSupportedException)
        {
            if (!IsCurrentQuotaRequest(seq, teamId, generation)) return;
            // Older Hub or restricted admin endpoint: preserve any same-team/same-generation snapshots per RQ-C1 §4.
            IsQuotaUnsupported = true;
            quotaScopeDirty = false;
            RebuildQuotaProjection();
        }
        catch (Exception exception)
        {
            if (!IsCurrentQuotaRequest(seq, teamId, generation)) return;
            QuotaError = DescribeError(exception);
            RebuildQuotaProjection();
        }
        finally
        {
            if (seq == quotaSequence)
                IsQuotasLoading = false;
        }
    }

    private async Task<(bool Available, IReadOnlyList<ConnectorView> Connectors)> TryLoadTeamConnectorsAsync(Guid teamId)
    {
        try
        {
            var result = await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(teamId));
            return (true, result.Connectors);
        }
        catch (NotSupportedException)
        {
            return (false, []);
        }
    }

    private bool IsCurrentQuotaRequest(int seq, Guid teamId, long generation) =>
        seq == quotaSequence
        && SelectedTeam?.TeamId == teamId
        && gateway.Generation == generation;

    private void ApplyQuotaSnapshotData(
        Guid teamId,
        long generation,
        IReadOnlyList<AgentAdminView> agents,
        bool connectorsAvailable,
        IReadOnlyList<ConnectorView> connectors)
    {
        var sameScope = quotaLoadedTeamId == teamId && quotaLoadedGeneration == generation;
        var priorReportedById = sameScope
            ? cachedReportedQuotas.ToDictionary(item => item.Source.ConnectorId)
            : new Dictionary<Guid, CachedQuotaConnector>();

        var relevantAgents = ExcludeArchivedAgentConnectorsFromQuotas
            ? agents.Where(a => !a.Archived).ToArray()
            : agents;
        // The team agents catalog contains original friends only. The connector catalog supplies
        // receiver metadata, but cannot introduce an identity absent from that friend list.
        quotaFriends = relevantAgents.ToDictionary(agent => agent.AgentId,
            agent => ContractMapping.ToFriend(agent with { Quota = null }, avatars: quotaAvatars));

        var anyNonNullQuota = relevantAgents.Any(a => a.Quota is not null);
        var anyNullQuota = relevantAgents.Any(a => a.Quota is null);
        var nullQuotaAgentIds = relevantAgents
            .Where(a => a.Quota is null)
            .Select(a => a.AgentId)
            .ToHashSet();

        // Active non-revoked connectors directory for this team.
        var activeConnectorsById = new Dictionary<Guid, ConnectorView>();
        if (connectorsAvailable)
        {
            foreach (var c in connectors)
            {
                if (c.RevokedAt is not null) continue;
                if (!quotaFriends.ContainsKey(c.AgentId)) continue;
                activeConnectorsById[c.ConnectorId] = c;
            }
        }

        // Legacy Hub / restricted query where every agent returned Quota == null:
        // preserve still-active snapshots per RQ-C1 §4, remove connectors revoked in a fresh directory,
        // and do NOT classify active connectors as unreported.
        if (relevantAgents.Count > 0 && !anyNonNullQuota)
        {
            IsQuotaUnsupported = true;
            quotaScopeDirty = false;
            quotaLoadedTeamId = teamId;
            quotaLoadedGeneration = generation;
            if (!sameScope)
            {
                cachedReportedQuotas = [];
                cachedUnreportedQuotas = [];
            }
            else if (connectorsAvailable)
            {
                cachedReportedQuotas = cachedReportedQuotas
                    .Where(item => activeConnectorsById.TryGetValue(item.ConnectorId, out var connector) && connector.AgentId == item.AgentId)
                    .Select(item =>
                    {
                        var connector = activeConnectorsById[item.ConnectorId];
                        var harnessName = ResolveHarnessName(item.Source.HarnessName, connector);
                        var displayTag = ResolveDisplayTag(connector.DisplayName, harnessName);
                        return item with { HarnessName = harnessName, DisplayTag = displayTag };
                    })
                    .ToList();
                cachedUnreportedQuotas = cachedUnreportedQuotas
                    .Where(item => activeConnectorsById.TryGetValue(item.ConnectorId, out var connector) && connector.AgentId == item.AgentId)
                    .ToList();
            }
            else
            {
                cachedReportedQuotas.RemoveAll(item => !quotaFriends.ContainsKey(item.AgentId));
                cachedUnreportedQuotas.RemoveAll(item => !quotaFriends.ContainsKey(item.AgentId));
            }
            RebuildQuotaHarnessOptions();
            RebuildQuotaProjection();
            return;
        }

        IsQuotaUnsupported = anyNullQuota;

        // Collect reported sources keyed by ConnectorId, keeping newest ReceivedAt on duplicates.
        var reportedSources = new Dictionary<Guid, (Guid AgentId, ReceiverQuotaSourceView Source)>();
        foreach (var agent in relevantAgents)
        {
            if (agent.Quota is null) continue;
            foreach (var source in agent.Quota.Sources)
            {
                if (connectorsAvailable && (!activeConnectorsById.TryGetValue(source.ConnectorId, out var connector) || connector.AgentId != agent.AgentId))
                    continue;
                if (!reportedSources.TryGetValue(source.ConnectorId, out var existing)
                    || source.ReceivedAt >= existing.Source.ReceivedAt)
                {
                    reportedSources[source.ConnectorId] = (agent.AgentId, source);
                }
            }
        }

        // Preserve prior cached snapshots for agents whose Quota came back null in a partial restricted response.
        if (anyNullQuota && sameScope)
        {
            foreach (var (connectorId, prior) in priorReportedById)
            {
                if (reportedSources.ContainsKey(connectorId)) continue;
                if (connectorsAvailable
                    && activeConnectorsById.TryGetValue(connectorId, out var conn)
                    && conn.AgentId == prior.AgentId && nullQuotaAgentIds.Contains(conn.AgentId))
                {
                    reportedSources[connectorId] = (prior.AgentId, prior.Source);
                }
                else if (!connectorsAvailable && nullQuotaAgentIds.Contains(prior.AgentId))
                {
                    reportedSources[connectorId] = (prior.AgentId, prior.Source);
                }
            }
        }

        var nextReported = new List<CachedQuotaConnector>(reportedSources.Count);
        foreach (var (connectorId, (agentId, source)) in reportedSources)
        {
            activeConnectorsById.TryGetValue(connectorId, out var connector);
            var harnessName = ResolveHarnessName(source.HarnessName, connector);
            var displayTag = ResolveDisplayTag(connector?.DisplayName, harnessName);
            nextReported.Add(new CachedQuotaConnector(connectorId, agentId, harnessName, displayTag, source));
        }

        // Unreported = active non-revoked directory minus reported ConnectorIds
        // (skipping connectors belonging to agents whose Quota field was null/restricted).
        var nextUnreported = new List<CachedUnreportedConnector>();
        if (connectorsAvailable)
        {
            foreach (var connector in activeConnectorsById.Values)
            {
                if (reportedSources.ContainsKey(connector.ConnectorId)) continue;
                if (nullQuotaAgentIds.Contains(connector.AgentId)) continue;
                var harnessName = ResolveHarnessName(null, connector);
                var displayTag = ResolveDisplayTag(connector.DisplayName, harnessName);
                nextUnreported.Add(new CachedUnreportedConnector(connector.ConnectorId, connector.AgentId, harnessName, displayTag));
            }
            nextUnreported.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(
                FormatReceiverDisplayName(a.HarnessName, a.DisplayTag),
                FormatReceiverDisplayName(b.HarnessName, b.DisplayTag)));
        }

        cachedReportedQuotas = nextReported;
        cachedUnreportedQuotas = nextUnreported;
        quotaScopeDirty = false;
        quotaLoadedTeamId = teamId;
        quotaLoadedGeneration = generation;

        RebuildQuotaHarnessOptions();
        RebuildQuotaProjection();
    }

    private static string ResolveHarnessName(string? primary, ConnectorView? connector)
    {
        var name = string.IsNullOrWhiteSpace(primary) ? connector?.HarnessName?.Trim() : primary.Trim();
        if (!string.IsNullOrWhiteSpace(name)) return QuotaText.Brand(name) ?? name;
        // Legacy hand-paired connectors may have no harness name. A currency or a
        // balance meter is not provider identity: several harnesses report both.
        return QuotaText.Brand(connector?.EntryType) ?? QuotaText.Brand(connector?.DisplayName) ?? Loc.T("Member.0357");
    }

    private static string? ResolveDisplayTag(string? displayName, string harnessName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return null;
        var trimmed = displayName.Trim();
        return string.Equals(trimmed, harnessName, StringComparison.OrdinalIgnoreCase) ? null : trimmed;
    }

    private static string FormatReceiverDisplayName(string harnessName, string? displayTag) =>
        string.IsNullOrWhiteSpace(displayTag) ? harnessName : $"{harnessName} · {displayTag}";

    private void RebuildQuotaHarnessOptions()
    {
        var previousHarness = selectedQuotaHarness?.HarnessName;
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in cachedReportedQuotas)
            counts[item.HarnessName] = counts.TryGetValue(item.HarnessName, out var c) ? c + 1 : 1;
        foreach (var item in cachedUnreportedQuotas)
            counts[item.HarnessName] = counts.TryGetValue(item.HarnessName, out var c) ? c + 1 : 1;

        var total = cachedReportedQuotas.Count + cachedUnreportedQuotas.Count;
        var options = new List<UsageQuotaHarnessOption>
        {
            new(null, Loc.T("Usage.Quota.AllHarnesses"), total)
        };
        foreach (var pair in counts.OrderBy(p => p.Key, StringComparer.CurrentCultureIgnoreCase))
            options.Add(new UsageQuotaHarnessOption(pair.Key, pair.Key, pair.Value));

        suppressQuotaProjection = true;
        try
        {
            QuotaHarnessOptions = options;
            var matched = previousHarness is null
                ? options[0]
                : options.FirstOrDefault(o => string.Equals(o.HarnessName, previousHarness, StringComparison.OrdinalIgnoreCase)) ?? options[0];
            selectedQuotaHarness = matched;
            OnPropertyChanged(nameof(SelectedQuotaHarness));
        }
        finally
        {
            suppressQuotaProjection = false;
        }
        NotifyQuotaFilterSummaryChanged();
    }

    private void ToggleQuotaQuickFilter(UsageQuotaQuickFilter filter)
    {
        SelectedQuotaQuickFilter = SelectedQuotaQuickFilter == filter && filter != UsageQuotaQuickFilter.All
            ? UsageQuotaQuickFilter.All
            : filter;
    }

    public void ResetQuotaFilters()
    {
        suppressQuotaProjection = true;
        try
        {
            selectedQuotaHarness = QuotaHarnessOptions.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedQuotaHarness));
            quotaSearchText = string.Empty;
            OnPropertyChanged(nameof(QuotaSearchText));
            OnPropertyChanged(nameof(HasQuotaSearchText));
            selectedQuotaQuickFilter = UsageQuotaQuickFilter.All;
            OnPropertyChanged(nameof(SelectedQuotaQuickFilter));
            selectedQuotaSortOption = QuotaSortOptions.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedQuotaSortOption));
        }
        finally
        {
            suppressQuotaProjection = false;
        }
        NotifyQuotaFilterSummaryChanged();
        CommandManager.InvalidateRequerySuggested();
        RebuildQuotaProjection();
    }

    private void ToggleQuotaCard(Guid agentId)
    {
        var nowCollapsed = !collapsedQuotaFriendIds.Contains(agentId);
        if (nowCollapsed) collapsedQuotaFriendIds.Add(agentId);
        else collapsedQuotaFriendIds.Remove(agentId);

        foreach (var card in QuotaCards)
        {
            if (card.Friend.AgentId == agentId)
            {
                card.IsCollapsed = nowCollapsed;
                break;
            }
        }
        UpdateAreAllQuotaCardsCollapsed();
    }

    private void ToggleAllQuotaCards()
    {
        if (QuotaCards.Count == 0) return;
        var collapseAll = QuotaCards.Any(c => !c.IsCollapsed);
        foreach (var card in QuotaCards)
        {
            if (card.Friend.AgentId is not { } agentId) continue;
            if (collapseAll) collapsedQuotaFriendIds.Add(agentId);
            else collapsedQuotaFriendIds.Remove(agentId);
            card.IsCollapsed = collapseAll;
        }
        UpdateAreAllQuotaCardsCollapsed();
    }

    private void UpdateAreAllQuotaCardsCollapsed()
    {
        AreAllQuotaCardsCollapsed = QuotaCards.Count > 0 && QuotaCards.All(c => c.IsCollapsed);
    }

    private void RefreshQuotaLocalizedText()
    {
        var currentSort = SelectedQuotaSortOption?.Value ?? UsageQuotaSortOption.Urgency;
        suppressQuotaProjection = true;
        try
        {
            QuotaSortOptions = BuildQuotaSortOptions();
            selectedQuotaSortOption = QuotaSortOptions.First(o => o.Value == currentSort);
            OnPropertyChanged(nameof(SelectedQuotaSortOption));
        }
        finally
        {
            suppressQuotaProjection = false;
        }

        RebuildQuotaHarnessOptions();
        RebuildQuotaProjection();
        OnPropertyChanged(nameof(QuotaUnsupportedText));
        OnPropertyChanged(nameof(UnreportedHeaderText));
        NotifyQuotaFilterSummaryChanged();
    }

    private void NotifyQuotaFilterSummaryChanged()
    {
        OnPropertyChanged(nameof(QuotaActiveFilterSummaryText));
        OnPropertyChanged(nameof(HasQuotaActiveFilters));
        if (IsQuotasTab)
        {
            OnPropertyChanged(nameof(ActiveFilterSummaryText));
            OnPropertyChanged(nameof(HasActiveFilterSummary));
        }
    }

    private void RebuildQuotaProjection()
    {
        // Refresh failures keep the last snapshot, but a reset or expiry may have passed since it was read.
        var now = QuotaClock();
        RebuildQuotaPools(now);
        var harnessFilter = SelectedQuotaHarness is { IsAll: false } h ? h.HarnessName : null;
        var query = QuotaSearchText.Trim();

        // 1. Evaluate all cached reported connectors against current clock & apply scope filters (harness + search).
        var scopedReported = new List<EvaluatedQuotaReceiver>(cachedReportedQuotas.Count);
        foreach (var item in cachedReportedQuotas)
        {
            if (harnessFilter is not null && !string.Equals(item.HarnessName, harnessFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            var eval = EvaluateReceiver(item, now);
            if (!MatchesQuotaSearch(eval, query))
                continue;
            scopedReported.Add(eval);
        }

        var scopedUnreported = new List<UsageQuotaUnreportedItem>(cachedUnreportedQuotas.Count);
        foreach (var item in cachedUnreportedQuotas)
        {
            if (harnessFilter is not null && !string.Equals(item.HarnessName, harnessFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            var friend = quotaFriends[item.AgentId];
            if (!MatchesUnreportedSearch(item, friend.Name, query))
                continue;
            var fullName = FormatReceiverDisplayName(item.HarnessName, item.DisplayTag);
            scopedUnreported.Add(new UsageQuotaUnreportedItem(
                item.ConnectorId,
                friend,
                item.HarnessName,
                item.DisplayTag,
                !string.IsNullOrWhiteSpace(item.DisplayTag),
                $"{friend.Name} · {fullName} · {Loc.T("Usage.Quota.UnreportedTag")}"));
        }

        // 2. Build KPI cards from scope-filtered set (unaffected by SelectedQuotaQuickFilter).
        UpdateQuotaKpis(scopedReported, scopedUnreported, now);

        // 3. Apply KPI quick filter to list only.
        var visibleReported = SelectedQuotaQuickFilter switch
        {
            UsageQuotaQuickFilter.Attention => scopedReported.Where(r => r.AttentionMeterCount > 0).ToList(),
            UsageQuotaQuickFilter.ResetWithin24h => scopedReported.Where(r => r.Reset24hMeterCount > 0).ToList(),
            UsageQuotaQuickFilter.Issues => scopedReported.Where(r => r.HasIssue).ToList(),
            _ => scopedReported
        };

        // 4. Sort visible reported cards.
        var sort = SelectedQuotaSortOption?.Value ?? UsageQuotaSortOption.Urgency;
        visibleReported.Sort((a, b) => CompareReceivers(a, b, sort));

        // Receiver-level stats and filters are retained; the sorted sources are presented once per original friend.
        var cards = visibleReported
            .GroupBy(receiver => receiver.AgentId)
            .Select(group => new UsageQuotaFriendCard(quotaFriends[group.Key], group.Select(receiver => receiver.ToSource()).ToArray())
            {
                IsCollapsed = collapsedQuotaFriendIds.Contains(group.Key)
            })
            .ToArray();

        QuotaListMetaText = Loc.F("Usage.Quota.FriendsCount", cards.Length);
        QuotaCards = cards;
        UnreportedQuotaConnectors = scopedUnreported;
        OnPropertyChanged(nameof(SummarySubtitle));
    }

    private void UpdateQuotaKpis(
        IReadOnlyList<EvaluatedQuotaReceiver> reported,
        IReadOnlyList<UsageQuotaUnreportedItem> unreported,
        DateTimeOffset now)
    {
        var total = reported.Count + unreported.Count;
        var healthy = reported.Count(r => !r.HasIssue && r.HasMeters);
        var issues = reported.Count(r => r.HasIssue);
        var emptyCnt = reported.Count(r => !r.HasIssue && !r.HasMeters);
        var unrepCnt = unreported.Count;

        var repParts = new List<string>();
        if (emptyCnt > 0) repParts.Add(Loc.F("Usage.Quota.Kpi.ReportedUnlimited", emptyCnt));
        if (unrepCnt > 0) repParts.Add(Loc.F("Usage.Quota.Kpi.ReportedUnreported", unrepCnt));
        var repSub = repParts.Count > 0 ? string.Join(" · ", repParts) : Loc.T("Usage.Quota.Kpi.ReportedAll");

        QuotaReportedKpi = new UsageQuotaKpiCard(
            UsageQuotaQuickFilter.All,
            Loc.T("Usage.Quota.Kpi.Reported"),
            reported.Count.ToString(CultureInfo.InvariantCulture),
            $"/ {total.ToString(CultureInfo.InvariantCulture)}",
            repSub,
            SelectedQuotaQuickFilter == UsageQuotaQuickFilter.All,
            IsDanger: false,
            IsWarning: false,
            HasShareBar: total > 0,
            OkBarWidth: new GridLength(healthy, GridUnitType.Star),
            IssueBarWidth: new GridLength(issues, GridUnitType.Star),
            EmptyBarWidth: new GridLength(emptyCnt, GridUnitType.Star),
            RemainingBarWidth: new GridLength(unrepCnt, GridUnitType.Star),
            TooltipText: Loc.F("Usage.Quota.Kpi.ReportedTooltip", healthy, issues, emptyCnt, unrepCnt));

        // Attention KPI (counted by meter, excluding stale / offline / refresh-error).
        var exhaustedCnt = reported.Sum(r => r.ExhaustedMeterCount);
        var criticalCnt = reported.Sum(r => r.CriticalMeterCount);
        var lowCnt = reported.Sum(r => r.LowMeterCount);
        var attTotal = exhaustedCnt + criticalCnt + lowCnt;
        var attParts = new List<string>();
        if (exhaustedCnt > 0) attParts.Add(Loc.F("Usage.Quota.Kpi.AttentionExhausted", exhaustedCnt));
        if (criticalCnt > 0) attParts.Add(Loc.F("Usage.Quota.Kpi.AttentionCritical", criticalCnt));
        if (lowCnt > 0) attParts.Add(Loc.F("Usage.Quota.Kpi.AttentionLow", lowCnt));
        var attSub = attParts.Count > 0 ? string.Join(" · ", attParts) : Loc.T("Usage.Quota.Kpi.AttentionSafe");

        QuotaAttentionKpi = new UsageQuotaKpiCard(
            UsageQuotaQuickFilter.Attention,
            Loc.T("Usage.Quota.Kpi.Attention"),
            attTotal.ToString(CultureInfo.InvariantCulture),
            UnitText: null,
            attSub,
            SelectedQuotaQuickFilter == UsageQuotaQuickFilter.Attention,
            IsDanger: exhaustedCnt > 0 || criticalCnt > 0,
            IsWarning: exhaustedCnt == 0 && criticalCnt == 0 && lowCnt > 0,
            HasShareBar: false,
            OkBarWidth: new GridLength(0, GridUnitType.Star),
            IssueBarWidth: new GridLength(0, GridUnitType.Star),
            EmptyBarWidth: new GridLength(0, GridUnitType.Star),
            RemainingBarWidth: new GridLength(1, GridUnitType.Star),
            TooltipText: attSub);

        // 24h Reset KPI (counted by meter).
        var reset24Total = reported.Sum(r => r.Reset24hMeterCount);
        var soonest = reported
            .Where(r => r.SoonestReset24hSpan.HasValue)
            .OrderBy(r => r.SoonestReset24hSpan!.Value)
            .FirstOrDefault();
        var resetSub = soonest is not null
            ? Loc.F("Usage.Quota.Kpi.Reset24hSoonest", FormatResetCountdown(soonest.SoonestReset24hSpan!.Value), soonest.FriendName)
            : Loc.T("Usage.Quota.Kpi.Reset24hNone");

        QuotaReset24hKpi = new UsageQuotaKpiCard(
            UsageQuotaQuickFilter.ResetWithin24h,
            Loc.T("Usage.Quota.Kpi.Reset24h"),
            reset24Total.ToString(CultureInfo.InvariantCulture),
            UnitText: null,
            resetSub,
            SelectedQuotaQuickFilter == UsageQuotaQuickFilter.ResetWithin24h,
            IsDanger: false,
            IsWarning: false,
            HasShareBar: false,
            OkBarWidth: new GridLength(0, GridUnitType.Star),
            IssueBarWidth: new GridLength(0, GridUnitType.Star),
            EmptyBarWidth: new GridLength(0, GridUnitType.Star),
            RemainingBarWidth: new GridLength(1, GridUnitType.Star),
            TooltipText: resetSub);

        // Issues & Stale KPI (counted by receiver, deduplicated per ConnectorId).
        var offlineCnt = reported.Count(r => r.IsOffline);
        var errorCnt = reported.Count(r => r.HasRefreshError);
        var staleOnlyCnt = reported.Count(r => r.IsStale && !r.IsOffline && !r.HasRefreshError);
        var issParts = new List<string>();
        if (offlineCnt > 0) issParts.Add(Loc.F("Usage.Quota.Kpi.IssuesOffline", offlineCnt));
        if (errorCnt > 0) issParts.Add(Loc.F("Usage.Quota.Kpi.IssuesError", errorCnt));
        if (staleOnlyCnt > 0) issParts.Add(Loc.F("Usage.Quota.Kpi.IssuesStale", staleOnlyCnt));
        var issSub = issParts.Count > 0 ? string.Join(" · ", issParts) : Loc.T("Usage.Quota.Kpi.IssuesAllOk");

        QuotaIssuesKpi = new UsageQuotaKpiCard(
            UsageQuotaQuickFilter.Issues,
            Loc.T("Usage.Quota.Kpi.Issues"),
            issues.ToString(CultureInfo.InvariantCulture),
            UnitText: null,
            issSub,
            SelectedQuotaQuickFilter == UsageQuotaQuickFilter.Issues,
            IsDanger: false,
            IsWarning: issues > 0,
            HasShareBar: false,
            OkBarWidth: new GridLength(0, GridUnitType.Star),
            IssueBarWidth: new GridLength(0, GridUnitType.Star),
            EmptyBarWidth: new GridLength(0, GridUnitType.Star),
            RemainingBarWidth: new GridLength(1, GridUnitType.Star),
            TooltipText: issSub);
    }

    private EvaluatedQuotaReceiver EvaluateReceiver(CachedQuotaConnector item, DateTimeOffset now)
    {
        var source = item.Source;
        var snapshot = source.Snapshot;
        var staleAfter = snapshot.StaleAfterSeconds is { } sec and > 0
            ? TimeSpan.FromSeconds(sec)
            : DefaultQuotaStaleAfter;
        var hasRefreshError = snapshot.Error is not null;
        var isOffline = !source.Live;
        var snapshotStale = now - snapshot.ObservedAt > staleAfter;

        var rows = new List<UsageQuotaMeterRow>(snapshot.Meters.Count);
        var exhaustedCnt = 0;
        var criticalCnt = 0;
        var lowCnt = 0;
        var reset24Cnt = 0;
        TimeSpan? soonestReset24 = null;
        TimeSpan? nearestResetAny = null;
        var anyMeterStale = false;
        QuotaMeterViewModel? tightMeter = null;

        foreach (var rawMeter in snapshot.Meters)
        {
            var vm = new QuotaMeterViewModel(rawMeter, snapshot.ObservedAt, staleAfter, source.Live, now, showWholeNumbers: true);
            if (vm.IsStale) anyMeterStale = true;

            var isInactive = vm.IsStale || vm.IsOffline || hasRefreshError;
            var isUnknown = rawMeter.Remaining is null;
            var isUrgent = !isInactive && vm.Level >= QuotaLevel.Low;
            var isCritical = !isInactive && vm.Level >= QuotaLevel.Critical;

            if (!isInactive)
            {
                if (vm.Level == QuotaLevel.Exhausted) exhaustedCnt++;
                else if (vm.Level == QuotaLevel.Critical) criticalCnt++;
                else if (vm.Level == QuotaLevel.Low) lowCnt++;

                if (vm.Level >= QuotaLevel.Low && IsTighter(vm, tightMeter))
                    tightMeter = vm;
            }

            string resetRel = string.Empty;
            string resetDate = string.Empty;
            var isResetSoon = false;
            if (rawMeter.ResetsAt is { } resetAt)
            {
                resetDate = ShowQuotaResetDate ? resetAt.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) : string.Empty;
                if (resetAt <= now)
                {
                    resetRel = Loc.T("Usage.Quota.ResetPassed");
                }
                else
                {
                    var span = resetAt - now;
                    resetRel = FormatResetCountdown(span);
                    isResetSoon = !isInactive && span < ResetSoonThreshold;

                    if (!nearestResetAny.HasValue || span < nearestResetAny.Value)
                        nearestResetAny = span;

                    var resetExcludedByError = ExcludeRefreshErrorFromReset24h && hasRefreshError;
                    if (!vm.IsStale && !vm.IsOffline && !resetExcludedByError && span <= Reset24hHorizon)
                    {
                        reset24Cnt++;
                        if (!soonestReset24.HasValue || span < soonestReset24.Value)
                            soonestReset24 = span;
                    }
                }
            }
            else if (rawMeter.WindowSeconds is { } ws and > 0 && rawMeter.Kind == ReceiverQuotaKinds.Window)
            {
                resetRel = vm.ResetText;
            }

            var stateTag = vm.IsResetPassed ? Loc.T("Usage.Quota.Badge.ResetPassed") : (vm.IsEstimated ? vm.QualityText : null);
            var levelText = !isInactive ? vm.LevelText : string.Empty;
            var clampedRatio = vm.HasRatio ? Math.Clamp(vm.Ratio, 0d, 1d) : double.NaN;

            rows.Add(new UsageQuotaMeterRow(
                vm.Id,
                vm.Label,
                clampedRatio,
                vm.HasRatio,
                vm.Level,
                levelText,
                !string.IsNullOrEmpty(levelText),
                stateTag,
                !string.IsNullOrEmpty(stateTag),
                isInactive,
                isUrgent,
                isCritical,
                vm.ValueText,
                isUnknown,
                resetRel,
                resetDate,
                !string.IsNullOrEmpty(resetRel),
                isResetSoon,
                vm.AccessibleText));
        }

        var isStale = snapshotStale || anyMeterStale;
        var hasIssue = isOffline || isStale || hasRefreshError;

        var badges = new List<UsageQuotaStatusBadge>();
        if (isOffline)
            badges.Add(new UsageQuotaStatusBadge(Loc.T("Member.0364"), QuotaBadgeKind.Neutral, Loc.T("Member.0358")));
        if (snapshot.Error is { } err)
        {
            var errName = QuotaText.Error(err.Code);
            badges.Add(new UsageQuotaStatusBadge(
                Loc.F("Usage.Quota.Badge.RefreshFailed", errName),
                QuotaBadgeKind.Warning,
                Loc.F("Usage.Quota.Badge.RefreshFailedTooltip", FormatRelativeAge(err.At, now))));
        }
        else if (isStale)
        {
            badges.Add(new UsageQuotaStatusBadge(Loc.T("Member.0363"), QuotaBadgeKind.Neutral));
        }

        var connState = hasRefreshError
            ? UsageQuotaConnectionState.Error
            : (source.Live ? UsageQuotaConnectionState.Online : UsageQuotaConnectionState.Offline);
        var connTooltip = connState switch
        {
            UsageQuotaConnectionState.Error => Loc.T("Usage.Quota.Conn.Error"),
            UsageQuotaConnectionState.Offline => Loc.T("Usage.Quota.Conn.Offline"),
            _ => Loc.T("Usage.Quota.Conn.Online")
        };

        var urgencyScore = tightMeter is not null
            ? ((int)tightMeter.Level * 1000 + (int)Math.Round((1d - Math.Clamp(double.IsNaN(tightMeter.Ratio) ? 0d : tightMeter.Ratio, 0d, 1d)) * 100d))
            : hasRefreshError ? 500
            : snapshot.Meters.Count == 0 ? -50
            : (isOffline || isStale) ? 10
            : 100;

        var emptyText = snapshot.Error?.Code == ReceiverQuotaErrorCodes.Unsupported
            ? Loc.T("Member.0355")
            : Loc.T("Usage.Quota.EmptyMeters");

        var updatedRel = FormatRelativeAge(snapshot.ObservedAt, now);
        var updatedTooltip = Loc.T("Member.0353") + QuotaText.When(snapshot.ObservedAt, now);
        var plan = string.IsNullOrWhiteSpace(snapshot.Plan) ? null : snapshot.Plan.Trim();
        var displayName = FormatReceiverDisplayName(item.HarnessName, item.DisplayTag);

        return new EvaluatedQuotaReceiver(
            item.ConnectorId,
            item.AgentId,
            quotaFriends[item.AgentId].Name,
            item.HarnessName,
            item.DisplayTag,
            displayName,
            plan,
            connState,
            connTooltip,
            badges,
            updatedRel,
            updatedTooltip,
            snapshot.ObservedAt,
            isOffline,
            isStale,
            hasRefreshError,
            hasIssue,
            CollapsedTightText: tightMeter?.CompactText,
            CollapsedTightLevel: tightMeter?.Level ?? QuotaLevel.Unknown,
            EmptyText: emptyText,
            Meters: rows,
            ExhaustedMeterCount: exhaustedCnt,
            CriticalMeterCount: criticalCnt,
            LowMeterCount: lowCnt,
            Reset24hMeterCount: reset24Cnt,
            SoonestReset24hSpan: soonestReset24,
            NearestResetSpan: nearestResetAny,
            UrgencyScore: urgencyScore);
    }

    private static bool IsTighter(QuotaMeterViewModel candidate, QuotaMeterViewModel? current)
    {
        if (current is null) return true;
        if (candidate.Level != current.Level) return candidate.Level > current.Level;
        var cr = double.IsNaN(candidate.Ratio) ? double.MaxValue : candidate.Ratio;
        var cur = double.IsNaN(current.Ratio) ? double.MaxValue : current.Ratio;
        return cr < cur;
    }

    private static bool MatchesQuotaSearch(EvaluatedQuotaReceiver r, string query)
    {
        if (string.IsNullOrEmpty(query)) return true;
        if (ContainsIgnoreCase(r.FriendName, query)
            || ContainsIgnoreCase(r.HarnessName, query)
            || ContainsIgnoreCase(r.DisplayTag, query)
            || ContainsIgnoreCase(r.Plan, query))
            return true;
        foreach (var b in r.StatusBadges)
        {
            if (ContainsIgnoreCase(b.Text, query)) return true;
        }
        foreach (var m in r.Meters)
        {
            if (ContainsIgnoreCase(m.Label, query)
                || ContainsIgnoreCase(m.ValueText, query)
                || ContainsIgnoreCase(m.LevelText, query)
                || ContainsIgnoreCase(m.StateTag, query))
                return true;
        }
        return false;
    }

    private static bool MatchesUnreportedSearch(CachedUnreportedConnector item, string friendName, string query)
    {
        if (string.IsNullOrEmpty(query)) return true;
        return ContainsIgnoreCase(friendName, query)
            || ContainsIgnoreCase(item.HarnessName, query)
            || ContainsIgnoreCase(item.DisplayTag, query)
            || ContainsIgnoreCase(Loc.T("Usage.Quota.UnreportedTag"), query);
    }

    private static bool ContainsIgnoreCase(string? source, string needle) =>
        !string.IsNullOrEmpty(source) && source.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static int CompareReceivers(EvaluatedQuotaReceiver a, EvaluatedQuotaReceiver b, UsageQuotaSortOption sort) => sort switch
    {
        UsageQuotaSortOption.Urgency =>
            b.UrgencyScore.CompareTo(a.UrgencyScore) is var c && c != 0
                ? c
                : StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName),
        UsageQuotaSortOption.NearestReset =>
            (a.NearestResetSpan ?? TimeSpan.MaxValue).CompareTo(b.NearestResetSpan ?? TimeSpan.MaxValue) is var c && c != 0
                ? c
                : b.UrgencyScore.CompareTo(a.UrgencyScore),
        UsageQuotaSortOption.LastUpdated =>
            b.ObservedAt.CompareTo(a.ObservedAt) is var c && c != 0
                ? c
                : StringComparer.CurrentCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName),
        _ => StringComparer.CurrentCultureIgnoreCase.Compare(a.FriendName, b.FriendName)
    };

    private static string FormatRelativeAge(DateTimeOffset at, DateTimeOffset now)
    {
        var elapsed = now - at;
        if (elapsed < TimeSpan.FromMinutes(1)) return Loc.T("Member.0331");
        if (elapsed < TimeSpan.FromHours(1)) return Loc.F("Member.0332", (int)elapsed.TotalMinutes);
        if (elapsed < TimeSpan.FromDays(1)) return Loc.F("Member.0333", (int)elapsed.TotalHours);
        return Loc.F("Usage.Quota.Updated.DaysAgo", (int)elapsed.TotalDays);
    }

    private static string FormatResetCountdown(TimeSpan span)
    {
        if (span < TimeSpan.FromMinutes(1))
            return Loc.F("Usage.Quota.ResetIn", Loc.T("Member.0388"));
        if (span < TimeSpan.FromHours(1))
            return Loc.F("Usage.Quota.ResetIn", Loc.F("Member.0387", Math.Max(1, (int)Math.Round(span.TotalMinutes))));
        if (span < TimeSpan.FromDays(1))
        {
            var h = (int)span.TotalHours;
            var m = span.Minutes;
            var dur = m == 0 ? Loc.F("Member.0385", h) : Loc.F("Member.0386", h, m);
            return Loc.F("Usage.Quota.ResetIn", dur);
        }
        var days = (int)span.TotalDays;
        var hours = span.Hours;
        var dayDur = hours == 0
            ? Loc.F("Member.0384", days)
            : $"{Loc.F("Member.0384", days)} {Loc.F("Member.0385", hours)}";
        return Loc.F("Usage.Quota.ResetIn", dayDur);
    }

    private static string QuotaQuickFilterLabel(UsageQuotaQuickFilter filter) => filter switch
    {
        UsageQuotaQuickFilter.Attention => Loc.T("Usage.Quota.Kpi.Attention"),
        UsageQuotaQuickFilter.ResetWithin24h => Loc.T("Usage.Quota.Kpi.Reset24h"),
        UsageQuotaQuickFilter.Issues => Loc.T("Usage.Quota.Kpi.Issues"),
        _ => Loc.T("Usage.Quota.Kpi.Reported")
    };

    private static IReadOnlyList<UsageFilterOption<UsageQuotaSortOption>> BuildQuotaSortOptions() =>
    [
        new(UsageQuotaSortOption.Urgency, Loc.T("Usage.Quota.Sort.Urgency")),
        new(UsageQuotaSortOption.NearestReset, Loc.T("Usage.Quota.Sort.NearestReset")),
        new(UsageQuotaSortOption.LastUpdated, Loc.T("Usage.Quota.Sort.LastUpdated")),
        new(UsageQuotaSortOption.Name, Loc.T("Usage.Quota.Sort.Name"))
    ];

    private static UsageQuotaKpiCard EmptyQuotaKpi(UsageQuotaQuickFilter filter, string labelKey) => new(
        filter,
        Loc.T(labelKey),
        "0",
        null,
        string.Empty,
        filter == UsageQuotaQuickFilter.All,
        IsDanger: false,
        IsWarning: false,
        HasShareBar: false,
        OkBarWidth: new GridLength(0, GridUnitType.Star),
        IssueBarWidth: new GridLength(0, GridUnitType.Star),
        EmptyBarWidth: new GridLength(0, GridUnitType.Star),
        RemainingBarWidth: new GridLength(1, GridUnitType.Star),
        TooltipText: string.Empty);

    private sealed record CachedQuotaConnector(
        Guid ConnectorId,
        Guid AgentId,
        string HarnessName,
        string? DisplayTag,
        ReceiverQuotaSourceView Source);

    private sealed record CachedUnreportedConnector(
        Guid ConnectorId,
        Guid AgentId,
        string HarnessName,
        string? DisplayTag);

    private sealed record EvaluatedQuotaReceiver(
        Guid ConnectorId,
        Guid AgentId,
        string FriendName,
        string HarnessName,
        string? DisplayTag,
        string DisplayName,
        string? Plan,
        UsageQuotaConnectionState ConnectionState,
        string ConnectionTooltip,
        IReadOnlyList<UsageQuotaStatusBadge> StatusBadges,
        string UpdatedText,
        string UpdatedTooltip,
        DateTimeOffset ObservedAt,
        bool IsOffline,
        bool IsStale,
        bool HasRefreshError,
        bool HasIssue,
        string? CollapsedTightText,
        QuotaLevel CollapsedTightLevel,
        string EmptyText,
        IReadOnlyList<UsageQuotaMeterRow> Meters,
        int ExhaustedMeterCount,
        int CriticalMeterCount,
        int LowMeterCount,
        int Reset24hMeterCount,
        TimeSpan? SoonestReset24hSpan,
        TimeSpan? NearestResetSpan,
        int UrgencyScore)
    {
        public bool HasMeters => Meters.Count > 0;
        public int AttentionMeterCount => ExhaustedMeterCount + CriticalMeterCount + LowMeterCount;

        public UsageQuotaSource ToSource()
        {
            var statusSummary = StatusBadges.Count > 0 ? "，" + string.Join("、", StatusBadges.Select(b => b.Text)) : string.Empty;
            var meterSummary = HasMeters ? string.Join("，", Meters.Select(m => m.AccessibleText)) : EmptyText;
            var accessible = $"{DisplayName}{(Plan is null ? string.Empty : $"（{Plan}）")}{statusSummary}：{meterSummary}。{UpdatedTooltip}";
            return new UsageQuotaSource
            {
                ConnectorId = ConnectorId,
                HarnessName = HarnessName,
                DisplayTag = DisplayTag,
                Plan = Plan,
                ConnectionState = ConnectionState,
                ConnectionTooltip = ConnectionTooltip,
                StatusBadges = StatusBadges,
                UpdatedText = UpdatedText,
                UpdatedTooltip = UpdatedTooltip,
                CollapsedTightText = CollapsedTightText,
                CollapsedTightLevel = CollapsedTightLevel,
                EmptyText = EmptyText,
                Meters = Meters,
                AccessibleText = accessible
            };
        }
    }
}
