using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.KeyVault;

namespace HarnessHub.Client.ViewModels.KeyVault;

internal static class KeyVaultDeviceText
{
    public static string Format(string? displayName, Guid? connectorId)
    {
        var name = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
        var shortId = connectorId is { } id && id != Guid.Empty ? id.ToString("N")[..8] : null;
        return (name, shortId) switch
        {
            ({ } n, { } s) => $"{n} · {s}",
            ({ } n, null) => n,
            (null, { } s) => s,
            _ => string.Empty
        };
    }
}

/// <summary>Key Vault 设置页内的二级分类。</summary>
public enum KeyVaultSection
{
    Website,
    Credentials
}

public static class KeyVaultKinds
{
    public const string Token = "token";
    public const string ApiKey = "api_key";
    public const string UsernamePassword = "username_password";
}

public static class KeyVaultStatuses
{
    public const string PendingApproval = "pending_approval";
    public const string Active = "active";
    public const string Revoked = "revoked";
}

public static class KeyVaultGrantScopes
{
    public const string AnyAuthorizedSession = "any_authorized_session";
    public const string Project = "project";
    public const string Branch = "branch";
}

/// <summary>Settings projection. A saved username is display-only. Passwords, tokens and API keys are never returned.</summary>
public sealed record KeyVaultEntryItem(
    Guid EntryId,
    int Version,
    int SecretVersion,
    string DisplayName,
    string? AccountLabel,
    string Kind,
    string Status,
    string OwnerKind,
    string? OwnerDisplayName,
    string? Description,
    IReadOnlyList<string> Purposes,
    bool HasSecret,
    bool HasUsername,
    bool HasPassword,
    string? SecretHint,
    bool Consumable,
    string ConsumptionStatus,
    int ActiveLeaseCount,
    IReadOnlyList<KeyVaultGrantItem> Grants,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? RotatedAt,
    DateTimeOffset? RevokedAt,
    string? UsernameHint = null)
{
    public string? Username { get; init; }
    public string? DisplayUsername => Username ?? UsernameHint;
    public override string ToString() => $"KeyVaultEntryItem ({EntryId})";

    public string StatusLabel => Loc.T("KeyVault.Status." + Status);
    public string KindLabel => Loc.T("KeyVault.Kind." + Kind);
    public string OwnerLabel => OwnerKind == "agent"
        ? (OwnerDisplayName ?? Loc.T("KeyVault.Owner.Agent"))
        : Loc.T("KeyVault.Owner.User");
    public string ConsumptionLabel => Consumable
        ? Loc.T("KeyVault.Consumption.Available")
        : Loc.T("KeyVault.Consumption.None");
    public string PurposesText => string.Join(", ", Purposes);
    public string SecretLabel => HasSecret
        ? Loc.T("KeyVault.Secret.Present")
        : HasUsername || HasPassword
            ? Loc.T("KeyVault.Secret.UsernamePassword")
            : Loc.T("KeyVault.Secret.Missing");
}

/// <summary>Bound Receiver connector summary on an authorized website-account grant.</summary>
public sealed record KeyVaultGrantDeviceItem(
    Guid ConnectorId,
    Guid InstallationId,
    string? DisplayName)
{
    public string Label => KeyVaultDeviceText.Format(DisplayName, ConnectorId);
}

/// <summary>Receiver device candidate projected from team connectors for grant binding selection.</summary>
public sealed record KeyVaultDeviceChoiceItem(
    Guid ConnectorId,
    Guid AgentId,
    string DisplayName,
    Guid? InstallationId = null,
    string? PathKindLabel = null,
    bool? IsOnline = null,
    bool IsPending = false,
    bool IsRevoked = false)
{
    public bool IsPaired => InstallationId is { } id && id != Guid.Empty;
    public bool CanBind => !IsRevoked && IsPaired;
}

public sealed class KeyVaultDeviceSelectionRow : ObservableObject
{
    private readonly Action onChanged;
    private bool isSelected;

    public KeyVaultDeviceSelectionRow(
        Guid connectorId,
        string displayName,
        string? detailLabel,
        bool isSelectable,
        bool isSelected,
        Action onChanged)
    {
        ConnectorId = connectorId;
        DisplayName = displayName;
        DetailLabel = detailLabel;
        IsSelectable = isSelectable;
        this.isSelected = isSelected && isSelectable;
        this.onChanged = onChanged;
    }

    public Guid ConnectorId { get; }
    public string DisplayName { get; }
    public string? DetailLabel { get; }
    public bool IsSelectable { get; }
    public bool HasDetail => !string.IsNullOrWhiteSpace(DetailLabel);

    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (!IsSelectable && value) return;
            if (!SetProperty(ref isSelected, value)) return;
            onChanged();
        }
    }
}

public sealed record KeyVaultGrantItem(
    Guid GrantId,
    Guid EntryId,
    int Version,
    Guid AgentId,
    string? AgentDisplayName,
    string ScopeKind,
    Guid? ProjectId,
    string? ProjectName,
    Guid? BranchId,
    IReadOnlyList<string> Purposes,
    string? ConsumerKey,
    string? Note,
    string Status,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset CreatedAt,
    string? SiteOrigin = null,
    IReadOnlyList<KeyVaultGrantDeviceItem>? DeviceBindings = null)
{
    public string StatusLabel => Loc.T("KeyVault.GrantStatus." + Status);
    public string AgentLabel => AgentDisplayName ?? AgentId.ToString("N")[..8];
    public string PurposesText => string.Join(", ", Purposes);
    public bool HasDeviceBindings => DeviceBindings is { Count: > 0 };
    public string DeviceBindingsText => DeviceBindings is { Count: > 0 } devices
        ? string.Join(" · ", devices.Select(device => device.Label))
        : string.Empty;
    public string DeviceBindingsLine => HasDeviceBindings
        ? Loc.T("KeyVault.Grant.DevicesPrefix") + DeviceBindingsText
        : string.Empty;
    public string ExpiresLabel => ExpiresAt is { } value
        ? Loc.F("KeyVault.Grant.Expires", value.ToLocalTime().ToString("yyyy-MM-dd"))
        : string.Empty;
    public string ScopeLabel => ScopeKind switch
    {
        KeyVaultGrantScopes.Project => ProjectName is { Length: > 0 } name ? Loc.F("KeyVault.Scope.Project", name) : Loc.T("KeyVault.Scope.ProjectUnknown"),
        KeyVaultGrantScopes.Branch => Loc.T("KeyVault.Scope.Branch"),
        _ => Loc.T("KeyVault.Scope.AnySession")
    };
}

