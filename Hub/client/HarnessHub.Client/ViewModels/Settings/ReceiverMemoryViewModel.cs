using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Settings;

public enum ReceiverMemoryScopeFilter
{
    All,
    Conversation,
    Friend,
    Global
}

internal sealed record ReceiverMemoryRouteSnapshot(
    Guid ProjectId,
    string ProjectName,
    bool IsDirect,
    MemberView Member,
    string? BranchLabel = null);

internal sealed record ReceiverMemoryRouteTarget(
    Guid ProjectId,
    string ProjectName,
    Guid MembershipId,
    Guid AgentId,
    string AgentName,
    bool IsClone,
    string? BranchLabel,
    Guid ConnectorId,
    Guid ReceiverInstanceId,
    long Generation,
    Guid? WorkspaceRequestId);

public sealed class ReceiverMemoryRouteStatusItem : ObservableObject
{
    private readonly Func<string> statusProvider;
    private readonly Func<string?> detailProvider;

    internal ReceiverMemoryRouteStatusItem(
        string displayName,
        string scopeHint,
        string tone,
        bool isReady,
        bool isPartial,
        Func<string> statusProvider,
        Func<string?> detailProvider)
    {
        DisplayName = displayName;
        ScopeHint = scopeHint;
        Tone = tone;
        IsReady = isReady;
        IsPartial = isPartial;
        this.statusProvider = statusProvider;
        this.detailProvider = detailProvider;
        ObserveLanguage(nameof(StatusText), nameof(Detail));
    }

    public string DisplayName { get; }
    public string ScopeHint { get; }
    public string Tone { get; }
    public bool IsReady { get; }
    public bool IsPartial { get; }
    public string StatusText => statusProvider();
    public string? Detail => detailProvider();
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
}

public sealed class ReceiverMemoryDirectoryItem : ObservableObject
{
    internal ReceiverMemoryDirectoryItem(
        string key,
        long revision,
        DateTimeOffset updatedAt,
        bool canView,
        string scope,
        string? rootId,
        bool validRootId,
        ReceiverMemoryRouteTarget target,
        bool isPartial,
        bool showRootSuffix,
        string? receiverDisambiguator,
        bool mergedAcrossRoutes,
        ICommand viewCommand)
    {
        Key = key;
        Revision = revision;
        UpdatedAt = updatedAt;
        CanView = canView;
        Scope = scope;
        RootId = rootId;
        ValidRootId = validRootId;
        Target = target;
        IsPartial = isPartial;
        ShowRootSuffix = showRootSuffix;
        ReceiverDisambiguator = receiverDisambiguator;
        MergedAcrossRoutes = mergedAcrossRoutes;
        ViewCommand = viewCommand;
        ObserveLanguage(nameof(ScopeLabel), nameof(LocationLabel), nameof(RevisionSummary), nameof(AuthHintText), nameof(ViewToolTip), nameof(AccessibleName));
    }

    public string Key { get; }
    public long Revision { get; }
    public DateTimeOffset UpdatedAt { get; }
    public bool CanView { get; }
    public string Scope { get; }
    public string? RootId { get; }
    public bool ValidRootId { get; }
    internal ReceiverMemoryRouteTarget Target { get; }
    public bool IsPartial { get; }
    public bool ShowRootSuffix { get; }
    public string? ReceiverDisambiguator { get; }
    public bool MergedAcrossRoutes { get; }
    public ICommand ViewCommand { get; }

    public string ScopeLabel => Scope switch
    {
        "conversation" => Loc.T("Memory.ScopeLabel.Conversation"),
        "friend" => Loc.T("Memory.ScopeLabel.Friend"),
        "global" => Loc.T("Memory.ScopeLabel.Global"),
        _ => Scope
    };

    public string LocationLabel
    {
        get
        {
            var rootSuffix = ShowRootSuffix && !string.IsNullOrEmpty(RootId)
                ? Loc.F("Memory.Location.MultiRootSuffix", RootId[..Math.Min(8, RootId.Length)])
                : string.Empty;
            var receiverSuffix = !string.IsNullOrWhiteSpace(ReceiverDisambiguator)
                ? Loc.F("Memory.Location.ReceiverSuffix", ReceiverDisambiguator)
                : string.Empty;
            var cloneSuffix = Target.IsClone ? Loc.T("Memory.Location.CloneSuffix") : string.Empty;
            return Scope switch
            {
                "conversation" => Loc.F("Memory.Location.Conversation", Target.AgentName + cloneSuffix, Target.ProjectName)
                    + (string.IsNullOrWhiteSpace(Target.BranchLabel) ? string.Empty : $" ({Target.BranchLabel})"),
                "friend" => Loc.F("Memory.Location.Friend", Target.AgentName + cloneSuffix) + receiverSuffix + rootSuffix,
                "global" => Loc.F("Memory.Location.Global", Target.AgentName) + receiverSuffix + rootSuffix,
                _ => Target.AgentName
            };
        }
    }

    public string RevisionSummary => string.Format(
        CultureInfo.InvariantCulture,
        "rev {0} · {1:yyyy-MM-dd HH:mm}",
        Revision,
        UpdatedAt.ToLocalTime());

