using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.KeyVault;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Members;

internal sealed record BrowserSiteMemberChoice(
    Guid MembershipId,
    string DisplayName,
    string? Subtitle = null,
    Guid AgentId = default)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Subtitle) ? DisplayName : $"{DisplayName} · {Subtitle}";
}

internal sealed record BrowserSiteAccountChoice(
    Guid EntryId,
    int EntryVersion,
    string SiteOrigin,
    string DisplayName,
    string? UsernameHint,
    string Status,
    IReadOnlyList<KeyVaultGrantView> Grants)
{
    public string Label => string.IsNullOrWhiteSpace(UsernameHint)
        ? DisplayName
        : $"{DisplayName} ({UsernameHint})";
}

internal sealed record BrowserSiteAccountOption(Guid? EntryId, string Label)
{
    public static BrowserSiteAccountOption None() => new(null, Loc.T("Preview.0302"));
    public bool IsNone => EntryId is null || EntryId == Guid.Empty;
}

internal interface IBrowserSitesSource
{
    object ScopeIdentity { get; }
    long Generation { get; }
    bool IsSupported { get; }
    bool SupportsWebsiteAccounts => false;
    bool SupportsDeviceBindings => false;
    Task<BrowserSiteAuthorizationSetView> GetBrowserSitesAsync(Guid projectId, Guid membershipId, Guid? branchId, CancellationToken cancellationToken);
    Task<CommandResult<BrowserSiteAuthorizationSetView>> SetBrowserSitesAsync(Guid projectId, SetBrowserSitesCommand command, CommandOptions options, CancellationToken cancellationToken);

    Task<IReadOnlyList<BrowserSiteAccountChoice>> GetWebsiteAccountsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<BrowserSiteAccountChoice>>([]);