public sealed record KeyVaultUsageItem(
    Guid UsageId,
    Guid EntryId,
    string EntryDisplayName,
    string Kind,
    string? AgentDisplayName,
    string? ConsumerKey,
    string Purpose,
    string Status,
    string? OutcomeCode,
    bool IsActiveSession,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string? SiteOrigin = null,
    string? SiteDomain = null,
    string? ProjectName = null,
    Guid? BranchId = null,
    string? Note = null,
    Guid? DeviceConnectorId = null,
    Guid? DeviceInstallationId = null,
    string? DeviceDisplayName = null)
{
    public string StatusLabel => Loc.T("KeyVault.UsageStatus." + Status);
    public string TimeLabel => (CompletedAt ?? StartedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string SiteLabel => SiteOrigin ?? SiteDomain ?? string.Empty;
    public string AgentLabel => AgentDisplayName ?? ConsumerKey ?? string.Empty;
    public string PurposeLabel => Purpose;
    public string ProjectLabel => ProjectName is { Length: > 0 } name ? name : BranchId is { } id ? id.ToString("N")[..8] : string.Empty;
    public string OutcomeLabel => OutcomeCode ?? string.Empty;
    public string DeviceLabel => KeyVaultDeviceText.Format(DeviceDisplayName, DeviceConnectorId);
    public bool HasDevice => DeviceLabel.Length > 0;
    public string DeviceLine => HasDevice ? Loc.T("KeyVault.DevicePrefix") + DeviceLabel : string.Empty;
    public string SiteDeviceSummary => string.Join(" · ", new[] { SiteLabel, DeviceLabel }.Where(value => value.Length > 0));
    public bool HasSiteDeviceSummary => SiteDeviceSummary.Length > 0;
    public string ActiveLabel => IsActiveSession ? Loc.T("KeyVault.UsageStatus.in_use") : StatusLabel;
}

public sealed record KeyVaultAuditItem(
    Guid AuditId,
    Guid EntryId,
    string EntryDisplayName,
    string Action,
    string? ActorDisplayName,
    string? TargetDisplayName,
    string FixedSummary,
    string? Note,
    string Status,
    DateTimeOffset OccurredAt,
    string? SiteOriginSnapshot = null,
    string? SiteDomainSnapshot = null,
    Guid? DeviceConnectorId = null,
    Guid? DeviceInstallationId = null,
    string? DeviceDisplayName = null)
{
    public string ActionLabel => Loc.T("KeyVault.AuditAction." + Action);
    public string TimeLabel => OccurredAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string SiteLabel => SiteOriginSnapshot ?? SiteDomainSnapshot ?? string.Empty;
    public string DeviceLabel => KeyVaultDeviceText.Format(DeviceDisplayName, DeviceConnectorId);
    public string SiteDeviceSummary => string.Join(" · ", new[] { SiteLabel, DeviceLabel }.Where(value => value.Length > 0));
    public bool HasSiteDeviceSummary => SiteDeviceSummary.Length > 0;
}

public sealed record KeyVaultConsumerItem(string ConsumerKey, string DisplayName, IReadOnlyList<string> SupportedKinds);

/// <summary>Non-wire friend option used by the grant editor; the gateway adapter maps team members later.</summary>
public sealed record KeyVaultFriendItem(Guid AgentId, string DisplayName);

public sealed record KeyVaultGrantDraft(
    Guid AgentId,
    string ScopeKind,
    Guid? ProjectId,
    Guid? BranchId,
    IReadOnlyList<string> Purposes,
    string? ConsumerKey,
    string? Note,
    DateTimeOffset? ExpiresAt,
    string? SiteOrigin = null,
    IReadOnlyList<Guid>? AllowedReceiverConnectorIds = null);

public sealed record KeyVaultSnapshot(
    bool Supported,
    string? UnavailableReason,
    IReadOnlyList<KeyVaultConsumerItem> Consumers,
    IReadOnlyList<KeyVaultFriendItem> Friends,
    IReadOnlyList<KeyVaultEntryItem> Entries,
    IReadOnlyList<KeyVaultUsageItem> ActiveSessions,
    IReadOnlyList<KeyVaultUsageItem> Usage,
    IReadOnlyList<KeyVaultAuditItem> Audit,
    string? UsageCursor = null,
    string? AuditCursor = null);

public sealed record KeyVaultHistoryPage<T>(IReadOnlyList<T> Items, string? NextCursor);

/// <summary>Write-only credential draft. It is never surfaced in list/detail bindings or logs.</summary>
public sealed record KeyVaultEntryDraft(
    string DisplayName,
    string? AccountLabel,
    string Kind,
    string? Description,
    IReadOnlyList<string> Purposes,
    string? Token,
    string? ApiKey,
    string? Username,
    string? Password,
    bool ReplaceSecret)
{
    public override string ToString() => "KeyVaultEntryDraft (credentials redacted)";
}

/// <summary>UI-facing seam; the gateway adapter maps the shared Key Vault DTOs when they land.</summary>
public interface IKeyVaultSource
{
    object ScopeIdentity { get; }
    long Generation { get; }
    bool IsSupported { get; }
    bool SupportsUsernames => false;

    Task<KeyVaultSnapshot> GetAsync(CancellationToken cancellationToken);

    Task SaveEntryAsync(KeyVaultEntryDraft draft, Guid? entryId, int expectedVersion, CancellationToken cancellationToken);

    Task ApproveEntryAsync(Guid entryId, int expectedVersion, CancellationToken cancellationToken);

    Task RevokeEntryAsync(Guid entryId, int expectedVersion, string? reason, CancellationToken cancellationToken);

    Task RotateEntryAsync(Guid entryId, int expectedVersion, int expectedSecretVersion, KeyVaultEntryDraft draft, CancellationToken cancellationToken);

    Task<KeyVaultHistoryPage<KeyVaultUsageItem>> GetUsageAsync(string? cursor, CancellationToken cancellationToken);

    Task<KeyVaultHistoryPage<KeyVaultAuditItem>> GetAuditAsync(string? cursor, CancellationToken cancellationToken);

    Task SaveGrantAsync(Guid entryId, Guid? grantId, int expectedVersion, KeyVaultGrantDraft draft, CancellationToken cancellationToken);

    Task RevokeGrantAsync(Guid entryId, Guid grantId, int expectedVersion, CancellationToken cancellationToken);

    Task RevokeLeaseAsync(Guid usageId, CancellationToken cancellationToken);
}

public sealed class KeyVaultEntryEditor : ObservableObject
{
    internal const string PurposeSeparators = ",，;；\r\n";

    public KeyVaultEntryEditor() => ObserveLanguage(nameof(Title), nameof(KindLabel));

    private string displayName = string.Empty;
    private string? accountLabel;
    private string kind = KeyVaultKinds.Token;
    private string? description;
    private IReadOnlyList<string> purposes = [];
    private string pendingPurpose = string.Empty;
    private string? token;
    private string? apiKey;
    private string? username;
    private string? password;
    private string? error;
    private bool isSaving;

    public Guid? EntryId { get; private set; }
    public int ExpectedVersion { get; private set; }
    public int ExpectedSecretVersion { get; private set; }
    public bool IsRotate { get; private set; }
    public string? DisplayUsername { get; private set; }
    public string? SecretHint { get; private set; }

    public string DisplayName { get => displayName; set => SetProperty(ref displayName, value); }
    public string? AccountLabel { get => accountLabel; set => SetProperty(ref accountLabel, value); }
    public string Kind
    {
        get => kind;
        set
        {
            if (!SetProperty(ref kind, value)) return;
            ClearSensitive();
            Error = null;
            OnPropertyChanged(nameof(KindLabel));
            OnPropertyChanged(nameof(IsToken));
            OnPropertyChanged(nameof(IsApiKey));
            OnPropertyChanged(nameof(IsUsernamePassword));
        }
    }
    public string? Description { get => description; set => SetProperty(ref description, value); }
    public IReadOnlyList<string> Purposes
    {
        get => purposes;
        private set
        {
            if (!SetProperty(ref purposes, value)) return;
            OnPropertyChanged(nameof(PurposeCount));
            OnPropertyChanged(nameof(PurposesText));
        }
    }
    public string PurposeCount => $"{Purposes.Count} / {KeyVaultContract.MaxPurposesPerEntryOrGrant}";
    public string PurposesText
    {
        get => string.Join(", ", Purposes);
        set
        {
            PendingPurpose = string.Empty;
            Purposes = SplitPurposes(value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }
    public string PendingPurpose
    {
        get => pendingPurpose;
        set
        {
            if (SetProperty(ref pendingPurpose, value) && Error is not null && Error == Loc.T("KeyVault.Editor.PurposesInvalid"))
                Error = null;
        }
    }
    public string? Token { get => token; set => SetProperty(ref token, value); }
    public string? ApiKey { get => apiKey; set => SetProperty(ref apiKey, value); }
    public string? Username { get => username; set => SetProperty(ref username, value); }
    public string? Password { get => password; set => SetProperty(ref password, value); }
    public string? Error { get => error; set => SetProperty(ref error, value); }
    public bool IsSaving { get => isSaving; set { if (SetProperty(ref isSaving, value)) CommandManager.InvalidateRequerySuggested(); } }

    public string Title => IsRotate
        ? Loc.T("KeyVault.Editor.RotateTitle")
        : EntryId is null ? Loc.T("KeyVault.Editor.CreateTitle") : Loc.T("KeyVault.Editor.EditTitle");
    public string KindLabel => Loc.T("KeyVault.Kind." + Kind);
    public bool IsToken { get => Kind == KeyVaultKinds.Token; set { if (value && IsKindEditable) Kind = KeyVaultKinds.Token; } }
    public bool IsApiKey { get => Kind == KeyVaultKinds.ApiKey; set { if (value && IsKindEditable) Kind = KeyVaultKinds.ApiKey; } }
    public bool IsUsernamePassword { get => Kind == KeyVaultKinds.UsernamePassword; set { if (value && IsKindEditable) Kind = KeyVaultKinds.UsernamePassword; } }
    public bool IsKindEditable => EntryId is null;

    public void ClearSensitive()
    {
        Token = null;
        ApiKey = null;
        Username = null;
        Password = null;
    }

    public void Reset(KeyVaultEntryItem? entry, string kind, bool rotate)
    {
        EntryId = entry?.EntryId;
        ExpectedVersion = entry?.Version ?? 0;
        ExpectedSecretVersion = entry?.SecretVersion ?? 0;
        IsRotate = rotate;
        DisplayName = entry?.DisplayName ?? string.Empty;
        AccountLabel = entry?.AccountLabel;
        Kind = kind;
        Description = entry?.Description;
        // Keep existing purposes intact even when a server-supplied value contains a separator.
        Purposes = entry?.Purposes ?? [];
        PendingPurpose = string.Empty;
        DisplayUsername = entry?.DisplayUsername;
        SecretHint = entry?.SecretHint;
        ClearSensitive();
        Error = null;
        OnPropertyChanged(nameof(IsRotate));
        OnPropertyChanged(nameof(DisplayUsername));
        OnPropertyChanged(nameof(SecretHint));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(KindLabel));
        OnPropertyChanged(nameof(IsToken));
        OnPropertyChanged(nameof(IsApiKey));
        OnPropertyChanged(nameof(IsUsernamePassword));
        OnPropertyChanged(nameof(IsKindEditable));
    }

    private static string[] SplitPurposes(string text) => text.Split(
        PurposeSeparators.ToCharArray(), StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // Adding tags and saving an unfinished input use the same validation. A rejected paste stays editable.
    public bool CommitPurposes()
    {
        var next = Purposes.Concat(SplitPurposes(PendingPurpose)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (next.Length > KeyVaultContract.MaxPurposesPerEntryOrGrant
            || next.Any(p => p.Length > KeyVaultContract.MaxPurposeChars || p.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))))
        {
            Error = Loc.T("KeyVault.Editor.PurposesInvalid");
            return false;
        }
        if (PendingPurpose.Length > 0) Purposes = next;
        PendingPurpose = string.Empty;
        return true;
    }

    public void RemovePurpose(string purpose)
    {
        Purposes = Purposes.Where(p => p != purpose).ToArray();
        if (Error == Loc.T("KeyVault.Editor.PurposesInvalid")) Error = null;
    }

    public bool TryBuildDraft(out KeyVaultEntryDraft draft)
    {
        var name = DisplayName.Trim();
        if (name.Length is < 1 or > 100)
        {
            Error = Loc.T("KeyVault.Editor.NameRequired");
            draft = null!;
            return false;
        }

        if (!CommitPurposes())
        {
            draft = null!;
            return false;
        }

        var replace = EntryId is null || IsRotate ||
            (IsToken && !string.IsNullOrEmpty(Token)) ||
            (IsApiKey && !string.IsNullOrEmpty(ApiKey)) ||
            (IsUsernamePassword && (!string.IsNullOrEmpty(Username) || !string.IsNullOrEmpty(Password)));
        if (replace && IsUsernamePassword && (string.IsNullOrWhiteSpace(Username) || string.IsNullOrEmpty(Password)))
        {
            Error = Loc.T("KeyVault.Editor.UsernamePasswordRequired");
            draft = null!;
            return false;
        }

        if (replace && ((IsToken && string.IsNullOrEmpty(Token)) || (IsApiKey && string.IsNullOrEmpty(ApiKey))))
        {
            Error = Loc.T("KeyVault.Editor.SecretRequired");
            draft = null!;
            return false;
        }

        Error = null;
        draft = new KeyVaultEntryDraft(
            name,
            string.IsNullOrWhiteSpace(AccountLabel) ? null : AccountLabel.Trim(),
            Kind,
            string.IsNullOrWhiteSpace(Description) ? null : Description.Trim(),
            Purposes,
            replace && IsToken ? Token : null,
            replace && IsApiKey ? ApiKey : null,
            replace && IsUsernamePassword ? Username : null,
            replace && IsUsernamePassword ? Password : null,
            replace);
        return true;
    }
}

internal static class KeyVaultDeviceSelectionHelper
{
    public static void PopulateRows(
        ObservableCollection<KeyVaultDeviceSelectionRow> target,
        Guid agentId,
        IReadOnlyList<KeyVaultDeviceChoiceItem> allDevices,
        IReadOnlySet<Guid>? selectedIds,
        IReadOnlyList<KeyVaultGrantDeviceItem> existingBindings,
        bool includeMissingBindings,
        Action onSelectionChanged)
    {
        target.Clear();
        if (agentId == Guid.Empty) return;

        var candidateDevices = allDevices
            .Where(device => device.AgentId == agentId)
            .OrderByDescending(device => device.CanBind)
            .ThenByDescending(device => device.IsOnline == true)
            .ThenBy(device => device.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var seen = new HashSet<Guid>();
        foreach (var device in candidateDevices)
        {
            seen.Add(device.ConnectorId);
            var isSelected = device.CanBind && selectedIds?.Contains(device.ConnectorId) == true;
            target.Add(new KeyVaultDeviceSelectionRow(
                device.ConnectorId,
                device.DisplayName,
                BuildDeviceDetail(device),
                device.CanBind,
                isSelected,
                onSelectionChanged));
        }

        if (!includeMissingBindings) return;

        foreach (var bound in existingBindings)
        {
            if (!seen.Add(bound.ConnectorId)) continue;
            target.Add(new KeyVaultDeviceSelectionRow(
                bound.ConnectorId,
                bound.Label,
                Loc.T("KeyVault.GrantEditor.DeviceUnavailable"),
                isSelectable: false,
                isSelected: false,
                onSelectionChanged));
        }
    }

    public static IReadOnlyList<Guid> GetSelectedConnectorIds(IEnumerable<KeyVaultDeviceSelectionRow> rows) =>
        rows.Where(row => row.IsSelectable && row.IsSelected)
            .Select(row => row.ConnectorId)
            .ToArray();

    public static string BuildDeviceDetail(KeyVaultDeviceChoiceItem device)
    {
        if (device.IsRevoked) return Loc.T("KeyVault.GrantEditor.DeviceRevoked");
        if (!device.IsPaired) return Loc.T("KeyVault.GrantEditor.DeviceUnpaired");

        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(device.PathKindLabel))
        {
            parts.Add(device.PathKindLabel.Trim());
        }

        var status = device.IsPending
            ? Loc.T("Member.0261")
            : device.IsOnline switch
            {
                true => Loc.T("Member.0246"),
                false => Loc.T("Member.0247"),
                null => null
            };
        if (!string.IsNullOrWhiteSpace(status))
        {
            parts.Add(status);
        }

        return string.Join(" · ", parts);
    }
}

public sealed class KeyVaultGrantEditor : ObservableObject
{
    private readonly Dictionary<Guid, HashSet<Guid>> selectedDevicesByFriend = [];
    private IReadOnlyList<KeyVaultFriendItem> friends = [];
    private IReadOnlyList<KeyVaultDeviceChoiceItem> allDevices = [];
    private IReadOnlyList<KeyVaultGrantDeviceItem> existingBindings = [];
    private Guid? originalGrantAgentId;
    private KeyVaultFriendItem? friend;
    private string scopeKind = KeyVaultGrantScopes.AnyAuthorizedSession;
    private string projectIdText = string.Empty;
    private string branchIdText = string.Empty;
    private string purposesText = string.Empty;
    private string? consumerKey;
    private string? note;
    private DateTime? expiresDate;
    private string? error;
    private bool isSaving;
    private bool showDeviceBindings;

    public Guid EntryId { get; private set; }
    public Guid? GrantId { get; private set; }
    public int ExpectedVersion { get; private set; }
    public string? SiteOrigin { get; private set; }
    public bool ShowDeviceBindings { get => showDeviceBindings; private set => SetProperty(ref showDeviceBindings, value); }
    public ObservableCollection<KeyVaultDeviceSelectionRow> DeviceRows { get; } = [];

    public IReadOnlyList<KeyVaultFriendItem> Friends { get => friends; private set => SetProperty(ref friends, value); }
    public KeyVaultFriendItem? Friend
    {
        get => friend;
        set
        {
            if (ReferenceEquals(friend, value)) return;
            CaptureFriendDeviceSelection();
            friend = value;
            OnPropertyChanged();
            RebuildDeviceRows();
        }
    }
    public string ScopeKind
    {
        get => scopeKind;
        set
        {
            if (!SetProperty(ref scopeKind, value)) return;
            OnPropertyChanged(nameof(IsProjectScope));
            OnPropertyChanged(nameof(IsBranchScope));
        }
    }
    public string ProjectIdText { get => projectIdText; set => SetProperty(ref projectIdText, value); }
    public string BranchIdText { get => branchIdText; set => SetProperty(ref branchIdText, value); }
    public string PurposesText { get => purposesText; set => SetProperty(ref purposesText, value); }
    public string? ConsumerKey { get => consumerKey; set => SetProperty(ref consumerKey, value); }
    public string? Note { get => note; set => SetProperty(ref note, value); }
    public DateTime? ExpiresDate { get => expiresDate; set => SetProperty(ref expiresDate, value); }
    public string? Error { get => error; set => SetProperty(ref error, value); }
    public bool IsSaving { get => isSaving; set { if (SetProperty(ref isSaving, value)) CommandManager.InvalidateRequerySuggested(); } }

    public bool IsProjectScope => ScopeKind == KeyVaultGrantScopes.Project;
    public bool IsBranchScope => ScopeKind == KeyVaultGrantScopes.Branch;
    public int SelectedDevicesCount => DeviceRows.Count(row => row.IsSelectable && row.IsSelected);
    public string DeviceSelectionSummary => Loc.F("KeyVault.GrantEditor.DevicesCount", SelectedDevicesCount, KeyVaultContract.MaxDevicesPerGrant);
    public bool ShowsSelectFriendForDevices => ShowDeviceBindings && Friend is null;
    public bool HasDeviceRows => ShowDeviceBindings && Friend is not null && DeviceRows.Count > 0;
    public bool ShowsNoDevicesForFriend => ShowDeviceBindings && Friend is not null && DeviceRows.Count == 0;
    public bool ShowsUnselectedDeviceHint => ShowDeviceBindings && Friend is not null && SelectedDevicesCount == 0;
    public string Title => GrantId is null ? Loc.T("KeyVault.GrantEditor.CreateTitle") : Loc.T("KeyVault.GrantEditor.EditTitle");

    public void Reset(
        Guid entryId,
        int expectedVersion,
        KeyVaultGrantItem? grant,
        IReadOnlyList<KeyVaultFriendItem> availableFriends,
        string? siteOrigin = null,
        bool supportsDeviceBindings = false,
        IReadOnlyList<KeyVaultDeviceChoiceItem>? availableDevices = null)
    {
        EntryId = entryId;
        ExpectedVersion = grant?.Version ?? expectedVersion;
        GrantId = grant?.GrantId;
        SiteOrigin = siteOrigin ?? grant?.SiteOrigin;
        ShowDeviceBindings = supportsDeviceBindings;
        allDevices = availableDevices ?? [];
        existingBindings = grant?.DeviceBindings ?? [];
        originalGrantAgentId = grant?.AgentId;
        selectedDevicesByFriend.Clear();
        if (grant?.DeviceBindings is { Count: > 0 } bindings)
        {
            selectedDevicesByFriend[grant.AgentId] = bindings.Select(item => item.ConnectorId).ToHashSet();
        }

        Friends = availableFriends;
        friend = grant is null ? null : availableFriends.FirstOrDefault(item => item.AgentId == grant.AgentId);
        OnPropertyChanged(nameof(Friend));
        ScopeKind = grant?.ScopeKind ?? KeyVaultGrantScopes.AnyAuthorizedSession;
        ProjectIdText = grant?.ProjectId?.ToString() ?? string.Empty;
        BranchIdText = grant?.BranchId?.ToString() ?? string.Empty;
        PurposesText = grant is null
            ? (!string.IsNullOrWhiteSpace(SiteOrigin) ? KeyVaultWebsitePurposes.BrowserLogin : string.Empty)
            : string.Join(", ", grant.Purposes);
        ConsumerKey = grant?.ConsumerKey;
        Note = grant?.Note;
        ExpiresDate = grant?.ExpiresAt?.ToLocalTime().Date;
        Error = null;
        RebuildDeviceRows();
        OnPropertyChanged(nameof(Title));
    }

    public bool TryBuildDraft(out KeyVaultGrantDraft draft)
    {
        if (Friend is not { } selectedFriend)
        {
            Error = Loc.T("KeyVault.GrantEditor.FriendRequired");
            draft = null!;
            return false;
        }

        var purposes = PurposesText
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (purposes.Length is < 1 or > 16 || purposes.Any(purpose => purpose.Length > 80))
        {
            Error = Loc.T("KeyVault.GrantEditor.PurposesRequired");
            draft = null!;
            return false;
        }

        IReadOnlyList<Guid>? allowedReceiverConnectorIds = null;
        if (ShowDeviceBindings)
        {
            var selectedIds = DeviceRows
                .Where(row => row.IsSelectable && row.IsSelected)
                .Select(row => row.ConnectorId)
                .Distinct()
                .ToArray();
            if (selectedIds.Length > KeyVaultContract.MaxDevicesPerGrant)
            {
                Error = Loc.F("KeyVault.GrantEditor.DevicesTooMany", KeyVaultContract.MaxDevicesPerGrant);
                draft = null!;
                return false;
            }
            allowedReceiverConnectorIds = selectedIds;
        }

        if (!TryParseOptionalId(ProjectIdText, out var projectId) || !TryParseOptionalId(BranchIdText, out var branchId))
        {
            Error = Loc.T("KeyVault.GrantEditor.IdInvalid");
            draft = null!;
            return false;
        }

        if (ScopeKind == KeyVaultGrantScopes.Project && projectId is null)
        {
            Error = Loc.T("KeyVault.GrantEditor.ProjectRequired");
            draft = null!;
            return false;
        }

        if (ScopeKind == KeyVaultGrantScopes.Branch && branchId is null)
        {
            Error = Loc.T("KeyVault.GrantEditor.BranchRequired");
            draft = null!;
            return false;
        }

        DateTimeOffset? expiresAt = null;
        if (ExpiresDate is { } date)
        {
            var end = new DateTimeOffset(DateTime.SpecifyKind(date.Date.AddDays(1).AddTicks(-1), DateTimeKind.Local));
            if (end <= DateTimeOffset.Now)
            {
                Error = Loc.T("KeyVault.GrantEditor.ExpiryInvalid");
                draft = null!;
                return false;
            }
            expiresAt = end;
        }

        Error = null;
        draft = new KeyVaultGrantDraft(
            selectedFriend.AgentId,
            ScopeKind,
            ScopeKind == KeyVaultGrantScopes.AnyAuthorizedSession ? null : projectId,
            ScopeKind == KeyVaultGrantScopes.Branch ? branchId : null,
            purposes,
            string.IsNullOrWhiteSpace(ConsumerKey) ? null : ConsumerKey.Trim(),
            string.IsNullOrWhiteSpace(Note) ? null : Note.Trim(),
            expiresAt,
            SiteOrigin,
            allowedReceiverConnectorIds);
        return true;
    }

    private void CaptureFriendDeviceSelection()
    {
        if (!ShowDeviceBindings || Friend is not { } previousFriend) return;
        selectedDevicesByFriend[previousFriend.AgentId] = DeviceRows
            .Where(row => row.IsSelectable && row.IsSelected)
            .Select(row => row.ConnectorId)
            .ToHashSet();
    }

    private void RebuildDeviceRows()
    {
        if (ShowDeviceBindings && Friend is { } selectedFriend)
        {
            selectedDevicesByFriend.TryGetValue(selectedFriend.AgentId, out var rememberedIds);
            KeyVaultDeviceSelectionHelper.PopulateRows(
                DeviceRows,
                selectedFriend.AgentId,
                allDevices,
                rememberedIds,
                existingBindings,
                includeMissingBindings: originalGrantAgentId == selectedFriend.AgentId,
                NotifyDeviceSelectionChanged);
        }
        else
        {
            DeviceRows.Clear();
        }

        NotifyDeviceSelectionChanged();
    }

    private void NotifyDeviceSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedDevicesCount));
        OnPropertyChanged(nameof(DeviceSelectionSummary));
        OnPropertyChanged(nameof(ShowsSelectFriendForDevices));
        OnPropertyChanged(nameof(HasDeviceRows));
        OnPropertyChanged(nameof(ShowsNoDevicesForFriend));
        OnPropertyChanged(nameof(ShowsUnselectedDeviceHint));
        CommandManager.InvalidateRequerySuggested();
    }

    private static bool TryParseOptionalId(string text, out Guid? id)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            id = null;
            return true;
        }

        if (Guid.TryParse(text.Trim(), out var parsed))
        {
            id = parsed;
            return true;
        }

        id = null;
        return false;
    }
}