    public string UpdatedTooltip => UpdatedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    public bool ShowsAuthHint => !CanView;
    public string AuthHintText => ShowsAuthHint ? Loc.T("Memory.ViewAuthHint") : string.Empty;
    public string ViewToolTip => CanView ? AccessibleName : Loc.T("Memory.ViewUnavailableReason");
    public string AccessibleName => CanView
        ? $"{Key} · {ScopeLabel} · {LocationLabel}"
        : $"{Key} · {ScopeLabel} · {LocationLabel} · {Loc.T("Memory.ViewAuthHint")}";
}

/// <summary>Transient single-entry View state; fetches on demand and drops plaintext content immediately when closed.</summary>
public sealed class ReceiverMemoryViewerViewModel : ObservableObject
{
    private readonly ServiceGateway gateway;
    private readonly ReceiverMemoryDirectoryItem item;
    private CancellationTokenSource? loadCts;
    private bool isLoading;
    private string content = string.Empty;
    private string? error;
    private bool closed;

    internal ReceiverMemoryViewerViewModel(ServiceGateway gateway, ReceiverMemoryDirectoryItem item)
    {
        this.gateway = gateway;
        this.item = item;
        RetryCommand = new RelayCommand(() => _ = LoadAsync(), () => item.CanView && !IsLoading && !closed);
        ObserveLanguage(nameof(Title), nameof(MetaText), nameof(ReadOnlyNote));
    }

    public string Title => item.Key;
    public string MetaText => Loc.F(
        "Memory.Viewer.MetaFormat",
        item.ScopeLabel,
        item.LocationLabel,
        item.Revision,
        item.UpdatedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture));
    public string ReadOnlyNote => Loc.T("Memory.Viewer.ReadOnlyNote");
    public ICommand RetryCommand { get; }

    public bool IsLoading
    {
        get => isLoading;
        private set
        {
            if (SetProperty(ref isLoading, value))
            {
                OnPropertyChanged(nameof(HasContent));
            }
        }
    }

    public string Content
    {
        get => content;
        private set
        {
            if (SetProperty(ref content, value))
            {
                OnPropertyChanged(nameof(HasContent));
            }
        }
    }

    public bool HasContent => !IsLoading && !string.IsNullOrEmpty(Content);

    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => Error is not null;

    public async Task LoadAsync()
    {
        if (closed || IsLoading) return;
        if (!item.CanView)
        {
            Content = string.Empty;
            Error = Loc.T("Memory.ViewUnavailableReason");
            return;
        }

        loadCts?.Cancel();
        loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        loadCts = cts;

        IsLoading = true;
        Error = null;
        Content = string.Empty;
        try
        {
            if (!item.ValidRootId || string.IsNullOrWhiteSpace(item.RootId))
            {
                Error = Loc.T("Memory.Viewer.Error.Unavailable");
                return;
            }

            var target = item.Target;
            var result = await gateway.ReadReceiverMemoryAsync(
                target.ProjectId,
                new ReceiverMemoryQuery
                {
                    MembershipId = target.MembershipId,
                    ConnectorId = target.ConnectorId,
                    ReceiverInstanceId = target.ReceiverInstanceId,
                    Generation = target.Generation,
                    WorkspaceRequestId = target.WorkspaceRequestId,
                    Scope = item.Scope,
                    Key = item.Key,
                    ExpectedRevision = item.Revision,
                    RootId = item.RootId
                },
                cts.Token);

            if (closed || cts.IsCancellationRequested) return;

            if (!string.Equals(result.State, "ready", StringComparison.Ordinal))
            {
                Error = MapErrorCode(result.ErrorCode);
                return;
            }

            if (!string.Equals(result.Scope, item.Scope, StringComparison.Ordinal)
                || !string.Equals(result.RootId, item.RootId, StringComparison.Ordinal)
                || !string.Equals(result.Key, item.Key, StringComparison.Ordinal)
                || result.Revision != item.Revision
                || result.Content is null)
            {
                Error = Loc.T("Memory.Viewer.Error.Mismatch");
                return;
            }

            Content = result.Content;
        }
        catch (OperationCanceledException)
        {
            // Expected on close.
        }
        catch (HarnessHubBusinessException exception)
        {
            if (!closed) Error = MapBusinessError(exception);
        }
        catch (Exception exception)
        {
            if (!closed) Error = Loc.F("Memory.Viewer.Error.Unknown", UiError.From(exception).Message);
        }
        finally
        {
            if (ReferenceEquals(loadCts, cts))
            {
                loadCts = null;
                cts.Dispose();
            }
            IsLoading = false;
        }
    }

    public void ReleaseAndClose()
    {
        closed = true;
        loadCts?.Cancel();
        loadCts?.Dispose();
        loadCts = null;
        Content = string.Empty;
        Error = null;
    }

    internal static string MapErrorCode(string? errorCode) => errorCode switch
    {
        "forbidden" => Loc.T("Memory.Viewer.Error.Forbidden"),
        "unavailable" => Loc.T("Memory.Viewer.Error.Unavailable"),
        "unsupported" => Loc.T("Memory.Viewer.Error.Unsupported"),
        "stale" => Loc.T("Memory.Viewer.Error.Stale"),
        "not_found" => Loc.T("Memory.Viewer.Error.NotFound"),
        "conflict" => Loc.T("Memory.Viewer.Error.Conflict"),
        "corrupt" => Loc.T("Memory.Viewer.Error.Corrupt"),
        "busy" => Loc.T("Memory.Viewer.Error.Busy"),
        "too_large" => Loc.T("Memory.Viewer.Error.TooLarge"),
        _ => Loc.F("Memory.Viewer.Error.Unknown", errorCode ?? "unavailable")
    };

    private static string MapBusinessError(HarnessHubBusinessException exception) => exception.Code switch
    {
        BusinessErrorCodes.Forbidden => Loc.T("Memory.Viewer.Error.Forbidden"),
        BusinessErrorCodes.UnsupportedCapability => Loc.T("Memory.Viewer.Error.Unsupported"),
        BusinessErrorCodes.VersionConflict or BusinessErrorCodes.ReceiverConflict => Loc.T("Memory.Viewer.Error.Conflict"),
        BusinessErrorCodes.ParticipationStale => Loc.T("Memory.Viewer.Error.Stale"),
        BusinessErrorCodes.NotFound => Loc.T("Memory.Viewer.Error.NotFound"),
        BusinessErrorCodes.ResourceBusy => Loc.T("Memory.Viewer.Error.Busy"),
        BusinessErrorCodes.ServiceUnreachable => Loc.T("Memory.Viewer.Error.Unavailable"),
        _ => exception.Message
    };
}