    Task<IReadOnlyList<Guid>> GetFriendReceiverConnectorIdsAsync(Guid projectId, Guid agentId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Guid>>([]);

    async Task<IReadOnlyList<KeyVaultDeviceChoiceItem>> GetFriendDeviceChoicesAsync(Guid projectId, Guid agentId, CancellationToken cancellationToken)
    {
        var ids = await GetFriendReceiverConnectorIdsAsync(projectId, agentId, cancellationToken);
        return ids.Where(id => id != Guid.Empty)
            .Select(id => new KeyVaultDeviceChoiceItem(id, agentId, id.ToString("N")[..8], id, string.Empty, IsOnline: true))
            .ToArray();
    }

    Task SaveAccountGrantAsync(Guid entryId, SaveKeyVaultGrantCommand command, CommandOptions options, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Key Vault website accounts are unavailable.");

    Task RevokeAccountGrantAsync(Guid entryId, Guid grantId, RevokeKeyVaultGrantCommand command, CommandOptions options, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Key Vault website accounts are unavailable.");
}

internal sealed class GatewayBrowserSitesSource(ServiceGateway gateway) : IBrowserSitesSource
{
    public object ScopeIdentity => gateway;
    public long Generation => gateway.Generation;
    public bool IsSupported => gateway.SupportsBrowserInteractive;
    public bool SupportsWebsiteAccounts => gateway.SupportsKeyVaultWebsiteAccounts;
    public bool SupportsDeviceBindings => gateway.SupportsKeyVaultDeviceBindings;

    public Task<BrowserSiteAuthorizationSetView> GetBrowserSitesAsync(
        Guid projectId,
        Guid membershipId,
        Guid? branchId,
        CancellationToken cancellationToken) =>
        gateway.AdminAsync(admin => admin.GetBrowserSitesAsync(projectId, membershipId, branchId, cancellationToken));

    public Task<CommandResult<BrowserSiteAuthorizationSetView>> SetBrowserSitesAsync(
        Guid projectId,
        SetBrowserSitesCommand command,
        CommandOptions options,
        CancellationToken cancellationToken) =>
        gateway.AdminAsync(admin => admin.SetBrowserSitesAsync(projectId, command, options, cancellationToken));

    public async Task<IReadOnlyList<BrowserSiteAccountChoice>> GetWebsiteAccountsAsync(CancellationToken cancellationToken)
    {
        if (!gateway.SupportsKeyVaultWebsiteAccounts) return [];
        var catalog = await gateway.AdminAsync(admin => admin.GetKeyVaultCatalogAsync(cancellationToken));
        return catalog.Entries
            .Where(entry => entry.Category == KeyVaultEntryCategories.WebsiteAccount
                && !string.IsNullOrWhiteSpace(entry.SiteOrigin))
            .Select(entry => new BrowserSiteAccountChoice(
                entry.EntryId,
                entry.Version,
                WebsiteOriginPolicy.TryNormalizeWebsiteStorageOrigin(entry.SiteOrigin, out var normalized, out _)
                    ? normalized
                    : entry.SiteOrigin!.Trim(),
                string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.SiteOrigin!.Trim() : entry.DisplayName.Trim(),
                entry.UsernameHint,
                entry.Status,
                entry.Grants))
            .ToArray();
    }

    public async Task<IReadOnlyList<Guid>> GetFriendReceiverConnectorIdsAsync(Guid projectId, Guid agentId, CancellationToken cancellationToken)
    {
        var connectors = await GetFriendReceiverConnectorsAsync(projectId, agentId, cancellationToken);
        return connectors
            .Where(connector => connector.RevokedAt is null && connector.ReceiverInstallationId is { } installationId && installationId != Guid.Empty)
            .Select(connector => connector.ConnectorId)
            .Distinct()
            .Take(KeyVaultContract.MaxDevicesPerGrant)
            .ToArray();
    }

    public async Task<IReadOnlyList<KeyVaultDeviceChoiceItem>> GetFriendDeviceChoicesAsync(Guid projectId, Guid agentId, CancellationToken cancellationToken)
    {
        var connectors = await GetFriendReceiverConnectorsAsync(projectId, agentId, cancellationToken);
        return connectors.Select(KeyVaultGatewayMapper.MapDeviceChoice).ToArray();
    }

    private async Task<IReadOnlyList<ConnectorView>> GetFriendReceiverConnectorsAsync(Guid projectId, Guid agentId, CancellationToken cancellationToken)
    {
        if (!gateway.SupportsKeyVaultDeviceBindings || projectId == Guid.Empty || agentId == Guid.Empty)
            return [];

        var projects = await gateway.QueryAsync((queries, ct) => queries.GetProjectsAsync(ct, includeTaskConversations: true), cancellationToken);
        var teamId = projects.Projects.FirstOrDefault(project => project.ProjectId == projectId)?.TeamId;
        if (teamId is null || teamId == Guid.Empty) return [];

        var connectors = await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(teamId.Value, cancellationToken));
        return connectors.Connectors
            .Where(connector => connector.AgentId == agentId && KeyVaultGatewayMapper.IsReceiverDeviceCandidate(connector))
            .ToArray();
    }

    public Task SaveAccountGrantAsync(Guid entryId, SaveKeyVaultGrantCommand command, CommandOptions options, CancellationToken cancellationToken) =>
        gateway.AdminAsync(admin => admin.SaveKeyVaultGrantAsync(entryId, command, options, cancellationToken));

    public Task RevokeAccountGrantAsync(Guid entryId, Guid grantId, RevokeKeyVaultGrantCommand command, CommandOptions options, CancellationToken cancellationToken) =>
        gateway.AdminAsync(admin => admin.RevokeKeyVaultGrantAsync(entryId, grantId, command, options, cancellationToken));
}

internal sealed class BrowserSiteRowViewModel : ObservableObject
{
    public BrowserSiteRowViewModel(
        BrowserSiteMemberChoice member,
        string origin,
        IReadOnlyList<string> preservedResourceOrigins,
        long revision,
        BrowserSiteAccountChoice? boundAccount,
        string? invalidationNotice,
        bool hasDeviceWarning,
        bool isEditable,
        Func<bool> canMutate,
        Action<BrowserSiteRowViewModel> editAction,
        Action<BrowserSiteRowViewModel> removeAction)
    {
        Member = member;
        Origin = origin;
        PreservedResourceOrigins = preservedResourceOrigins;
        Revision = revision;
        BoundAccount = boundAccount;
        InvalidationNotice = invalidationNotice;
        HasDeviceWarning = hasDeviceWarning;
        IsEditable = isEditable;
        EditCommand = new RelayCommand(() => editAction(this), () => IsEditable && canMutate());
        RemoveCommand = new RelayCommand(() => removeAction(this), () => IsEditable && canMutate());
        ObserveLanguage(
            nameof(MemberLabel),
            nameof(AccountSummaryText),
            nameof(InvalidationText),
            nameof(DeviceWarningText),
            nameof(RevisionLabel),
            nameof(EditAutomationName),
            nameof(RemoveAutomationName));
    }

    public BrowserSiteMemberChoice Member { get; }
    public Guid MembershipId => Member.MembershipId;
    public Guid AgentId => Member.AgentId;
    public string MemberLabel => Member.DisplayLabel;
    public string Origin { get; }
    public IReadOnlyList<string> PreservedResourceOrigins { get; }
    public long Revision { get; }
    public BrowserSiteAccountChoice? BoundAccount { get; }
    public string? InvalidationNotice { get; }
    public bool HasDeviceWarning { get; }
    public bool IsEditable { get; }

    public bool HasBoundAccount => BoundAccount is not null;
    public bool HasInvalidationNotice => !string.IsNullOrWhiteSpace(InvalidationNotice);

    public string AccountSummaryText => BoundAccount is { } account
        ? Loc.F("Preview.0316", account.Label)
        : Loc.T("Preview.0317");

    public string InvalidationText => string.IsNullOrWhiteSpace(InvalidationNotice)
        ? string.Empty
        : Loc.F("Preview.0315", InvalidationNotice);

    public string DeviceWarningText => HasDeviceWarning ? Loc.T("Preview.0324") : string.Empty;
    public string RevisionLabel => Loc.F("Preview.0290", Revision);
    public string EditAutomationName => $"{Loc.T("Preview.0314")} {Origin} ({Member.DisplayName})";
    public string RemoveAutomationName => $"{Loc.T("Preview.0271")} {Origin} ({Member.DisplayName})";

    public ICommand EditCommand { get; }
    public ICommand RemoveCommand { get; }
}

internal sealed class BrowserSiteEditorViewModel : ObservableObject
{
    private readonly BrowserSitesViewModel parent;
    private readonly BrowserSiteRowViewModel? editingRow;
    private BrowserSiteMemberChoice? selectedMember;
    private string origin;
    private BrowserSiteAccountOption selectedAccount;
    private IReadOnlyList<BrowserSiteAccountOption> availableAccounts = [BrowserSiteAccountOption.None()];
    private KeyVaultGrantView? loadedGrant;
    private HashSet<Guid> initialSelectedDeviceIds = [];
    private bool confirmBroadScopeDeviceChange;
    private string? error;
    private bool isSaving;

    internal BrowserSiteEditorViewModel(
        BrowserSitesViewModel parent,
        IReadOnlyList<BrowserSiteMemberChoice> memberChoices,
        BrowserSiteMemberChoice? initialMember,
        BrowserSiteRowViewModel? editingRow)
    {
        this.parent = parent;
        this.editingRow = editingRow;
        MemberChoices = memberChoices;
        selectedMember = editingRow?.Member ?? initialMember ?? memberChoices.FirstOrDefault();
        origin = editingRow?.Origin ?? string.Empty;
        selectedAccount = BrowserSiteAccountOption.None();

        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => !IsSaving);
        CancelCommand = new RelayCommand(() => RequestCancel());

        ObserveLanguage(
            nameof(DialogTitle),
            nameof(AccountSectionHint),
            nameof(EmptyMatchingAccountsText),
            nameof(DeviceSelectionSummary),
            nameof(ExistingGrantScopeNotice));

        RefreshAvailableAccounts(editingRow?.BoundAccount?.EntryId);
    }

    public event Action? CloseRequested;

    public bool IsEditing => editingRow is not null;
    public BrowserSiteRowViewModel? EditingRow => editingRow;
    public IReadOnlyList<BrowserSiteMemberChoice> MemberChoices { get; }
    public bool SupportsWebsiteAccounts => parent.SupportsWebsiteAccounts;
    public bool SupportsDeviceBindings => parent.SupportsDeviceBindings;
    public ObservableCollection<KeyVaultDeviceSelectionRow> DeviceRows { get; } = [];

    public string DialogTitle => IsEditing ? Loc.T("Preview.0300") : Loc.T("Preview.0299");
    public string AccountSectionHint => Loc.T("Preview.0303");
    public string EmptyMatchingAccountsText => Loc.T("Preview.0304");

    public BrowserSiteMemberChoice? SelectedMember
    {
        get => selectedMember;
        set
        {
            if (!SetProperty(ref selectedMember, value)) return;
            Error = null;
            RefreshDeviceRows();
        }
    }

    public string Origin
    {
        get => origin;
        set
        {
            if (!SetProperty(ref origin, value)) return;
            Error = null;
            RefreshAvailableAccounts(selectedAccount.EntryId);
        }
    }

    public IReadOnlyList<BrowserSiteAccountOption> AvailableAccounts
    {
        get => availableAccounts;
        private set
        {
            if (!SetProperty(ref availableAccounts, value)) return;
            OnPropertyChanged(nameof(HasMatchingAccounts));
            OnPropertyChanged(nameof(ShowNoMatchingAccountsHint));
        }
    }

    public bool HasMatchingAccounts => SupportsWebsiteAccounts && AvailableAccounts.Count > 1;
    public bool ShowNoMatchingAccountsHint => SupportsWebsiteAccounts && AvailableAccounts.Count <= 1 && WebsiteOriginPolicy.TryNormalizeAuthorizedBrowserOrigin(origin, out _);

    public BrowserSiteAccountOption SelectedAccount
    {
        get => selectedAccount;
        set
        {
            var coerced = value ?? BrowserSiteAccountOption.None();
            if (!SetProperty(ref selectedAccount, coerced)) return;
            Error = null;
            RefreshDeviceRows();
        }
    }

    public bool ShowDeviceBindingsSection =>
        SupportsWebsiteAccounts
        && SupportsDeviceBindings
        && !SelectedAccount.IsNone
        && SelectedMember is { AgentId: var agentId } && agentId != Guid.Empty
        && WebsiteOriginPolicy.TryNormalizeAuthorizedBrowserOrigin(Origin, out _);

    public int SelectedDevicesCount => DeviceRows.Count(row => row.IsSelectable && row.IsSelected);
    public string DeviceSelectionSummary => Loc.F("KeyVault.GrantEditor.DevicesCount", SelectedDevicesCount, KeyVaultContract.MaxDevicesPerGrant);
    public bool HasDeviceRows => ShowDeviceBindingsSection && DeviceRows.Count > 0;
    public bool ShowsNoDevicesForFriend => ShowDeviceBindingsSection && DeviceRows.Count == 0;
    public bool ShowsPendingDeviceBindingHint => ShowDeviceBindingsSection
        && DeviceRows.Any(row => row.IsSelectable)
        && loadedGrant is { DeviceBindings.Count: 0 }
        && SelectedDevicesCount == 0;
    public bool ShowsUnselectedDeviceHint => ShowDeviceBindingsSection
        && DeviceRows.Any(row => row.IsSelectable)
        && SelectedDevicesCount == 0
        && !ShowsPendingDeviceBindingHint;

    public bool HasExistingMatchedGrant => ShowDeviceBindingsSection && loadedGrant is not null;
    public bool IsBroadScopeGrant => HasExistingMatchedGrant && loadedGrant is { } grant && parent.IsGrantBroaderThanCurrentBranch(grant);
    public bool ShowCurrentBranchScopeHint => HasExistingMatchedGrant && !IsBroadScopeGrant;
    public bool HasBroadScopeDeviceBindingChange => IsBroadScopeGrant && loadedGrant is { } grant && HasDeviceBindingChangeFor(grant);

    public string ExistingGrantScopeNotice
    {
        get
        {
            if (loadedGrant is not { } grant) return string.Empty;
            if (string.Equals(grant.ScopeKind, KeyVaultScopeKinds.AnyAuthorizedSession, StringComparison.Ordinal))
                return Loc.T("Preview.0327");
            if (string.Equals(grant.ScopeKind, KeyVaultScopeKinds.Project, StringComparison.Ordinal) && parent.BranchId is not null)
                return Loc.T("Preview.0326");
            return Loc.T("Preview.0325");
        }
    }

    public bool ConfirmBroadScopeDeviceChange
    {
        get => confirmBroadScopeDeviceChange;
        set
        {
            if (!SetProperty(ref confirmBroadScopeDeviceChange, value)) return;
            Error = null;
        }
    }

    internal IReadOnlyList<Guid> SelectedDeviceIds => KeyVaultDeviceSelectionHelper.GetSelectedConnectorIds(DeviceRows);

    internal bool HasDeviceBindingChangeFor(KeyVaultGrantView grant) =>
        ReferenceEquals(loadedGrant, grant) && !initialSelectedDeviceIds.SetEquals(SelectedDeviceIds);

    public string? Error
    {
        get => error;
        internal set
        {
            if (!SetProperty(ref error, value)) return;
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    public bool IsSaving
    {
        get => isSaving;
        private set
        {
            if (!SetProperty(ref isSaving, value)) return;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public ICommand SaveCommand { get; }
    public ICommand CancelCommand { get; }

    public void RequestCancel()
    {
        if (IsSaving)
        {
            Error = Loc.T("Preview.0321");
            return;
        }

        CloseRequested?.Invoke();
    }

    public Task<bool> SaveAsync() => parent.SaveEditorAsync(this, CloseRequested);

    internal void SetSaving(bool saving) => IsSaving = saving;

    private void RefreshAvailableAccounts(Guid? preferredEntryId)
    {
        var list = new List<BrowserSiteAccountOption> { BrowserSiteAccountOption.None() };
        if (SupportsWebsiteAccounts && WebsiteOriginPolicy.TryNormalizeAuthorizedBrowserOrigin(origin, out var normalizedOrigin))
        {
            foreach (var account in parent.GetMatchingActiveAccounts(normalizedOrigin))
                list.Add(new BrowserSiteAccountOption(account.EntryId, account.Label));
        }

        AvailableAccounts = list;
        var matched = preferredEntryId is { } id
            ? list.FirstOrDefault(option => option.EntryId == id)
            : null;
        selectedAccount = matched ?? list[0];
        OnPropertyChanged(nameof(SelectedAccount));
        OnPropertyChanged(nameof(ShowNoMatchingAccountsHint));
        RefreshDeviceRows();
    }

    private void RefreshDeviceRows()
    {
        DeviceRows.Clear();
        loadedGrant = null;
        initialSelectedDeviceIds = [];
        confirmBroadScopeDeviceChange = false;

        if (ShowDeviceBindingsSection
            && SelectedAccount.EntryId is { } entryId
            && SelectedMember is { AgentId: var agentId }
            && WebsiteOriginPolicy.TryNormalizeAuthorizedBrowserOrigin(Origin, out var normalizedOrigin))
        {
            var allDevices = parent.GetFriendDeviceChoices(agentId);
            var activeGrant = parent.FindActiveMatchingGrant(entryId, agentId, normalizedOrigin);
            HashSet<Guid> selectedIds;
            IReadOnlyList<KeyVaultGrantDeviceItem> existingBindings;

            if (activeGrant is not null)
            {
                loadedGrant = activeGrant;
                selectedIds = activeGrant.DeviceBindings
                    .Select(device => device.ConnectorId)
                    .Where(id => id != Guid.Empty)
                    .ToHashSet();
                existingBindings = activeGrant.DeviceBindings
                    .Select(device => new KeyVaultGrantDeviceItem(device.ConnectorId, device.InstallationId, device.DisplayName))
                    .ToArray();
            }
            else
            {
                selectedIds = allDevices
                    .Where(device => device.AgentId == agentId && device.CanBind)
                    .Take(KeyVaultContract.MaxDevicesPerGrant)
                    .Select(device => device.ConnectorId)
                    .ToHashSet();
                existingBindings = [];
            }

            KeyVaultDeviceSelectionHelper.PopulateRows(
                DeviceRows,
                agentId,
                allDevices,
                selectedIds,
                existingBindings,
                includeMissingBindings: activeGrant is not null,
                NotifyDeviceSelectionChanged);

            initialSelectedDeviceIds = DeviceRows
                .Where(row => row.IsSelectable && row.IsSelected)
                .Select(row => row.ConnectorId)
                .ToHashSet();
        }

        NotifyDeviceSelectionChanged();
    }

    private void NotifyDeviceSelectionChanged()
    {
        if (!HasBroadScopeDeviceBindingChange)
            confirmBroadScopeDeviceChange = false;

        OnPropertyChanged(nameof(ShowDeviceBindingsSection));
        OnPropertyChanged(nameof(SelectedDevicesCount));
        OnPropertyChanged(nameof(DeviceSelectionSummary));
        OnPropertyChanged(nameof(HasDeviceRows));
        OnPropertyChanged(nameof(ShowsNoDevicesForFriend));
        OnPropertyChanged(nameof(ShowsPendingDeviceBindingHint));
        OnPropertyChanged(nameof(ShowsUnselectedDeviceHint));
        OnPropertyChanged(nameof(HasExistingMatchedGrant));
        OnPropertyChanged(nameof(IsBroadScopeGrant));
        OnPropertyChanged(nameof(ShowCurrentBranchScopeHint));
        OnPropertyChanged(nameof(HasBroadScopeDeviceBindingChange));
        OnPropertyChanged(nameof(ExistingGrantScopeNotice));
        OnPropertyChanged(nameof(ConfirmBroadScopeDeviceChange));
        CommandManager.InvalidateRequerySuggested();
    }
}

internal sealed class BrowserSitesViewModel : ObservableObject, IDisposable
{
    private sealed class MemberSiteState(BrowserSiteMemberChoice member)
    {
        public BrowserSiteMemberChoice Member { get; } = member;
        public bool Loaded { get; set; }
        public long Revision { get; set; }
        public List<BrowserSiteAuthorization> Sites { get; set; } = [];
        public string? LoadError { get; set; }
    }

    private readonly IBrowserSitesSource source;
    private readonly string conversationName;
    private readonly Func<bool>? isContextValid;
    private readonly BrowserSiteAccountPreferencesStore? preferencesStore;
    private readonly Guid? initialPreferredMembershipId;
    private readonly Dictionary<Guid, MemberSiteState> memberStates = new();
    private readonly Dictionary<Guid, IReadOnlyList<KeyVaultDeviceChoiceItem>> friendDeviceChoices = new();
    private IReadOnlyList<BrowserSiteAccountChoice> websiteAccounts = [];

    private CancellationTokenSource? loadCancellation;
    private long loadSequence;
    private bool isLoading;
    private bool isSaving;
    private bool disposed;
    private string? error;
    private string? partialLoadError;
    private string? feedback;
    private string? accountLoadWarning;
    private BrowserSiteEditorViewModel? siteEditor;

    internal BrowserSitesViewModel(
        IBrowserSitesSource source,
        Guid projectId,
        Guid? branchId,
        string conversationName,
        IReadOnlyList<BrowserSiteMemberChoice> memberChoices,
        Guid? preferredMembershipId = null,
        Func<bool>? isContextValid = null,
        BrowserSiteAccountPreferencesStore? preferencesStore = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        this.source = source;
        ProjectId = projectId;
        BranchId = branchId;
        this.conversationName = conversationName;
        this.isContextValid = isContextValid;
        this.preferencesStore = preferencesStore ?? BrowserSiteAccountPreferencesStore.Shared;
        ScopeIdentity = source.ScopeIdentity;
        Generation = source.Generation;

        var unique = new List<BrowserSiteMemberChoice>();
        var seen = new HashSet<Guid>();
        foreach (var member in memberChoices)
        {
            if (member.MembershipId == Guid.Empty || !seen.Add(member.MembershipId)) continue;
            unique.Add(member);
            memberStates[member.MembershipId] = new MemberSiteState(member);
        }

        MemberChoices = unique;
        initialPreferredMembershipId = preferredMembershipId is { } id && seen.Contains(id)
            ? id
            : unique.FirstOrDefault()?.MembershipId;

        Rows = [];
        ReloadCommand = new RelayCommand(() => _ = LoadAsync(), () => CanReload);
        AddSiteCommand = new RelayCommand(OpenAddSiteEditor, () => CanAddSite);

        ObserveLanguage(
            nameof(WindowTitle),
            nameof(LeadText),
            nameof(SiteCountText));
    }

    public event Action<BrowserSiteEditorViewModel>? EditorRequested;

    public object ScopeIdentity { get; }
    public Guid ProjectId { get; }
    public Guid? BranchId { get; }
    public long Generation { get; }

    public IReadOnlyList<BrowserSiteMemberChoice> MemberChoices { get; }
    public ObservableCollection<BrowserSiteRowViewModel> Rows { get; }

    public bool IsSupported => source.IsSupported;
    public bool SupportsWebsiteAccounts => source.SupportsWebsiteAccounts;
    public bool SupportsDeviceBindings => source.SupportsDeviceBindings;
    public bool HasMembers => MemberChoices.Count > 0;
    public bool HasRows => Rows.Count > 0;
    public bool ShowEmptyState => IsSupported && HasMembers && !IsLoading && !HasRows && !HasFatalError;
    public bool IsBusy => IsLoading || IsSaving;
    public bool HasFatalError => !string.IsNullOrWhiteSpace(Error) && !HasRows;
    public bool HasError => !string.IsNullOrWhiteSpace(Error);
    public bool HasPartialLoadError => !string.IsNullOrWhiteSpace(PartialLoadError);
    public bool HasFeedback => !string.IsNullOrWhiteSpace(Feedback);

    public string WindowTitle => string.IsNullOrWhiteSpace(conversationName)
        ? Loc.T("Preview.0264")
        : $"{Loc.T("Preview.0264")} · {conversationName}";

    public string LeadText => Loc.F("Preview.0268", BrowserSiteLimits.MaxResourceOriginsPerSite, BrowserSiteLimits.MaxSites);

    public string SiteCountText
    {
        get
        {
            var friendCount = Rows.Select(row => row.MembershipId).Distinct().Count();
            return Loc.F("Preview.0305", Rows.Count, friendCount);
        }
    }

    public bool IsLoading
    {
        get => isLoading;
        private set
        {
            if (!SetProperty(ref isLoading, value)) return;
            OnBusyChanged();
        }
    }

    public bool IsSaving
    {
        get => isSaving;
        private set
        {
            if (!SetProperty(ref isSaving, value)) return;
            OnBusyChanged();
        }
    }

    public string? Error
    {
        get => error;
        private set
        {
            if (!SetProperty(ref error, value)) return;
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(HasFatalError));
            OnPropertyChanged(nameof(ShowEmptyState));
        }
    }

    public string? PartialLoadError
    {
        get => partialLoadError;
        private set
        {
            if (!SetProperty(ref partialLoadError, value)) return;
            OnPropertyChanged(nameof(HasPartialLoadError));
        }
    }

    public string? Feedback
    {
        get => feedback;
        private set
        {
            if (!SetProperty(ref feedback, value)) return;
            OnPropertyChanged(nameof(HasFeedback));
        }
    }

    public BrowserSiteEditorViewModel? SiteEditor
    {
        get => siteEditor;
        private set
        {
            if (!SetProperty(ref siteEditor, value)) return;
            OnPropertyChanged(nameof(IsEditorOpen));
        }
    }

    public bool IsEditorOpen => SiteEditor is not null;

    public bool CanReload => !disposed && IsSupported && HasMembers && !IsSaving;
    public bool CanAddSite => !disposed && IsSupported && HasMembers && !IsSaving && memberStates.Values.Any(state => state.Loaded);

    public ICommand ReloadCommand { get; }
    public ICommand AddSiteCommand { get; }

    public void OpenAddSiteEditor()
    {
        if (IsEditorOpen || !CanAddSite || !EnsureCurrentContext()) return;
        Error = null;
        Feedback = null;
        var loadedMembers = MemberChoices.Where(member => memberStates.TryGetValue(member.MembershipId, out var state) && state.Loaded).ToArray();
        if (loadedMembers.Length == 0)
        {
            Error = Loc.T("Preview.0313");
            return;
        }

        var defaultMember = loadedMembers.FirstOrDefault(member => member.MembershipId == initialPreferredMembershipId)
            ?? loadedMembers[0];
        OpenEditor(new BrowserSiteEditorViewModel(this, loadedMembers, defaultMember, null));
    }

    public void OpenEditSiteEditor(BrowserSiteRowViewModel? row)
    {
        if (IsEditorOpen || row is null || IsSaving || !EnsureCurrentContext()) return;
        Error = null;
        Feedback = null;
        if (!memberStates.TryGetValue(row.MembershipId, out var currentState) || !currentState.Loaded)
        {
            Error = Loc.T("Preview.0313");
            return;
        }

        var loadedMembers = MemberChoices.Where(member => memberStates.TryGetValue(member.MembershipId, out var state) && state.Loaded).ToArray();
        if (loadedMembers.Length == 0) return;
        OpenEditor(new BrowserSiteEditorViewModel(this, loadedMembers, row.Member, row));
    }

    private void OpenEditor(BrowserSiteEditorViewModel editor)
    {
        editor.CloseRequested += () =>
        {
            if (ReferenceEquals(SiteEditor, editor))
                SiteEditor = null;
        };
        SiteEditor = editor;
        EditorRequested?.Invoke(editor);
    }

    public async Task LoadAsync()
    {
        if (disposed || !IsSupported || !HasMembers || IsSaving) return;
        if (!EnsureCurrentContext()) return;

        var sequence = ++loadSequence;
        loadCancellation?.Cancel();
        loadCancellation?.Dispose();
        var cts = new CancellationTokenSource();
        loadCancellation = cts;

        IsLoading = true;
        Error = null;
        PartialLoadError = null;
        accountLoadWarning = null;

        try
        {
            var siteTasks = MemberChoices
                .Select(member => FetchMemberSitesAsync(member, cts.Token))
                .ToArray();
            var accountsTask = FetchWebsiteAccountsSafeAsync(cts.Token);
            var deviceTasks = SupportsWebsiteAccounts && SupportsDeviceBindings
                ? MemberChoices
                    .Select(member => member.AgentId)
                    .Where(agentId => agentId != Guid.Empty)
                    .Distinct()
                    .Select(agentId => FetchFriendDevicesSafeAsync(agentId, cts.Token))
                    .ToArray()
                : [];

            await Task.WhenAll(siteTasks);
            await accountsTask;
            if (deviceTasks.Length > 0) await Task.WhenAll(deviceTasks);

            if (cts.IsCancellationRequested || disposed || sequence != loadSequence || !IsSameConnection())
                return;

            foreach (var deviceTask in deviceTasks)
            {
                var (agentId, choices) = await deviceTask;
                friendDeviceChoices[agentId] = choices;
            }

            var failedNames = new List<string>();
            foreach (var task in siteTasks)
            {
                var outcome = await task;
                var state = memberStates[outcome.Member.MembershipId];
                if (outcome.View is not null)
                {
                    state.Loaded = true;
                    state.Revision = outcome.View.Revision;
                    state.Sites = outcome.View.Sites.ToList();
                    state.LoadError = null;
                }
                else
                {
                    state.Loaded = false;
                    state.Sites = [];
                    state.LoadError = outcome.ErrorMessage;
                    failedNames.Add(outcome.Member.DisplayName);
                }
            }

            if (failedNames.Count == MemberChoices.Count)
            {
                var firstError = memberStates.Values.Select(state => state.LoadError).FirstOrDefault(msg => !string.IsNullOrWhiteSpace(msg));
                Error = firstError ?? Loc.T("Conn.0022");
            }
            else if (failedNames.Count > 0)
            {
                PartialLoadError = Loc.F("Preview.0309", string.Join(", ", failedNames));
            }

            if (!string.IsNullOrWhiteSpace(accountLoadWarning) && string.IsNullOrWhiteSpace(PartialLoadError))
                PartialLoadError = accountLoadWarning;

            await RebuildRowsAsync();
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer load or window close.
        }
        finally
        {
            if (sequence == loadSequence)
                IsLoading = false;
        }
    }

    private async Task<(BrowserSiteMemberChoice Member, BrowserSiteAuthorizationSetView? View, string? ErrorMessage)> FetchMemberSitesAsync(
        BrowserSiteMemberChoice member,
        CancellationToken cancellationToken)
    {
        try
        {
            var view = await source.GetBrowserSitesAsync(ProjectId, member.MembershipId, BranchId, cancellationToken);
            return (member, view, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return (member, null, UiError.From(exception).Message);
        }
    }

    private async Task FetchWebsiteAccountsSafeAsync(CancellationToken cancellationToken)
    {
        if (!SupportsWebsiteAccounts)
        {
            websiteAccounts = [];
            return;
        }

        try
        {
            websiteAccounts = await source.GetWebsiteAccountsAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            websiteAccounts = [];
            accountLoadWarning = UiError.From(exception).Message;
        }
    }

    private async Task<(Guid AgentId, IReadOnlyList<KeyVaultDeviceChoiceItem> Devices)> FetchFriendDevicesSafeAsync(
        Guid agentId,
        CancellationToken cancellationToken)
    {
        try
        {
            var devices = await source.GetFriendDeviceChoicesAsync(ProjectId, agentId, cancellationToken);
            return (agentId, devices);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (agentId, []);
        }
    }

    internal IReadOnlyList<KeyVaultDeviceChoiceItem> GetFriendDeviceChoices(Guid agentId) =>
        agentId != Guid.Empty && friendDeviceChoices.TryGetValue(agentId, out var devices)
            ? devices
            : [];

    internal KeyVaultGrantView? FindActiveMatchingGrant(Guid entryId, Guid agentId, string normalizedOrigin)
    {
        var account = websiteAccounts.FirstOrDefault(item => item.EntryId == entryId);
        if (account is null || agentId == Guid.Empty) return null;

        return FindActiveBranchGrants(account, agentId, normalizedOrigin).FirstOrDefault()
            ?? FindActiveAnyMatchingGrants(account, agentId, normalizedOrigin).FirstOrDefault();
    }

    internal bool IsGrantBroaderThanCurrentBranch(KeyVaultGrantView grant) => grant.ScopeKind switch
    {
        KeyVaultScopeKinds.AnyAuthorizedSession => true,
        KeyVaultScopeKinds.Project => BranchId is not null,
        _ => false
    };

    internal IReadOnlyList<BrowserSiteAccountChoice> GetMatchingActiveAccounts(string normalizedOrigin)
    {
        if (!SupportsWebsiteAccounts || !WebsiteOriginPolicy.IsHttpsOrigin(normalizedOrigin))
            return [];

        return websiteAccounts
            .Where(account => string.Equals(account.Status, KeyVaultEntryStatuses.Active, StringComparison.Ordinal)
                && WebsiteOriginPolicy.IsHttpsOrigin(account.SiteOrigin)
                && string.Equals(account.SiteOrigin, normalizedOrigin, StringComparison.OrdinalIgnoreCase))
            .OrderBy(account => account.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(account => account.UsernameHint ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(account => account.EntryId)
            .ToArray();
    }

    internal async Task<bool> SaveEditorAsync(BrowserSiteEditorViewModel editor, Action? closeEditor)
    {
        if (disposed || IsSaving || editor.IsSaving || !EnsureCurrentContext()) return false;
        editor.Error = null;
        Error = null;
        Feedback = null;

        if (editor.SelectedMember is not { } targetMember || targetMember.MembershipId == Guid.Empty)
        {
            editor.Error = Loc.T("Preview.0311");
            return false;
        }

        if (!memberStates.TryGetValue(targetMember.MembershipId, out var targetState) || !targetState.Loaded)
        {
            editor.Error = Loc.T("Preview.0313");
            return false;
        }

        var rawOrigin = editor.Origin?.Trim() ?? string.Empty;
        if (rawOrigin.Length > BrowserSiteLimits.MaxOriginLength)
        {
            editor.Error = Loc.F("Preview.0286", rawOrigin, BrowserSiteLimits.MaxOriginLength);
            return false;
        }

        if (!WebsiteOriginPolicy.TryNormalizeAuthorizedBrowserOrigin(rawOrigin, out var normalizedOrigin))
        {
            editor.Error = Loc.T("Preview.0312");
            return false;
        }

        var editingRow = editor.EditingRow;
        var sameMemberEdit = editingRow is not null && editingRow.MembershipId == targetMember.MembershipId;
        var nextTargetSites = BuildUpdatedSiteList(
            targetState.Sites,
            sameMemberEdit ? editingRow!.Origin : null,
            normalizedOrigin);

        if (HasDuplicateOrigin(nextTargetSites, normalizedOrigin, out _))
        {
            editor.Error = Loc.T("Preview.0323");
            return false;
        }

        if (nextTargetSites.Count > BrowserSiteLimits.MaxSites)
        {
            editor.Error = Loc.F("Preview.0320", BrowserSiteLimits.MaxSites);
            return false;
        }

        BrowserSiteAccountChoice? chosenAccount = null;
        if (SupportsWebsiteAccounts && !editor.SelectedAccount.IsNone)
        {
            chosenAccount = websiteAccounts.FirstOrDefault(account => account.EntryId == editor.SelectedAccount.EntryId);
            if (chosenAccount is null
                || !string.Equals(chosenAccount.Status, KeyVaultEntryStatuses.Active, StringComparison.Ordinal)
                || !WebsiteOriginPolicy.IsHttpsOrigin(chosenAccount.SiteOrigin)
                || !string.Equals(chosenAccount.SiteOrigin, normalizedOrigin, StringComparison.OrdinalIgnoreCase))
            {
                editor.Error = Loc.T("Preview.0322");
                return false;
            }

            if (SupportsDeviceBindings && editor.SelectedDeviceIds.Count > KeyVaultContract.MaxDevicesPerGrant)
            {
                editor.Error = Loc.F("KeyVault.GrantEditor.DevicesTooMany", KeyVaultContract.MaxDevicesPerGrant);
                return false;
            }

            if (SupportsDeviceBindings && editor.HasBroadScopeDeviceBindingChange && !editor.ConfirmBroadScopeDeviceChange)
            {
                editor.Error = Loc.T("Preview.0329");
                return false;
            }
        }

        editor.SetSaving(true);
        IsSaving = true;
        try
        {
            var idempotencyPrefix = $"browser-site-save-{targetMember.MembershipId:N}-{Guid.NewGuid():N}";
            var savedTarget = await source.SetBrowserSitesAsync(
                ProjectId,
                new SetBrowserSitesCommand
                {
                    MembershipId = targetMember.MembershipId,
                    BranchId = BranchId,
                    ExpectedRevision = targetState.Revision,
                    Sites = nextTargetSites
                },
                new CommandOptions { IdempotencyKey = idempotencyPrefix },
                CancellationToken.None);

            if (!IsSameConnection())
            {
                editor.Error = Loc.T("Preview.0282");
                return false;
            }

            targetState.Revision = savedTarget.Data.Revision;
            targetState.Sites = savedTarget.Data.Sites.ToList();

            if (editingRow is not null && !sameMemberEdit)
            {
                if (memberStates.TryGetValue(editingRow.MembershipId, out var oldState) && oldState.Loaded)
                {
                    var remainingOldSites = oldState.Sites
                        .Where(site => !string.Equals(site.Origin, editingRow.Origin, StringComparison.OrdinalIgnoreCase))
                        .Select(site => new BrowserSiteAuthorization
                        {
                            Origin = site.Origin,
                            ResourceOrigins = site.ResourceOrigins ?? []
                        })
                        .ToArray();
                    try
                    {
                        var savedOld = await source.SetBrowserSitesAsync(
                            ProjectId,
                            new SetBrowserSitesCommand
                            {
                                MembershipId = editingRow.MembershipId,
                                BranchId = BranchId,
                                ExpectedRevision = oldState.Revision,
                                Sites = remainingOldSites
                            },
                            new CommandOptions { IdempotencyKey = $"browser-site-move-{editingRow.MembershipId:N}-{Guid.NewGuid():N}" },
                            CancellationToken.None);
                        oldState.Revision = savedOld.Data.Revision;
                        oldState.Sites = savedOld.Data.Sites.ToList();
                    }
                    catch (Exception moveException)
                    {
                        Error = Loc.T("Preview.0319") + " " + FormatSetError(moveException);
                    }
                }
            }

            if (editingRow is not null && (!sameMemberEdit || !string.Equals(editingRow.Origin, normalizedOrigin, StringComparison.OrdinalIgnoreCase)))
            {
                await ClearPreferenceSafeAsync(editingRow.MembershipId, editingRow.Origin);
            }

            string? grantWarning = await SyncAccountGrantAfterSaveAsync(
                targetMember,
                normalizedOrigin,
                editingRow,
                chosenAccount,
                editor);

            if (preferencesStore is not null)
            {
                await preferencesStore.SetPreferredEntryIdAsync(
                    ProjectId,
                    BranchId,
                    targetMember.MembershipId,
                    normalizedOrigin,
                    chosenAccount?.EntryId);
            }

            await RefreshAccountsAfterMutationAsync();
            await RebuildRowsAsync();

            Feedback = grantWarning ?? Loc.T("Preview.0280");
            editor.SetSaving(false);
            IsSaving = false;
            closeEditor?.Invoke();
            return true;
        }
        catch (Exception exception)
        {
            editor.Error = FormatSetError(exception);
            return false;
        }
        finally
        {
            editor.SetSaving(false);
            IsSaving = false;
        }
    }

    public async Task<bool> RemoveSiteAsync(BrowserSiteRowViewModel? row)
    {
        if (row is null || disposed || IsSaving || !EnsureCurrentContext()) return false;
        if (!memberStates.TryGetValue(row.MembershipId, out var state) || !state.Loaded)
        {
            Error = Loc.T("Preview.0313");
            return false;
        }

        Error = null;
        Feedback = null;
        IsSaving = true;
        try
        {
            var remainingSites = state.Sites
                .Where(site => !string.Equals(site.Origin, row.Origin, StringComparison.OrdinalIgnoreCase))
                .Select(site => new BrowserSiteAuthorization
                {
                    Origin = site.Origin,
                    ResourceOrigins = site.ResourceOrigins ?? []
                })
                .ToArray();

            var result = await source.SetBrowserSitesAsync(
                ProjectId,
                new SetBrowserSitesCommand
                {
                    MembershipId = row.MembershipId,
                    BranchId = BranchId,
                    ExpectedRevision = state.Revision,
                    Sites = remainingSites
                },
                new CommandOptions { IdempotencyKey = $"browser-site-remove-{row.MembershipId:N}-{Guid.NewGuid():N}" },
                CancellationToken.None);

            if (!IsSameConnection())
            {
                Error = Loc.T("Preview.0282");
                return false;
            }

            state.Revision = result.Data.Revision;
            state.Sites = result.Data.Sites.ToList();
            await ClearPreferenceSafeAsync(row.MembershipId, row.Origin);
            await RebuildRowsAsync();

            Feedback = state.Sites.Count == 0 ? Loc.T("Preview.0296") : Loc.T("Preview.0280");
            return true;
        }
        catch (Exception exception)
        {
            Error = FormatSetError(exception);
            return false;
        }
        finally
        {
            IsSaving = false;
        }
    }

    private async Task<string?> SyncAccountGrantAfterSaveAsync(
        BrowserSiteMemberChoice targetMember,
        string normalizedOrigin,
        BrowserSiteRowViewModel? editingRow,
        BrowserSiteAccountChoice? chosenAccount,
        BrowserSiteEditorViewModel editor)
    {
        if (!SupportsWebsiteAccounts) return null;

        var warnings = new List<string>();

        if (editingRow?.BoundAccount is { } oldAccount
            && (chosenAccount is null
                || chosenAccount.EntryId != oldAccount.EntryId
                || editingRow.MembershipId != targetMember.MembershipId
                || !string.Equals(editingRow.Origin, normalizedOrigin, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var branchGrant in FindActiveBranchGrants(oldAccount, editingRow.AgentId, editingRow.Origin))
            {
                try
                {
                    await source.RevokeAccountGrantAsync(
                        oldAccount.EntryId,
                        branchGrant.GrantId,
                        new RevokeKeyVaultGrantCommand
                        {
                            ExpectedVersion = oldAccount.EntryVersion,
                            Reason = "browser_site_unlinked"
                        },
                        new CommandOptions { IdempotencyKey = $"browser-site-grant-revoke-{Guid.NewGuid():N}" },
                        CancellationToken.None);
                }
                catch (Exception exception)
                {
                    warnings.Add(Loc.F("Preview.0318", UiError.From(exception).Message));
                    break;
                }
            }
        }

        if (chosenAccount is not null && targetMember.AgentId != Guid.Empty)
        {
            var matchingGrant = FindActiveBranchGrants(chosenAccount, targetMember.AgentId, normalizedOrigin).FirstOrDefault()
                ?? FindActiveAnyMatchingGrants(chosenAccount, targetMember.AgentId, normalizedOrigin).FirstOrDefault();

            if (matchingGrant is not null)
            {
                if (source.SupportsDeviceBindings && editor.HasDeviceBindingChangeFor(matchingGrant))
                {
                    var selectedIds = editor.SelectedDeviceIds;
                    if (selectedIds.Count == 0)
                        warnings.Add(Loc.T("Preview.0324"));

                    try
                    {
                        await source.SaveAccountGrantAsync(
                            chosenAccount.EntryId,
                            new SaveKeyVaultGrantCommand
                            {
                                GrantId = matchingGrant.GrantId,
                                ExpectedVersion = chosenAccount.EntryVersion,
                                AgentId = matchingGrant.AgentId,
                                ScopeKind = matchingGrant.ScopeKind,
                                ProjectId = matchingGrant.ProjectId,
                                BranchId = matchingGrant.BranchId,
                                AllowedPurposes = matchingGrant.AllowedPurposes.Count > 0
                                    ? matchingGrant.AllowedPurposes
                                    : [KeyVaultWebsitePurposes.BrowserLogin],
                                ConsumerKey = matchingGrant.ConsumerKey,
                                SiteOrigin = matchingGrant.SiteOrigin,
                                Note = matchingGrant.Note,
                                ExpiresAt = matchingGrant.ExpiresAt,
                                AllowedReceiverConnectorIds = selectedIds
                            },
                            new CommandOptions { IdempotencyKey = $"browser-site-grant-save-{Guid.NewGuid():N}" },
                            CancellationToken.None);
                    }
                    catch (Exception exception)
                    {
                        warnings.Add(Loc.F("Preview.0318", UiError.From(exception).Message));
                    }
                }
                else if (source.SupportsDeviceBindings && matchingGrant.DeviceBindings.Count == 0)
                {
                    warnings.Add(Loc.T("Preview.0324"));
                }
            }
            else
            {
                IReadOnlyList<Guid> connectorIds = [];
                if (source.SupportsDeviceBindings)
                {
                    if (editor.ShowDeviceBindingsSection)
                    {
                        connectorIds = editor.SelectedDeviceIds;
                    }
                    else
                    {
                        try
                        {
                            connectorIds = await source.GetFriendReceiverConnectorIdsAsync(ProjectId, targetMember.AgentId, CancellationToken.None);
                        }
                        catch
                        {
                            connectorIds = [];
                        }
                    }

                    if (connectorIds.Count == 0)
                        warnings.Add(Loc.T("Preview.0324"));
                }

                try
                {
                    await source.SaveAccountGrantAsync(
                        chosenAccount.EntryId,
                        new SaveKeyVaultGrantCommand
                        {
                            GrantId = null,
                            ExpectedVersion = null,
                            AgentId = targetMember.AgentId,
                            ScopeKind = BranchId is not null ? KeyVaultScopeKinds.Branch : KeyVaultScopeKinds.Project,
                            ProjectId = ProjectId,
                            BranchId = BranchId,
                            AllowedPurposes = [KeyVaultWebsitePurposes.BrowserLogin],
                            ConsumerKey = KeyVaultConsumerKeys.ReceiverBrowserLogin,
                            SiteOrigin = normalizedOrigin,
                            AllowedReceiverConnectorIds = source.SupportsDeviceBindings ? connectorIds : null
                        },
                        new CommandOptions { IdempotencyKey = $"browser-site-grant-save-{Guid.NewGuid():N}" },
                        CancellationToken.None);
                }
                catch (Exception exception)
                {
                    warnings.Add(Loc.F("Preview.0318", UiError.From(exception).Message));
                }
            }
        }

        return warnings.Count > 0 ? string.Join(" ", warnings.Distinct()) : null;
    }

    private async Task RefreshAccountsAfterMutationAsync()
    {
        if (!SupportsWebsiteAccounts) return;
        try
        {
            websiteAccounts = await source.GetWebsiteAccountsAsync(CancellationToken.None);
        }
        catch
        {
            // Keep prior account snapshot if background refresh fails; load button stays available.
        }
    }

    private async Task RebuildRowsAsync()
    {
        var stalePreferenceKeys = new List<(Guid ProjectId, Guid? BranchId, Guid MembershipId, string Origin)>();
        var nextRows = new List<BrowserSiteRowViewModel>();

        foreach (var member in MemberChoices)
        {
            if (!memberStates.TryGetValue(member.MembershipId, out var state) || !state.Loaded)
                continue;

            foreach (var site in state.Sites)
            {
                var (boundAccount, invalidationNotice, hasDeviceWarning, isStalePref) = ResolveRowAccountState(member, site.Origin);
                if (isStalePref)
                    stalePreferenceKeys.Add((ProjectId, BranchId, member.MembershipId, site.Origin));

                nextRows.Add(new BrowserSiteRowViewModel(
                    member,
                    site.Origin,
                    site.ResourceOrigins ?? [],
                    state.Revision,
                    boundAccount,
                    invalidationNotice,
                    hasDeviceWarning,
                    isEditable: true,
                    canMutate: () => !IsSaving && !disposed,
                    OpenEditSiteEditor,
                    row => _ = RemoveSiteAsync(row)));
            }
        }

        if (stalePreferenceKeys.Count > 0 && preferencesStore is not null)
        {
            await preferencesStore.ClearPreferredEntriesAsync(stalePreferenceKeys);
        }

        Rows.Clear();
        foreach (var row in nextRows) Rows.Add(row);

        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(HasFatalError));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(SiteCountText));
        CommandManager.InvalidateRequerySuggested();
    }

    private (BrowserSiteAccountChoice? BoundAccount, string? InvalidationNotice, bool HasDeviceWarning, bool ClearPreference) ResolveRowAccountState(
        BrowserSiteMemberChoice member,
        string siteOrigin)
    {
        if (!SupportsWebsiteAccounts)
            return (null, null, false, false);

        var preferredEntryId = preferencesStore?.GetPreferredEntryId(ProjectId, BranchId, member.MembershipId, siteOrigin);
        if (preferredEntryId is { } prefId)
        {
            var preferredEntry = websiteAccounts.FirstOrDefault(entry => entry.EntryId == prefId);
            if (preferredEntry is null || !string.Equals(preferredEntry.Status, KeyVaultEntryStatuses.Active, StringComparison.Ordinal))
            {
                return (null, Loc.T("Preview.0306"), false, true);
            }

            if (!WebsiteOriginPolicy.IsHttpsOrigin(preferredEntry.SiteOrigin)
                || !string.Equals(preferredEntry.SiteOrigin, siteOrigin, StringComparison.OrdinalIgnoreCase))
            {
                return (null, Loc.T("Preview.0307"), false, true);
            }

            var matchingGrants = FindActiveAnyMatchingGrants(preferredEntry, member.AgentId, siteOrigin);
            if (matchingGrants.Count == 0)
            {
                return (null, Loc.T("Preview.0308"), false, true);
            }

            var deviceWarning = source.SupportsDeviceBindings && matchingGrants.All(grant => grant.DeviceBindings.Count == 0);
            return (preferredEntry, null, deviceWarning, false);
        }

        foreach (var entry in websiteAccounts
            .Where(item => string.Equals(item.Status, KeyVaultEntryStatuses.Active, StringComparison.Ordinal)
                && WebsiteOriginPolicy.IsHttpsOrigin(item.SiteOrigin)
                && string.Equals(item.SiteOrigin, siteOrigin, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.EntryId))
        {
            var grants = FindActiveAnyMatchingGrants(entry, member.AgentId, siteOrigin);
            if (grants.Count == 0) continue;
            var deviceWarning = source.SupportsDeviceBindings && grants.All(grant => grant.DeviceBindings.Count == 0);
            return (entry, null, deviceWarning, false);
        }

        return (null, null, false, false);
    }

    private IReadOnlyList<KeyVaultGrantView> FindActiveBranchGrants(BrowserSiteAccountChoice account, Guid agentId, string siteOrigin) =>
        FindActiveAnyMatchingGrants(account, agentId, siteOrigin)
            .Where(grant => string.Equals(grant.ScopeKind, KeyVaultScopeKinds.Branch, StringComparison.Ordinal)
                && grant.ProjectId == ProjectId
                && grant.BranchId == BranchId)
            .ToArray();

    private IReadOnlyList<KeyVaultGrantView> FindActiveAnyMatchingGrants(BrowserSiteAccountChoice account, Guid agentId, string siteOrigin)
    {
        if (agentId == Guid.Empty) return [];
        var now = DateTimeOffset.UtcNow;
        return account.Grants
            .Where(grant =>
                string.Equals(grant.Status, KeyVaultGrantStatuses.Active, StringComparison.Ordinal)
                && grant.AgentId == agentId
                && (grant.ExpiresAt is null || grant.ExpiresAt > now)
                && IsGrantScopeActiveForCurrentBranch(grant)
                && grant.AllowedPurposes.Any(purpose => string.Equals(purpose, KeyVaultWebsitePurposes.BrowserLogin, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrWhiteSpace(grant.ConsumerKey)
                    || string.Equals(grant.ConsumerKey, KeyVaultConsumerKeys.ReceiverBrowserLogin, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrWhiteSpace(grant.SiteOrigin)
                    || string.Equals(
                        WebsiteOriginPolicy.TryNormalizeWebsiteStorageOrigin(grant.SiteOrigin, out var grantOrigin, out _)
                            ? grantOrigin
                            : grant.SiteOrigin.Trim(),
                        siteOrigin,
                        StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }

    private bool IsGrantScopeActiveForCurrentBranch(KeyVaultGrantView grant) => grant.ScopeKind switch
    {
        KeyVaultScopeKinds.AnyAuthorizedSession => true,
        KeyVaultScopeKinds.Project => grant.ProjectId == ProjectId,
        KeyVaultScopeKinds.Branch => grant.ProjectId == ProjectId && grant.BranchId == BranchId,
        _ => false
    };

    private static List<BrowserSiteAuthorization> BuildUpdatedSiteList(
        IReadOnlyList<BrowserSiteAuthorization> existingSites,
        string? replaceOldOrigin,
        string newNormalizedOrigin)
    {
        var result = new List<BrowserSiteAuthorization>(existingSites.Count + 1);
        var replaced = false;

        foreach (var existing in existingSites)
        {
            if (!replaced
                && replaceOldOrigin is not null
                && string.Equals(existing.Origin, replaceOldOrigin, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(new BrowserSiteAuthorization
                {
                    Origin = newNormalizedOrigin,
                    ResourceOrigins = []
                });
                replaced = true;
            }
            else
            {
                result.Add(new BrowserSiteAuthorization
                {
                    Origin = existing.Origin,
                    ResourceOrigins = existing.ResourceOrigins ?? []
                });
            }
        }

        if (!replaced)
        {
            result.Add(new BrowserSiteAuthorization
            {
                Origin = newNormalizedOrigin,
                ResourceOrigins = []
            });
        }

        return result;
    }

    private static bool HasDuplicateOrigin(IReadOnlyList<BrowserSiteAuthorization> sites, string targetOrigin, out int count)
    {
        count = 0;
        foreach (var site in sites)
        {
            if (string.Equals(site.Origin, targetOrigin, StringComparison.OrdinalIgnoreCase))
                count++;
        }

        return count > 1;
    }

    private Task ClearPreferenceSafeAsync(Guid membershipId, string origin) =>
        preferencesStore?.SetPreferredEntryIdAsync(ProjectId, BranchId, membershipId, origin, null)
        ?? Task.CompletedTask;

    private string FormatSetError(Exception exception)
    {
        var failure = UiError.From(exception);
        if (failure.IsVersionConflict)
        {
            return TryExtractLatestVersion(exception, out var latestRevision)
                ? Loc.F("Preview.0281", latestRevision)
                : failure.Message;
        }

        return failure.Message;
    }

    private void OnBusyChanged()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanReload));
        OnPropertyChanged(nameof(CanAddSite));
        OnPropertyChanged(nameof(ShowEmptyState));
        CommandManager.InvalidateRequerySuggested();
    }

    private bool EnsureCurrentContext()
    {
        if (disposed || !IsSameConnection() || (isContextValid is not null && !isContextValid()))
        {
            Error = Loc.T("Preview.0282");
            return false;
        }

        return true;
    }

    private bool IsSameConnection() =>
        ReferenceEquals(source.ScopeIdentity, ScopeIdentity) && source.Generation == Generation;

    private static bool TryExtractLatestVersion(Exception exception, out long latestVersion)
    {
        latestVersion = 0;
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is not HarnessHubBusinessException { Details: { } details }) continue;
            if (!details.TryGetValue("latest_version", out var raw) || raw is null) continue;
            if (raw is long l) { latestVersion = l; return true; }
            if (raw is int i) { latestVersion = i; return true; }
            if (raw is JsonElement { ValueKind: JsonValueKind.Number } je && je.TryGetInt64(out var parsed))
            {
                latestVersion = parsed;
                return true;
            }
            if (long.TryParse(raw.ToString(), out var strParsed))
            {
                latestVersion = strParsed;
                return true;
            }
        }

        return false;
    }

    public Task CancelAsync()
    {
        SiteEditor = null;
        loadCancellation?.Cancel();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        SiteEditor = null;
        loadCancellation?.Cancel();
        loadCancellation?.Dispose();
        loadCancellation = null;
    }
}