public sealed class KeyVaultViewModel : ObservableObject
{
    private readonly IKeyVaultSource? source;
    private KeyVaultSnapshot? snapshot;
    private KeyVaultEntryItem? selectedEntry;
    private KeyVaultEntryEditor? editor;
    private KeyVaultGrantEditor? grantEditor;
    private string statusText = string.Empty;
    private string? notice;
    private bool busy;
    private bool opened;
    private string? usageCursor;
    private string? auditCursor;
    private long currentGeneration;
    private object? currentScope;
    private bool currentSupported;
    private bool currentUsernamesSupported;
    private long capabilityEpoch;
    private CancellationTokenSource? catalogRead;
    private KeyVaultSection section = KeyVaultSection.Website;

    public event Action? EditorRequested;

    public KeyVaultViewModel(IKeyVaultSource? source = null, KeyVaultWebsiteViewModel? websites = null)
    {
        this.source = source;
        Websites = websites ?? new KeyVaultWebsiteViewModel();
        currentGeneration = source?.Generation ?? 0;
        currentScope = source?.ScopeIdentity;
        currentSupported = source?.IsSupported == true;
        currentUsernamesSupported = source?.SupportsUsernames == true;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        NewEntryCommand = new RelayCommand(StartNewEntry, () => IsSupported && !busy && Editor is null);
        EditEntryCommand = new RelayCommand(StartEdit, () => SelectedEntry is not null && !busy && Editor is null);
        RotateEntryCommand = new RelayCommand(StartRotate, () => SelectedEntry is { Status: not KeyVaultStatuses.Revoked } && !busy && Editor is null);
        SaveEntryCommand = new RelayCommand(() => _ = SaveEntryAsync(), () => Editor is { IsSaving: false });
        CancelEditorCommand = new RelayCommand(CloseEditor, () => Editor is { IsSaving: false });
        ApproveEntryCommand = new RelayCommand(() => _ = ApproveAsync(), () => SelectedEntry is { Status: KeyVaultStatuses.PendingApproval } && !busy);
        RevokeEntryCommand = new RelayCommand(() => _ = RevokeAsync(), () => SelectedEntry is { Status: not KeyVaultStatuses.Revoked } && !busy);
        RevokeGrantCommand = new RelayCommand(parameter =>
        {
            if (parameter is KeyVaultGrantItem grant) _ = RevokeGrantAsync(grant);
        });
        RevokeLeaseCommand = new RelayCommand(parameter =>
        {
            if (parameter is KeyVaultUsageItem usage) _ = RevokeLeaseAsync(usage);
        });
        NewGrantCommand = new RelayCommand(StartNewGrant, () => SelectedEntry is { Status: KeyVaultStatuses.Active } && !busy);
        EditGrantCommand = new RelayCommand(parameter =>
        {
            if (parameter is KeyVaultGrantItem grant) StartEditGrant(grant);
        }, parameter => parameter is KeyVaultGrantItem && !busy);
        SaveGrantCommand = new RelayCommand(() => _ = SaveGrantAsync(), () => GrantEditor is { IsSaving: false });
        CancelGrantEditorCommand = new RelayCommand(CloseGrantEditor, () => GrantEditor is { IsSaving: false });
        LoadMoreUsageCommand = new RelayCommand(() => _ = LoadMoreUsageAsync(), () => HasMoreUsage && !busy);
        LoadMoreAuditCommand = new RelayCommand(() => _ = LoadMoreAuditAsync(), () => HasMoreAudit && !busy);
        ObserveLanguage();
    }