/// <summary>
/// Full-width read-only Receiver Memory browser in AllSettings (C12). Never reads private filesystem paths,
/// never caches note bodies, and never polls in background.
/// </summary>
public sealed class ReceiverMemoryViewModel : ObservableObject
{
    private static readonly Regex RootIdPattern = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    private readonly ServiceGateway gateway;
    private readonly Func<Task<Guid?>> resolveTeam;
    private readonly Func<IReadOnlyList<ReceiverMemoryRouteSnapshot>>? getOpenRoutes;
    private readonly List<ReceiverMemoryDirectoryItem> allItems = [];

    private bool opened;
    private bool isRefreshing;
    private long epoch;
    private CancellationTokenSource? refreshCts;
    private bool isHubUnsupported;
    private bool hasPartialDirectory;
    private bool hasUnavailableRoutes;
    private bool isRoutesExpanded;
    private string? error;
    private string searchText = string.Empty;
    private ReceiverMemoryScopeFilter scopeFilter = ReceiverMemoryScopeFilter.All;
    private int readyRouteCount;
    private int unavailableRouteCount;
    private bool isCompactLayout;

    internal ReceiverMemoryViewModel(
        ServiceGateway gateway,
        Func<Task<Guid?>> resolveTeam,
        Func<IReadOnlyList<ReceiverMemoryRouteSnapshot>>? getOpenRoutes = null)
    {
        this.gateway = gateway;
        this.resolveTeam = resolveTeam;
        this.getOpenRoutes = getOpenRoutes;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => CanRefresh);
        ClearSearchCommand = new RelayCommand(() => SearchText = string.Empty, () => HasSearchText);
        DismissErrorCommand = new RelayCommand(() => Error = null, () => HasError);
        ToggleRoutesCommand = new RelayCommand(() => IsRoutesExpanded = !IsRoutesExpanded);
        ObserveLanguage<ReceiverMemoryViewModel>(static self =>
        {
            self.OnPropertyChanged(nameof(RefreshButtonText));
            self.OnPropertyChanged(nameof(RouteSummaryText));
            self.OnPropertyChanged(nameof(RoutesToggleText));
            self.OnPropertyChanged(nameof(EmptyText));
            self.OnPropertyChanged(nameof(UnavailableText));
        });
    }

    public event Action<ReceiverMemoryViewerViewModel>? ViewRequested;

    public ObservableCollection<ReceiverMemoryRouteStatusItem> Routes { get; } = [];
    public ObservableCollection<ReceiverMemoryDirectoryItem> FilteredItems { get; } = [];

    public ICommand RefreshCommand { get; }
    public ICommand ClearSearchCommand { get; }
    public ICommand DismissErrorCommand { get; }
    public ICommand ToggleRoutesCommand { get; }

    public bool IsHubUnsupported
    {
        get => isHubUnsupported;
        private set
        {
            if (SetProperty(ref isHubUnsupported, value))
            {
                OnPropertyChanged(nameof(IsUnavailable));
                OnPropertyChanged(nameof(UnavailableText));
                OnPropertyChanged(nameof(EmptyText));
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    public bool IsUnavailable => IsHubUnsupported;
    public string UnavailableText => IsHubUnsupported ? Loc.T("Memory.HubUnsupported") : string.Empty;

    public bool IsRefreshing
    {
        get => isRefreshing;
        private set
        {
            if (SetProperty(ref isRefreshing, value))
            {
                OnPropertyChanged(nameof(CanRefresh));
                OnPropertyChanged(nameof(RefreshButtonText));
                OnPropertyChanged(nameof(IsEmpty));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsCompactLayout
    {
        get => isCompactLayout;
        internal set
        {
            if (SetProperty(ref isCompactLayout, value))
            {
                OnPropertyChanged(nameof(ScopeColumnWidth));
                OnPropertyChanged(nameof(RevisionColumnWidth));
            }
        }
    }

    public GridLength ScopeColumnWidth => IsCompactLayout ? new GridLength(60) : new GridLength(86);
    public GridLength RevisionColumnWidth => IsCompactLayout ? new GridLength(0) : new GridLength(134);

    public bool CanRefresh => opened && !IsRefreshing;
    public string RefreshButtonText => IsRefreshing ? Loc.T("Memory.Refreshing") : Loc.T("Memory.Refresh");

    public bool HasPartialDirectory
    {
        get => hasPartialDirectory;
        private set
        {
            if (SetProperty(ref hasPartialDirectory, value))
            {
                OnPropertyChanged(nameof(EmptyText));
            }
        }
    }

    public bool HasUnavailableRoutes
    {
        get => hasUnavailableRoutes;
        private set
        {
            if (SetProperty(ref hasUnavailableRoutes, value))
            {
                OnPropertyChanged(nameof(EmptyText));
            }
        }
    }

    public bool IsRoutesExpanded
    {
        get => isRoutesExpanded;
        set => SetProperty(ref isRoutesExpanded, value);
    }

    public bool HasRoutes => Routes.Count > 0;
    public string RouteSummaryText => Loc.F("Memory.RouteSummaryFormat", readyRouteCount, unavailableRouteCount);
    public string RoutesToggleText => Loc.F("Memory.Routes.Toggle", Routes.Count);

    public string? Error
    {
        get => error;
        private set
        {
            if (SetProperty(ref error, value))
            {
                OnPropertyChanged(nameof(HasError));
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    public ReceiverMemoryScopeFilter ScopeFilter
    {
        get => scopeFilter;
        set
        {
            if (!SetProperty(ref scopeFilter, value)) return;
            OnPropertyChanged(nameof(IsScopeAll));
            OnPropertyChanged(nameof(IsScopeConversation));
            OnPropertyChanged(nameof(IsScopeFriend));
            OnPropertyChanged(nameof(IsScopeGlobal));
            ApplyFilter();
        }
    }

    public bool IsScopeAll { get => ScopeFilter == ReceiverMemoryScopeFilter.All; set { if (value) ScopeFilter = ReceiverMemoryScopeFilter.All; } }
    public bool IsScopeConversation { get => ScopeFilter == ReceiverMemoryScopeFilter.Conversation; set { if (value) ScopeFilter = ReceiverMemoryScopeFilter.Conversation; } }
    public bool IsScopeFriend { get => ScopeFilter == ReceiverMemoryScopeFilter.Friend; set { if (value) ScopeFilter = ReceiverMemoryScopeFilter.Friend; } }
    public bool IsScopeGlobal { get => ScopeFilter == ReceiverMemoryScopeFilter.Global; set { if (value) ScopeFilter = ReceiverMemoryScopeFilter.Global; } }

    public string SearchText
    {
        get => searchText;
        set
        {
            var normalized = value ?? string.Empty;
            if (!SetProperty(ref searchText, normalized)) return;
            OnPropertyChanged(nameof(HasSearchText));
            ApplyFilter();
        }
    }

    public bool HasSearchText => !string.IsNullOrWhiteSpace(SearchText);
    public bool HasItems => FilteredItems.Count > 0;
    public bool IsEmpty => !IsHubUnsupported && !IsRefreshing && FilteredItems.Count == 0 && Error is null;

    public string EmptyText => HasPartialDirectory || HasUnavailableRoutes
        ? Loc.T("Memory.EmptyPartialOrUnavailable")
        : Loc.T("Memory.EmptyClean");

    public async Task OpenAsync()
    {
        opened = true;
        OnPropertyChanged(nameof(CanRefresh));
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
        allItems.Clear();
        FilteredItems.Clear();
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanRefresh));
    }

    public async Task RefreshAsync()
    {
        if (!opened || IsRefreshing) return;
        var ownerEpoch = epoch;
        refreshCts?.Cancel();
        refreshCts?.Dispose();
        var cts = new CancellationTokenSource();
        refreshCts = cts;
        var ct = cts.Token;

        IsRefreshing = true;
        Error = null;
        try
        {
            if (!gateway.SupportsMemoryManagement)
            {
                allItems.Clear();
                FilteredItems.Clear();
                Routes.Clear();
                readyRouteCount = 0;
                unavailableRouteCount = 0;
                HasPartialDirectory = false;
                HasUnavailableRoutes = false;
                IsHubUnsupported = true;
                UpdateRouteNotifications();
                OnPropertyChanged(nameof(HasItems));
                return;
            }

            IsHubUnsupported = false;
            var teamId = await resolveTeam();
            if (!IsCurrent(ownerEpoch)) return;

            if (teamId is null)
            {
                var teams = await gateway.AdminAsync(admin => admin.GetTeamsAsync());
                if (!IsCurrent(ownerEpoch)) return;
                teamId = teams.Teams.FirstOrDefault()?.TeamId;
            }

            if (teamId is not { } activeTeamId)
            {
                SetEmptyRoutesState();
                return;
            }

            var agentsResult = await gateway.AdminAsync(admin => admin.GetTeamAgentsAsync(activeTeamId));
            if (!IsCurrent(ownerEpoch)) return;
            var activeAgents = agentsResult.Agents
                .Where(agent => !agent.Archived)
                .ToDictionary(agent => agent.AgentId);

            var connectorsResult = await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(activeTeamId));
            if (!IsCurrent(ownerEpoch)) return;
            var activeConnectors = connectorsResult.Connectors
                .Where(connector => connector.RevokedAt is null && activeAgents.ContainsKey(connector.AgentId))
                .ToDictionary(connector => connector.ConnectorId);

            var projectsResult = await gateway.QueryAsync((queries, token) => queries.GetProjectsAsync(token), ct);
            if (!IsCurrent(ownerEpoch)) return;
            var activeProjects = projectsResult.Projects
                .Where(project => project.TeamId == activeTeamId && project.ArchivedAt is null && project.TaskArchivedAt is null)
                .ToArray();

            var snapshots = new List<ReceiverMemoryRouteSnapshot>();
            var seenMemberships = new HashSet<(Guid ProjectId, Guid MembershipId)>();

            if (getOpenRoutes is not null)
            {
                foreach (var open in getOpenRoutes())
                {
                    if (open.Member.MembershipId == Guid.Empty) continue;
                    if (!IsKnownTeamAgent(open.Member, activeAgents)) continue;
                    if (seenMemberships.Add((open.ProjectId, open.Member.MembershipId)))
                        snapshots.Add(open);
                }
            }

            foreach (var project in activeProjects)
            {
                try
                {
                    var snap = await gateway.QueryAsync((queries, token) => queries.GetSnapshotAsync(project.ProjectId, token), ct);
                    if (!IsCurrent(ownerEpoch)) return;
                    foreach (var member in snap.Members)
                    {
                        if (member.MembershipId == Guid.Empty || !IsKnownTeamAgent(member, activeAgents)) continue;
                        if (seenMemberships.Add((project.ProjectId, member.MembershipId)))
                            snapshots.Add(new ReceiverMemoryRouteSnapshot(project.ProjectId, project.Name,
                                string.Equals(project.ConversationKind, ConversationKinds.Direct, StringComparison.Ordinal), member));
                    }

                    if (gateway.SupportsConversationBranches && project.ActiveBranchId is { } branchId && branchId != Guid.Empty)
                    {
                        try
                        {
                            var branchMembers = await gateway.QueryAsync((queries, token) => queries.GetBranchMembersAsync(project.ProjectId, branchId, token), ct);
                            if (!IsCurrent(ownerEpoch)) return;
                            foreach (var member in branchMembers.Members)
                            {
                                if (member.MembershipId == Guid.Empty || !IsKnownTeamAgent(member, activeAgents)) continue;
                                if (seenMemberships.Add((project.ProjectId, member.MembershipId)))
                                    snapshots.Add(new ReceiverMemoryRouteSnapshot(project.ProjectId, project.Name,
                                        string.Equals(project.ConversationKind, ConversationKinds.Direct, StringComparison.Ordinal), member));
                            }
                        }
                        catch (Exception exception) when (exception is HarnessHubBusinessException or NotSupportedException)
                        {
                            if (!IsCurrent(ownerEpoch)) return;
                        }
                    }
                }
                catch (Exception exception) when (exception is HarnessHubBusinessException or OperationCanceledException)
                {
                    if (!IsCurrent(ownerEpoch)) return;
                }
            }

            var now = DateTimeOffset.UtcNow;
            var readyTargets = new List<ReceiverMemoryRouteTarget>();
            var routeStatuses = new List<ReceiverMemoryRouteStatusItem>();
            var agentsWithAnyRoute = new HashSet<Guid>();
            var anyPartial = false;
            var anyUnavailable = false;

            foreach (var snap in snapshots)
            {
                var member = snap.Member;
                agentsWithAnyRoute.Add(member.AgentId);
                if (member.SourceAgentId is { } sourceId) agentsWithAnyRoute.Add(sourceId);

                var agentName = !string.IsNullOrWhiteSpace(member.Name)
                    ? member.Name
                    : activeAgents.GetValueOrDefault(member.SourceAgentId ?? member.AgentId)?.Name ?? Loc.T("Ui.0046");

                var (isReady, tone, statusFn, detailFn, target) = EvaluateRoute(snap, agentName, activeConnectors, now);
                if (isReady && target is not null)
                {
                    readyTargets.Add(target);
                    routeStatuses.Add(new ReceiverMemoryRouteStatusItem(
                        $"{target.AgentName} · {target.ProjectName}",
                        target.IsClone ? Loc.T("Memory.Location.CloneSuffix").Trim() : string.Empty,
                        "ready",
                        true,
                        false,
                        statusFn,
                        detailFn));
                }
                else
                {
                    anyUnavailable = true;
                    routeStatuses.Add(new ReceiverMemoryRouteStatusItem(
                        $"{agentName} · {snap.ProjectName}",
                        string.Empty,
                        tone,
                        false,
                        false,
                        statusFn,
                        detailFn));
                }
            }

            foreach (var agent in activeAgents.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (agentsWithAnyRoute.Contains(agent.AgentId)) continue;
                anyUnavailable = true;
                var hasConnector = activeConnectors.Values.Any(c => c.AgentId == agent.AgentId);
                routeStatuses.Add(new ReceiverMemoryRouteStatusItem(
                    agent.Name,
                    string.Empty,
                    "unavailable",
                    false,
                    false,
                    hasConnector ? () => Loc.T("Memory.RouteState.NoRoute") : () => Loc.T("Memory.RouteState.Offline"),
                    static () => null));
            }

            var rawResults = new List<(ReceiverMemoryRouteTarget Target, ReceiverMemoryResult Result)>();

            // Conversation scope: per ready route
            foreach (var target in readyTargets)
            {
                var (ok, result, failStatus) = await TryListAsync(target, "conversation");
                if (!IsCurrent(ownerEpoch)) return;
                if (ok && result is not null)
                {
                    if (result.Partial == true) anyPartial = true;
                    rawResults.Add((target, result));
                }
                else
                {
                    anyUnavailable = true;
                    routeStatuses.Add(new ReceiverMemoryRouteStatusItem(
                        $"{target.AgentName} · {target.ProjectName}",
                        Loc.T("Memory.ScopeLabel.Conversation"),
                        "unavailable",
                        false,
                        false,
                        failStatus,
                        static () => null));
                }
            }

            // Friend scope: once per unique (AgentId, ConnectorId, ReceiverInstanceId) so clones keep an independent friend scope.
            foreach (var group in readyTargets.GroupBy(t => (t.AgentId, t.ConnectorId, t.ReceiverInstanceId)))
            {
                var target = group.First();
                var (ok, result, failStatus) = await TryListAsync(target, "friend");
                if (!IsCurrent(ownerEpoch)) return;
                if (ok && result is not null)
                {
                    if (result.Partial == true) anyPartial = true;
                    rawResults.Add((target, result));
                }
                else
                {
                    anyUnavailable = true;
                    routeStatuses.Add(new ReceiverMemoryRouteStatusItem(
                        target.AgentName,
                        Loc.T("Memory.ScopeLabel.Friend"),
                        "unavailable",
                        false,
                        false,
                        failStatus,
                        static () => null));
                }
            }

            // Global scope: once per unique (ConnectorId, ReceiverInstanceId)
            foreach (var group in readyTargets.GroupBy(t => (t.ConnectorId, t.ReceiverInstanceId)))
            {
                var target = group.First();
                var (ok, result, failStatus) = await TryListAsync(target, "global");
                if (!IsCurrent(ownerEpoch)) return;
                if (ok && result is not null)
                {
                    if (result.Partial == true) anyPartial = true;
                    rawResults.Add((target, result));
                }
                else
                {
                    anyUnavailable = true;
                    routeStatuses.Add(new ReceiverMemoryRouteStatusItem(
                        target.AgentName,
                        Loc.T("Memory.ScopeLabel.Global"),
                        "unavailable",
                        false,
                        false,
                        failStatus,
                        static () => null));
                }
            }

            var builtItems = BuildDirectoryItems(rawResults);
            allItems.Clear();
            allItems.AddRange(builtItems);

            Routes.Clear();
            foreach (var route in routeStatuses) Routes.Add(route);
            readyRouteCount = readyTargets.Count;
            unavailableRouteCount = routeStatuses.Count(r => !r.IsReady);
            HasPartialDirectory = anyPartial;
            HasUnavailableRoutes = anyUnavailable;
            UpdateRouteNotifications();
            ApplyFilter();
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.UnsupportedCapability)
        {
            if (!IsCurrent(ownerEpoch)) return;
            IsHubUnsupported = true;
        }
        catch (NotSupportedException)
        {
            if (!IsCurrent(ownerEpoch)) return;
            IsHubUnsupported = true;
        }
        catch (Exception exception)
        {
            if (!IsCurrent(ownerEpoch)) return;
            Error = UiError.From(exception).Message;
        }
        finally
        {
            if (IsCurrent(ownerEpoch))
                IsRefreshing = false;
            if (ReferenceEquals(refreshCts, cts))
            {
                refreshCts = null;
                cts.Dispose();
            }
        }
    }

    private async Task<(bool Ok, ReceiverMemoryResult? Result, Func<string> FailStatus)> TryListAsync(
        ReceiverMemoryRouteTarget target,
        string scope)
    {
        try
        {
            var token = refreshCts?.Token ?? CancellationToken.None;
            var result = await gateway.ListReceiverMemoryAsync(
                target.ProjectId,
                new ReceiverMemoryQuery
                {
                    MembershipId = target.MembershipId,
                    ConnectorId = target.ConnectorId,
                    ReceiverInstanceId = target.ReceiverInstanceId,
                    Generation = target.Generation,
                    WorkspaceRequestId = target.WorkspaceRequestId,
                    Scope = scope
                },
                token);
            if (string.Equals(result.State, "ready", StringComparison.Ordinal))
                return (true, result, static () => string.Empty);

            var code = result.ErrorCode;
            return (false, null, () => code == "unsupported"
                ? Loc.T("Memory.RouteState.Unsupported")
                : Loc.F("Memory.RouteState.Failed", ReceiverMemoryViewerViewModel.MapErrorCode(code)));
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.UnsupportedCapability)
        {
            return (false, null, static () => Loc.T("Memory.RouteState.Unsupported"));
        }
        catch (NotSupportedException)
        {
            return (false, null, static () => Loc.T("Memory.RouteState.Unsupported"));
        }
        catch (Exception exception)
        {
            var message = UiError.From(exception).Message;
            return (false, null, () => Loc.F("Memory.RouteState.Failed", message));
        }
    }

    internal List<ReceiverMemoryDirectoryItem> BuildDirectoryItems(
        IReadOnlyList<(ReceiverMemoryRouteTarget Target, ReceiverMemoryResult Result)> rawResults)
    {
        // Count distinct reliable physical roots and trusted Receiver identities per global & per friend scope.
        // Identical root_id across two different Connectors/Instances MUST NEVER be merged (local path+scope+owner hashes collide across devices).
        var globalRoots = rawResults
            .Where(pair => pair.Result.Scope == "global" && ValidRootId(pair.Result.RootId))
            .Select(pair => pair.Result.RootId!)
            .ToHashSet(StringComparer.Ordinal);
        var globalReceivers = rawResults
            .Where(pair => pair.Result.Scope == "global" && pair.Result.Entries is { Count: > 0 })
            .Select(pair => (pair.Target.ConnectorId, pair.Target.ReceiverInstanceId))
            .ToHashSet();
        var friendRoots = rawResults
            .Where(pair => pair.Result.Scope == "friend" && ValidRootId(pair.Result.RootId))
            .GroupBy(pair => pair.Target.AgentId)
            .ToDictionary(g => g.Key, g => g.Select(pair => pair.Result.RootId!).ToHashSet(StringComparer.Ordinal));
        var friendReceivers = rawResults
            .Where(pair => pair.Result.Scope == "friend" && pair.Result.Entries is { Count: > 0 })
            .GroupBy(pair => pair.Target.AgentId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(pair => (pair.Target.ConnectorId, pair.Target.ReceiverInstanceId)).ToHashSet());

        var deduped = new Dictionary<string, (ReceiverMemoryRouteTarget Target, ReceiverMemoryResult Result, ReceiverMemoryEntry Entry, bool Merged, bool ValidRoot)>(StringComparer.Ordinal);
        var resultList = new List<ReceiverMemoryDirectoryItem>();

        string? ResolveReceiverDisambiguator(ReceiverMemoryRouteTarget target, string? scope)
        {
            if (scope == "global")
            {
                if (globalReceivers.Count <= 1) return null;
                var multiInstance = globalReceivers.Count(r => r.ConnectorId == target.ConnectorId) > 1;
                return FormatReceiverTag(target, multiInstance);
            }

            if (scope == "friend"
                && friendReceivers.TryGetValue(target.AgentId, out var set)
                && set.Count > 1)
            {
                var multiInstance = set.Count(r => r.ConnectorId == target.ConnectorId) > 1;
                return FormatReceiverTag(target, multiInstance);
            }

            return null;
        }

        foreach (var (target, result) in rawResults)
        {
            var scope = result.Scope;
            if (scope is not ("conversation" or "friend" or "global") || result.Entries is null) continue;
            var rootId = result.RootId;
            var validRoot = ValidRootId(rootId);

            foreach (var entry in result.Entries)
            {
                string? dedupeKey = validRoot
                    ? scope switch
                    {
                        "conversation" => $"conv:{target.ProjectId:N}:{target.MembershipId:N}:{target.ConnectorId:N}:{target.ReceiverInstanceId:N}:{rootId}:{entry.Key}",
                        "friend" => $"friend:{target.AgentId:N}:{target.ConnectorId:N}:{target.ReceiverInstanceId:N}:{rootId}:{entry.Key}",
                        "global" => $"global:{target.ConnectorId:N}:{target.ReceiverInstanceId:N}:{rootId}:{entry.Key}",
                        _ => null
                    }
                    : null;

                if (dedupeKey is null)
                {
                    resultList.Add(CreateItem(
                        target,
                        result,
                        entry,
                        validRoot,
                        showRootSuffix: false,
                        receiverDisambiguator: ResolveReceiverDisambiguator(target, scope),
                        merged: false));
                    continue;
                }

                if (!deduped.TryGetValue(dedupeKey, out var existing))
                {
                    deduped[dedupeKey] = (target, result, entry, false, validRoot);
                }
                else
                {
                    var keepCandidate = entry.Revision > existing.Entry.Revision
                        || (entry.Revision == existing.Entry.Revision && entry.UpdatedAt > existing.Entry.UpdatedAt);
                    deduped[dedupeKey] = keepCandidate
                        ? (target, result, entry, true, validRoot)
                        : (existing.Target, existing.Result, existing.Entry, true, validRoot);
                }
            }
        }

        foreach (var item in deduped.Values)
        {
            var showRootSuffix = item.Result.Scope switch
            {
                "global" => globalRoots.Count > 1,
                "friend" => friendRoots.TryGetValue(item.Target.AgentId, out var set) && set.Count > 1,
                _ => false
            };
            var receiverDisambiguator = ResolveReceiverDisambiguator(item.Target, item.Result.Scope);
            resultList.Add(CreateItem(item.Target, item.Result, item.Entry, item.ValidRoot, showRootSuffix, receiverDisambiguator, item.Merged));
        }

        return resultList
            .OrderByDescending(row => row.UpdatedAt)
            .ThenBy(row => row.Scope, StringComparer.Ordinal)
            .ThenBy(row => row.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string FormatReceiverTag(ReceiverMemoryRouteTarget target, bool includeInstance)
    {
        var connShort = target.ConnectorId.ToString("N")[..8];
        if (!includeInstance) return connShort;
        var instShort = target.ReceiverInstanceId.ToString("N")[..4];
        return $"{connShort}/{instShort}";
    }

    private ReceiverMemoryDirectoryItem CreateItem(
        ReceiverMemoryRouteTarget target,
        ReceiverMemoryResult result,
        ReceiverMemoryEntry entry,
        bool validRoot,
        bool showRootSuffix,
        string? receiverDisambiguator,
        bool merged)
    {
        ReceiverMemoryDirectoryItem? item = null;
        var command = new RelayCommand(
            () =>
            {
                if (item is not null && item.CanView)
                    OpenItemView(item);
            },
            () => item is { CanView: true });
        item = new ReceiverMemoryDirectoryItem(
            entry.Key,
            entry.Revision,
            entry.UpdatedAt,
            entry.CanView,
            result.Scope ?? "conversation",
            result.RootId,
            validRoot,
            target,
            result.Partial == true,
            showRootSuffix,
            receiverDisambiguator,
            merged,
            command);
        return item;
    }

    private void OpenItemView(ReceiverMemoryDirectoryItem item)
    {
        var viewer = new ReceiverMemoryViewerViewModel(gateway, item);
        ViewRequested?.Invoke(viewer);
        _ = viewer.LoadAsync();
    }

    private void ApplyFilter()
    {
        var query = SearchText.Trim();
        var requiredScope = ScopeFilter switch
        {
            ReceiverMemoryScopeFilter.Conversation => "conversation",
            ReceiverMemoryScopeFilter.Friend => "friend",
            ReceiverMemoryScopeFilter.Global => "global",
            _ => null
        };

        FilteredItems.Clear();
        foreach (var item in allItems)
        {
            if (requiredScope is not null && !string.Equals(item.Scope, requiredScope, StringComparison.Ordinal))
                continue;
            if (!string.IsNullOrEmpty(query)
                && !item.Key.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !item.LocationLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !item.ScopeLabel.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            FilteredItems.Add(item);
        }

        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void SetEmptyRoutesState()
    {
        allItems.Clear();
        FilteredItems.Clear();
        Routes.Clear();
        readyRouteCount = 0;
        unavailableRouteCount = 0;
        HasPartialDirectory = false;
        HasUnavailableRoutes = false;
        UpdateRouteNotifications();
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void UpdateRouteNotifications()
    {
        OnPropertyChanged(nameof(HasRoutes));
        OnPropertyChanged(nameof(RouteSummaryText));
        OnPropertyChanged(nameof(RoutesToggleText));
    }

    private static (bool IsReady, string Tone, Func<string> Status, Func<string?> Detail, ReceiverMemoryRouteTarget? Target)
        EvaluateRoute(
            ReceiverMemoryRouteSnapshot snap,
            string agentName,
            IReadOnlyDictionary<Guid, ConnectorView> activeConnectors,
            DateTimeOffset now)
    {
        var member = snap.Member;
        if (member.ParticipationConnectorId is not { } connectorId || !activeConnectors.ContainsKey(connectorId))
            return (false, "unavailable", static () => Loc.T("Memory.RouteState.Offline"), static () => null, null);

        var receiver = member.Receiver;
        if (receiver is null
            || !string.Equals(receiver.Status, ReceiverStatuses.Live, StringComparison.Ordinal)
            || receiver.StoppedAt is not null
            || receiver.ExpiresAt is null
            || receiver.ExpiresAt <= now
            || receiver.ReceiverInstanceId is not { } instanceId
            || instanceId == Guid.Empty)
        {
            return (false, "unavailable", static () => Loc.T("Memory.RouteState.Offline"), static () => null, null);
        }

        if (receiver.Capabilities?.GetValueOrDefault(ReceiverCapabilityKeys.MemoryManagement)?.State != ReceiverCapabilityStates.Supported)
            return (false, "unsupported", static () => Loc.T("Memory.RouteState.Unsupported"), static () => null, null);

        var ws = member.Workspace;
        if (ws is not { State: "ready", Generation: >= 0 }
            || ws.Applied is not { State: "ready" } applied
            || applied.Generation != ws.Generation
            || applied.RequestId != ws.RequestId
            || string.IsNullOrWhiteSpace(applied.ActualPath))
        {
            return (false, "unavailable", static () => Loc.T("Memory.RouteState.WorkspaceNotReady"), static () => null, null);
        }

        var target = new ReceiverMemoryRouteTarget(
            snap.ProjectId,
            snap.ProjectName,
            member.MembershipId,
            member.AgentId,
            agentName,
            member.ScopeBranchId is not null || member.SourceAgentId is not null,
            snap.BranchLabel,
            connectorId,
            instanceId,
            ws.Generation,
            ws.RequestId);
        return (true, "ready", static () => Loc.T("Memory.RouteState.Ready"), static () => null, target);
    }

    private static bool IsKnownTeamAgent(MemberView member, IReadOnlyDictionary<Guid, AgentAdminView> activeAgents) =>
        activeAgents.ContainsKey(member.AgentId)
        || (member.SourceAgentId is { } sourceId && activeAgents.ContainsKey(sourceId));

    private static bool ValidRootId(string? rootId) => !string.IsNullOrEmpty(rootId) && RootIdPattern.IsMatch(rootId);
    private bool IsCurrent(long expectedEpoch) => opened && epoch == expectedEpoch;
}