    public KeyVaultWebsiteViewModel Websites { get; }

    public bool IsSupported => source?.IsSupported == true;
    public bool IsUnavailable => !IsSupported;
    public string UnavailableText => snapshot?.UnavailableReason ?? Loc.T("KeyVault.Unavailable.Default");

    public ObservableCollection<KeyVaultEntryItem> Entries { get; } = [];
    public ObservableCollection<KeyVaultUsageItem> ActiveSessions { get; } = [];
    public ObservableCollection<KeyVaultUsageItem> Usage { get; } = [];
    public ObservableCollection<KeyVaultAuditItem> Audit { get; } = [];
    public IReadOnlyList<KeyVaultConsumerItem> Consumers => snapshot?.Consumers ?? [];
    public IReadOnlyList<KeyVaultFriendItem> Friends => snapshot?.Friends ?? [];

    public KeyVaultEntryItem? SelectedEntry
    {
        get => selectedEntry;
        set
        {
            if (!SetProperty(ref selectedEntry, value)) return;
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(Grants));
            OnPropertyChanged(nameof(SelectedConsumptionText));
        }
    }

    public bool HasSelection => SelectedEntry is not null;
    public bool HasEntries => Entries.Count > 0;
    public bool HasGrants => Grants.Count > 0;
    public bool HasActiveSessions => ActiveSessions.Count > 0;
    public bool HasUsage => Usage.Count > 0;
    public bool HasAudit => Audit.Count > 0;
    public bool HasMoreUsage => usageCursor is not null;
    public bool HasMoreAudit => auditCursor is not null;
    public IReadOnlyList<KeyVaultGrantItem> Grants => SelectedEntry?.Grants ?? [];
    public string SelectedConsumptionText => SelectedEntry is null
        ? string.Empty
        : SelectedEntry.Consumable
            ? Loc.T("KeyVault.Consumption.AvailableHint")
            : Loc.T("KeyVault.Consumption.NoneHint");

    public KeyVaultEntryEditor? Editor
    {
        get => editor;
        private set
        {
            if (SetProperty(ref editor, value))
            {
                OnPropertyChanged(nameof(IsEditorOpen));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }
    public bool IsEditorOpen => Editor is not null;
    public KeyVaultGrantEditor? GrantEditor
    {
        get => grantEditor;
        private set
        {
            if (SetProperty(ref grantEditor, value))
            {
                OnPropertyChanged(nameof(IsGrantEditorOpen));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }
    public bool IsGrantEditorOpen => GrantEditor is not null;
    public string StatusText
    {
        get => statusText;
        private set
        {
            if (SetProperty(ref statusText, value)) OnPropertyChanged(nameof(HasStatusText));
        }
    }

    public bool HasStatusText => StatusText.Length > 0;

    public KeyVaultSection Section
    {
        get => section;
        set
        {
            if (!SetProperty(ref section, value)) return;
            OnPropertyChanged(nameof(ShowWebsiteSection));
            OnPropertyChanged(nameof(ShowCredentialsSection));
        }
    }

    public bool ShowWebsiteSection => section == KeyVaultSection.Website;
    public bool ShowCredentialsSection => section == KeyVaultSection.Credentials;

    public void SelectSection(KeyVaultSection value) => Section = value;
    public string? Notice { get => notice; private set => SetProperty(ref notice, value); }
    public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);
    public bool IsBusy { get => busy; private set { if (SetProperty(ref busy, value)) CommandManager.InvalidateRequerySuggested(); } }

    public ICommand RefreshCommand { get; }
    public ICommand NewEntryCommand { get; }
    public ICommand EditEntryCommand { get; }
    public ICommand RotateEntryCommand { get; }
    public ICommand SaveEntryCommand { get; }
    public ICommand CancelEditorCommand { get; }
    public ICommand ApproveEntryCommand { get; }
    public ICommand RevokeEntryCommand { get; }
    public ICommand RevokeGrantCommand { get; }
    public ICommand RevokeLeaseCommand { get; }
    public ICommand NewGrantCommand { get; }
    public ICommand EditGrantCommand { get; }
    public ICommand SaveGrantCommand { get; }
    public ICommand CancelGrantEditorCommand { get; }
    public ICommand LoadMoreUsageCommand { get; }
    public ICommand LoadMoreAuditCommand { get; }

    internal void MarkClosed()
    {
        opened = false;
        capabilityEpoch++;
        catalogRead?.Cancel();
        IsBusy = false;
        DiscardEditor();
        GrantEditor = null;
        if (snapshot is not null && Entries.Any(e => e.Username is not null))
        {
            var selectedId = SelectedEntry?.EntryId;
            var masked = Entries.Select(e => e with { Username = null }).ToArray();
            snapshot = snapshot with { Entries = masked };
            for (var i = 0; i < masked.Length; i++) Entries[i] = masked[i];
            SelectedEntry = masked.FirstOrDefault(e => e.EntryId == selectedId);
        }
        Websites.MarkClosed();
    }

    public async Task OpenAsync()
    {
        if (opened) return;
        opened = true;
        await RefreshAsync();
    }

    public void OnConnectionChanged()
    {
        var nextGeneration = source?.Generation ?? 0;
        var nextScope = source?.ScopeIdentity;
        var supported = IsSupported;
        var usernamesSupported = source?.SupportsUsernames == true;
        var supportChanged = supported != currentSupported || usernamesSupported != currentUsernamesSupported;
        currentUsernamesSupported = usernamesSupported;
        currentSupported = supported;
        if (supportChanged) capabilityEpoch++;
        var changed = nextGeneration != currentGeneration || !ReferenceEquals(nextScope, currentScope);
        if (!changed && !supportChanged)
        {
            OnPropertyChanged(nameof(IsSupported));
            OnPropertyChanged(nameof(IsUnavailable));
            // 老 Hub 可只变化网站账号能力，普通凭据代次不变时也要把刷新传到网站页。
            Websites.OnConnectionChanged();
            if (opened && snapshot is null) _ = RefreshAsync();
            return;
        }

        catalogRead?.Cancel();
        currentGeneration = nextGeneration;
        currentScope = nextScope;
        snapshot = null;
        Entries.Clear();
        ActiveSessions.Clear();
        Usage.Clear();
        Audit.Clear();
        usageCursor = null;
        auditCursor = null;
        SelectedEntry = null;
        DiscardEditor();
        GrantEditor = null;
        Notice = null;
        IsBusy = false;
        StatusText = supported ? string.Empty : Loc.T("KeyVault.Unavailable.Default");
        OnPropertyChanged(nameof(IsSupported));
        OnPropertyChanged(nameof(IsUnavailable));
        OnPropertyChanged(nameof(UnavailableText));
        OnPropertyChanged(nameof(Consumers));
        OnPropertyChanged(nameof(Friends));
        OnPropertyChanged(nameof(HasEntries));
        OnPropertyChanged(nameof(HasGrants));
        OnPropertyChanged(nameof(HasActiveSessions));
        OnPropertyChanged(nameof(HasUsage));
        OnPropertyChanged(nameof(HasAudit));
        OnPropertyChanged(nameof(HasMoreUsage));
        OnPropertyChanged(nameof(HasMoreAudit));

        Websites.OnConnectionChanged();
        if (supported && opened) _ = RefreshAsync();
    }

    private readonly record struct ConnectionStamp(long Generation, long CapabilityEpoch);

    private ConnectionStamp CurrentStamp() => new(source?.Generation ?? 0, capabilityEpoch);

    private bool IsCurrent(ConnectionStamp stamp, object? scope) =>
        source is not null && stamp == CurrentStamp() && ReferenceEquals(scope, source.ScopeIdentity);

    internal async Task LoadMoreUsageAsync()
    {
        if (source is null || usageCursor is not { } cursor) return;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        IsBusy = true;
        try
        {
            var page = await source.GetUsageAsync(cursor, CancellationToken.None);
            if (!IsCurrent(generation, scope) || usageCursor != cursor) return;
            foreach (var item in page.Items) Usage.Add(item);
            usageCursor = page.NextCursor;
            OnPropertyChanged(nameof(HasUsage));
            OnPropertyChanged(nameof(HasMoreUsage));
        }
        catch (Exception)
        {
            if (IsCurrent(generation, scope)) Notice = Loc.T("KeyVault.Error.Load");
        }
        finally
        {
            if (IsCurrent(generation, scope)) IsBusy = false;
        }
    }

    internal async Task LoadMoreAuditAsync()
    {
        if (source is null || auditCursor is not { } cursor) return;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        IsBusy = true;
        try
        {
            var page = await source.GetAuditAsync(cursor, CancellationToken.None);
            if (!IsCurrent(generation, scope) || auditCursor != cursor) return;
            foreach (var item in page.Items) Audit.Add(item);
            auditCursor = page.NextCursor;
            OnPropertyChanged(nameof(HasAudit));
            OnPropertyChanged(nameof(HasMoreAudit));
        }
        catch (Exception)
        {
            if (IsCurrent(generation, scope)) Notice = Loc.T("KeyVault.Error.Load");
        }
        finally
        {
            if (IsCurrent(generation, scope)) IsBusy = false;
        }
    }

    public async Task RefreshAsync()
    {
        if (source is null || !source.IsSupported)
        {
            StatusText = Loc.T("KeyVault.Unavailable.Default");
            return;
        }

        catalogRead?.Cancel();
        using var read = new CancellationTokenSource();
        catalogRead = read;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        bool IsLatest() => !read.IsCancellationRequested && IsCurrent(generation, scope);
        IsBusy = true;
        Notice = null;
        try
        {
            var next = await source.GetAsync(read.Token);
            if (!IsLatest()) return;
            Apply(next);
            StatusText = string.Empty;
        }
        catch (Exception)
        {
            if (IsLatest()) Notice = Loc.T("KeyVault.Error.Load");
        }
        finally
        {
            if (catalogRead == read) catalogRead = null;
            if (IsLatest()) IsBusy = false;
        }
    }

    private void Apply(KeyVaultSnapshot next)
    {
        snapshot = next;
        Entries.Clear();
        foreach (var entry in next.Entries) Entries.Add(entry);
        ActiveSessions.Clear();
        foreach (var usage in next.ActiveSessions) ActiveSessions.Add(usage);
        Usage.Clear();
        foreach (var usage in next.Usage) Usage.Add(usage);
        Audit.Clear();
        foreach (var audit in next.Audit) Audit.Add(audit);

        usageCursor = next.UsageCursor;
        auditCursor = next.AuditCursor;
        var previous = SelectedEntry?.EntryId;
        SelectedEntry = previous is { } id
            ? Entries.FirstOrDefault(entry => entry.EntryId == id)
            : Entries.FirstOrDefault();

        OnPropertyChanged(nameof(IsSupported));
        OnPropertyChanged(nameof(IsUnavailable));
        OnPropertyChanged(nameof(UnavailableText));
        OnPropertyChanged(nameof(Consumers));
        OnPropertyChanged(nameof(Friends));
        OnPropertyChanged(nameof(HasEntries));
        OnPropertyChanged(nameof(HasGrants));
        OnPropertyChanged(nameof(HasActiveSessions));
        OnPropertyChanged(nameof(HasUsage));
        OnPropertyChanged(nameof(HasAudit));
        OnPropertyChanged(nameof(HasMoreUsage));
        OnPropertyChanged(nameof(HasMoreAudit));
    }

    private void StartNewEntry()
    {
        if (Editor is not null)
        {
            EditorRequested?.Invoke();
            return;
        }
        GrantEditor = null;
        Editor = new KeyVaultEntryEditor();
        Editor.Reset(null, KeyVaultKinds.Token, rotate: false);
        EditorRequested?.Invoke();
    }

    private void StartEdit()
    {
        if (Editor is not null)
        {
            EditorRequested?.Invoke();
            return;
        }
        if (SelectedEntry is not { } entry) return;
        GrantEditor = null;
        Editor = new KeyVaultEntryEditor();
        Editor.Reset(entry, entry.Kind, rotate: false);
        EditorRequested?.Invoke();
    }

    private void StartRotate()
    {
        if (Editor is not null)
        {
            EditorRequested?.Invoke();
            return;
        }
        if (SelectedEntry is not { } entry) return;
        GrantEditor = null;
        Editor = new KeyVaultEntryEditor();
        Editor.Reset(entry, entry.Kind, rotate: true);
        EditorRequested?.Invoke();
    }

    private void CloseEditor()
    {
        if (Editor is { IsSaving: true }) return;
        DiscardEditor();
    }

    private void DiscardEditor()
    {
        if (Editor is { } editor)
        {
            editor.ClearSensitive();
            Editor = null;
        }
    }

    /// <summary>Drops any unsaved credential input when the page is hidden or the window closes.</summary>
    public void ClearSensitiveDraft()
    {
        DiscardEditor();
        GrantEditor = null;
        Websites.ClearSensitiveDraft();
    }

    private void StartNewGrant()
    {
        if (SelectedEntry is not { Status: KeyVaultStatuses.Active } entry) return;
        DiscardEditor();
        var nextEditor = new KeyVaultGrantEditor();
        nextEditor.Reset(entry.EntryId, entry.Version, grant: null, Friends);
        GrantEditor = nextEditor;
    }

    private void StartEditGrant(KeyVaultGrantItem grant)
    {
        if (SelectedEntry is not { } entry || entry.EntryId != grant.EntryId) return;
        DiscardEditor();
        var nextEditor = new KeyVaultGrantEditor();
        nextEditor.Reset(entry.EntryId, entry.Version, grant, Friends);
        GrantEditor = nextEditor;
    }

    private void CloseGrantEditor()
    {
        if (GrantEditor is { IsSaving: true }) return;
        GrantEditor = null;
    }

    internal async Task SaveGrantAsync()
    {
        if (source is null || GrantEditor is not { } editor || !editor.TryBuildDraft(out var draft)) return;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        editor.IsSaving = true;
        Notice = null;
        try
        {
            await source.SaveGrantAsync(editor.EntryId, editor.GrantId, editor.ExpectedVersion, draft, CancellationToken.None);
            if (!IsCurrent(generation, scope) || !ReferenceEquals(GrantEditor, editor)) return;
            GrantEditor = null;
            await RefreshAsync();
        }
        catch (Exception)
        {
            if (IsCurrent(generation, scope) && ReferenceEquals(GrantEditor, editor))
                editor.Error = Loc.T("KeyVault.Error.SaveGrant");
        }
        finally
        {
            editor.IsSaving = false;
        }
    }

    internal async Task SaveEntryAsync()
    {
        if (source is null || Editor is not { } editor || !editor.TryBuildDraft(out var draft)) return;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        editor.IsSaving = true;
        Notice = null;
        try
        {
            if (editor.IsRotate && editor.EntryId is { } rotateId)
                await source.RotateEntryAsync(rotateId, editor.ExpectedVersion, editor.ExpectedSecretVersion, draft, CancellationToken.None);
            else
                await source.SaveEntryAsync(draft, editor.EntryId, editor.ExpectedVersion, CancellationToken.None);
            if (!IsCurrent(generation, scope) || !ReferenceEquals(Editor, editor)) return;
            editor.ClearSensitive();
            editor.IsSaving = false;
            DiscardEditor();
            await RefreshAsync();
        }
        catch (Exception)
        {
            if (IsCurrent(generation, scope) && ReferenceEquals(Editor, editor))
                editor.Error = Loc.T("KeyVault.Error.Save");
        }
        finally
        {
            editor.IsSaving = false;
        }
    }

    internal async Task ApproveAsync()
    {
        if (source is null || SelectedEntry is not { } entry) return;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        IsBusy = true;
        try
        {
            await source.ApproveEntryAsync(entry.EntryId, entry.Version, CancellationToken.None);
            if (!IsCurrent(generation, scope)) return;
            await RefreshAsync();
        }
        catch (Exception)
        {
            if (IsCurrent(generation, scope)) Notice = Loc.T("KeyVault.Error.Approve");
        }
        finally
        {
            if (IsCurrent(generation, scope)) IsBusy = false;
        }
    }

    internal async Task RevokeAsync()
    {
        if (source is null || SelectedEntry is not { } entry) return;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        IsBusy = true;
        try
        {
            await source.RevokeEntryAsync(entry.EntryId, entry.Version, "user_revoked", CancellationToken.None);
            if (!IsCurrent(generation, scope)) return;
            await RefreshAsync();
        }
        catch (Exception)
        {
            if (IsCurrent(generation, scope)) Notice = Loc.T("KeyVault.Error.Revoke");
        }
        finally
        {
            if (IsCurrent(generation, scope)) IsBusy = false;
        }
    }

    internal async Task RevokeGrantAsync(KeyVaultGrantItem grant)
    {
        if (source is null) return;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        try
        {
            await source.RevokeGrantAsync(grant.EntryId, grant.GrantId, grant.Version, CancellationToken.None);
            if (!IsCurrent(generation, scope)) return;
            await RefreshAsync();
        }
        catch (Exception)
        {
            if (IsCurrent(generation, scope)) Notice = Loc.T("KeyVault.Error.RevokeGrant");
        }
    }

    internal async Task RevokeLeaseAsync(KeyVaultUsageItem usage)
    {
        if (source is null) return;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        try
        {
            await source.RevokeLeaseAsync(usage.UsageId, CancellationToken.None);
            if (!IsCurrent(generation, scope)) return;
            await RefreshAsync();
        }
        catch (Exception)
        {
            if (IsCurrent(generation, scope)) Notice = Loc.T("KeyVault.Error.RevokeLease");
        }
    }
}
