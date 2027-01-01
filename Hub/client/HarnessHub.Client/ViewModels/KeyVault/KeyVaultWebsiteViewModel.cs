using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.KeyVault;

namespace HarnessHub.Client.ViewModels.KeyVault;

/// <summary>Non-wire website account projection. Passwords and cookies never enter this type.</summary>
public sealed record KeyVaultWebsiteAccount(
    Guid AccountId,
    string Label,
    string? UsernameHint,
    string SiteOrigin,
    string Status,
    bool HasPassword,
    int GrantCount,
    DateTimeOffset? LastUsedAt,
    int Version = 0,
    int SecretVersion = 0,
    string? Description = null,
    IReadOnlyList<string>? Purposes = null,
    IReadOnlyList<KeyVaultGrantItem>? Grants = null,
    string? InternalAccountLabel = null)
{
    public bool IsHttpOnly => WebsiteOriginPolicy.IsHttpOrigin(SiteOrigin);
    public bool IsStoreOnlyOrigin => IsHttpOnly || !WebsiteOriginPolicy.TryNormalizeAuthorizedBrowserOrigin(SiteOrigin, out _);
    public string? Username { get; init; }
    public string? DisplayUsername => Username ?? UsernameHint;
    public override string ToString() => $"KeyVaultWebsiteAccount {AccountId}";
    public bool ShowNonActiveStatusBadge => !string.Equals(Status, KeyVaultStatuses.Active, StringComparison.Ordinal);
    public bool IsPendingApproval => string.Equals(Status, KeyVaultStatuses.PendingApproval, StringComparison.Ordinal);
    public bool CanRevoke => !string.Equals(Status, KeyVaultStatuses.Revoked, StringComparison.Ordinal);
    public string DisplayNameWithHint => string.IsNullOrWhiteSpace(DisplayUsername)
        ? Label
        : $"{Label} · {DisplayUsername}";
    public string StatusLabel => Loc.T("KeyVault.Status." + Status);
    public string SecretLabel => HasPassword
        ? Loc.T("KeyVault.Website.PasswordStored")
        : Loc.T("KeyVault.Website.PasswordMissing");
    public string LastUsedLabel => LastUsedAt is { } value
        ? Loc.F("KeyVault.Website.LastUsedFormat", value.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))
        : Loc.T("KeyVault.Website.NeverUsed");
    public string CompactMetadataLine => $"{SecretLabel} · {LastUsedLabel}";
    public string ApproveTooltip => Loc.F("KeyVault.Website.RowApproveTooltip", Label, ActionTargetDetail);
    public string EditTooltip => Loc.F("KeyVault.Website.RowEditTooltip", Label, ActionTargetDetail);
    public string RevokeTooltip => Loc.F("KeyVault.Website.RowRevokeTooltip", Label, ActionTargetDetail);
    public string DeleteTooltip => Loc.F("KeyVault.Website.RowDeleteTooltip", Label, ActionTargetDetail);

    private string ActionTargetDetail => string.IsNullOrWhiteSpace(DisplayUsername) ? SiteOrigin : DisplayUsername;
}

public sealed record KeyVaultWebsiteGroup(
    string SiteDomain,
    IReadOnlyList<string> Origins,
    IReadOnlyList<KeyVaultWebsiteAccount> Accounts)
{
    public string PrimaryOrigin => Origins.FirstOrDefault() ?? SiteDomain;
    public bool IsHttpOnly => WebsiteOriginPolicy.IsHttpOrigin(PrimaryOrigin);

    /// <summary>Normalized origin(s) in this site group; non-default ports stay visible.</summary>
    public string DisplayOrigin => string.Join(" · ", Origins.Select(NormalizeOrigin).Distinct(StringComparer.Ordinal));

    private static string NormalizeOrigin(string origin) =>
        WebsiteOriginPolicy.TryNormalizeWebsiteStorageOrigin(origin, out var normalized, out _)
            ? normalized
            : origin;
}

/// <summary>UI seam for website groups; the shared contract adapter will implement it later.</summary>
public sealed record KeyVaultWebsiteAccountDraft(
    Guid? EntryId,
    int ExpectedVersion,
    string SiteOrigin,
    string? AccountLabel,
    string DisplayName,
    string? Description,
    IReadOnlyList<string> Purposes,
    string? Username,
    string? Password,
    bool ReplaceSecret)
{
    public override string ToString() => "KeyVaultWebsiteAccountDraft (credentials redacted)";
}

public interface IKeyVaultWebsiteSource
{
    bool IsSupported { get; }
    bool SupportsUsernames => false;
    bool SupportsDeviceBindings { get; }
    long Generation { get; }
    object ScopeIdentity { get; }
    Task<IReadOnlyList<KeyVaultWebsiteGroup>> GetAsync(CancellationToken cancellationToken);
    Task SaveAccountAsync(KeyVaultWebsiteAccountDraft draft, CancellationToken cancellationToken);
    Task DeleteAccountAsync(Guid entryId, int expectedVersion, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Deleting website accounts is unavailable.");
    Task RevokeAccountAsync(Guid entryId, int expectedVersion, CancellationToken cancellationToken);
    Task ApproveAccountAsync(Guid entryId, int expectedVersion, CancellationToken cancellationToken);
    Task<IReadOnlyList<KeyVaultFriendItem>> GetFriendsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<KeyVaultDeviceChoiceItem>> GetDevicesAsync(CancellationToken cancellationToken);
    Task SaveGrantAsync(Guid entryId, Guid? grantId, int expectedVersion, KeyVaultGrantDraft draft, CancellationToken cancellationToken);
    Task RevokeGrantAsync(Guid entryId, Guid grantId, int expectedVersion, CancellationToken cancellationToken);
    Task<KeyVaultHistoryPage<KeyVaultUsageItem>> GetUsageAsync(string siteOrigin, Guid? entryId, string? cursor, CancellationToken cancellationToken);
}

public static class KeyVaultWebsiteOrigin
{
    /// <summary>Storage origin normalization for website-account entries (permits http:// and intranet hosts).</summary>
    public static bool TryNormalize(string input, out string origin, out string domain) =>
        WebsiteOriginPolicy.TryNormalizeWebsiteStorageOrigin(input, out origin, out domain);

    /// <summary>Scheme-only HTTPS check for website-account storage (still permits intranet/localhost https://).</summary>
    public static bool TryNormalizeHttps(string input, out string origin, out string domain) =>
        WebsiteOriginPolicy.TryNormalizeHttpsOrigin(input, out origin, out domain);

    /// <summary>Strict public HTTPS check required for Browser Use site authorizations and browser_login grants.</summary>
    public static bool TryNormalizePublicHttps(string input, out string origin) =>
        WebsiteOriginPolicy.TryNormalizeAuthorizedBrowserOrigin(input, out origin);
}

public sealed class KeyVaultWebsiteCredentialRow : ObservableObject
{
    private readonly Action<KeyVaultWebsiteCredentialRow> toggleRemove;
    private readonly Func<bool> canEdit;
    private string username = string.Empty;
    private string password = string.Empty;
    private bool markedForDelete;
    private int displayIndex;
    private bool canRemove;

    internal KeyVaultWebsiteCredentialRow(
        KeyVaultWebsiteAccount? existing,
        int displayIndex,
        Action<KeyVaultWebsiteCredentialRow> toggleRemove,
        Func<bool> canEdit)
    {
        EntryId = existing?.AccountId;
        ExpectedVersion = existing?.Version ?? 0;
        InternalAccountLabel = existing?.InternalAccountLabel;
        ExistingDescription = existing?.Description;
        ExistingPurposes = existing?.Purposes ?? [KeyVaultWebsitePurposes.BrowserLogin];
        UsernameHint = existing?.UsernameHint;
        DisplayUsername = existing?.DisplayUsername;
        HasStoredPassword = existing?.HasPassword ?? false;
        Status = existing?.Status ?? KeyVaultStatuses.Active;
        this.displayIndex = displayIndex;
        this.toggleRemove = toggleRemove;
        this.canEdit = canEdit;
        ToggleRemoveCommand = new RelayCommand(() => this.toggleRemove(this), () => CanRemove && this.canEdit());
        ObserveLanguage(nameof(RowHeader), nameof(ToggleRemoveLabel));
    }

    public Guid? EntryId { get; }
    public int ExpectedVersion { get; }
    internal string? InternalAccountLabel { get; }
    internal string? ExistingDescription { get; }
    internal IReadOnlyList<string> ExistingPurposes { get; }
    public string? UsernameHint { get; }
    public string? DisplayUsername { get; }
    public bool HasStoredPassword { get; }
    public string Status { get; }

    public bool IsExisting => EntryId is not null;
    public bool IsNew => EntryId is null;
    public bool IsEnabledForEditing => !MarkedForDelete;
    public bool ShowPendingDeleteBadge => IsExisting && MarkedForDelete;

    public int DisplayIndex
    {
        get => displayIndex;
        internal set
        {
            if (SetProperty(ref displayIndex, value)) OnPropertyChanged(nameof(RowHeader));
        }
    }

    public string RowHeader => Loc.F("KeyVault.Website.Editor.RowLabel", DisplayIndex);

    public string Username
    {
        get => username;
        set => SetProperty(ref username, value);
    }

    public string Password
    {
        get => password;
        internal set
        {
            if (SetProperty(ref password, value)) OnPropertyChanged(nameof(HasPasswordDraft));
        }
    }

    public bool HasPasswordDraft => password.Length > 0;

    public bool MarkedForDelete
    {
        get => markedForDelete;
        internal set
        {
            if (!SetProperty(ref markedForDelete, value)) return;
            OnPropertyChanged(nameof(IsEnabledForEditing));
            OnPropertyChanged(nameof(ShowPendingDeleteBadge));
            OnPropertyChanged(nameof(ToggleRemoveLabel));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool CanRemove
    {
        get => canRemove;
        internal set
        {
            if (SetProperty(ref canRemove, value)) CommandManager.InvalidateRequerySuggested();
        }
    }

    public string ToggleRemoveLabel => MarkedForDelete
        ? Loc.T("KeyVault.Website.Editor.UndoRemoveCredential")
        : Loc.T("KeyVault.Website.Editor.RemoveCredential");

    public ICommand ToggleRemoveCommand { get; }

    public void ClearSensitive()
    {
        Username = string.Empty;
        Password = string.Empty;
    }

    public override string ToString() => "KeyVaultWebsiteCredentialRow (credentials redacted)";
}

public sealed class KeyVaultWebsiteAccountEditor : ObservableObject
{
    private string siteOrigin = string.Empty;
    private string displayName = string.Empty;
    private string? error;
    private bool isSaving;

    public KeyVaultWebsiteAccountEditor()
    {
        AddCredentialRowCommand = new RelayCommand(AddRow, () => !IsSaving);
        ObserveLanguage(nameof(Title));
    }

    public Guid? EntryId => CredentialRows.FirstOrDefault(row => row.IsExisting)?.EntryId;
    public int ExpectedVersion => CredentialRows.FirstOrDefault(row => row.IsExisting)?.ExpectedVersion ?? 0;

    public string SiteOrigin
    {
        get => siteOrigin;
        set
        {
            if (!SetProperty(ref siteOrigin, value)) return;
            OnPropertyChanged(nameof(IsHttpOrigin));
            OnPropertyChanged(nameof(SiteProtocol));
            OnPropertyChanged(nameof(SiteHost));
        }
    }

    // Keep a single origin for validation and saving. The prefix also accepts complete
    // pasted HTTP(S) origins without treating their protocol as part of the host.
    public IReadOnlyList<string> Protocols { get; } = ["https://", "http://"];
    public string SiteProtocol
    {
        get => IsHttpOrigin ? "http://" : "https://";
        set
        {
            if (Protocols.Contains(value) && value != SiteProtocol) SiteOrigin = value + SiteHost;
        }
    }

    public string SiteHost
    {
        get
        {
            var text = SiteOrigin.TrimStart();
            return text.StartsWith(SiteProtocol, StringComparison.OrdinalIgnoreCase) ? text[SiteProtocol.Length..] : text;
        }
        set
        {
            var text = value.TrimStart();
            SiteOrigin = WebsiteOriginPolicy.IsHttpOrigin(text) || WebsiteOriginPolicy.IsHttpsOrigin(text)
                ? text : SiteProtocol + text;
        }
    }

    public string DisplayName { get => displayName; set => SetProperty(ref displayName, value); }

    /// <summary>Compatibility shim over the first active row; UI binds directly to <see cref="CredentialRows"/>.</summary>
    public string? Username
    {
        get => CredentialRows.FirstOrDefault()?.Username;
        set
        {
            if (CredentialRows.FirstOrDefault() is { } first)
                first.Username = value ?? string.Empty;
        }
    }

    /// <summary>Compatibility shim over the first active row; UI binds directly to <see cref="CredentialRows"/>.</summary>
    public string? Password
    {
        get => CredentialRows.FirstOrDefault()?.Password;
        set
        {
            if (CredentialRows.FirstOrDefault() is { } first)
                first.Password = value ?? string.Empty;
        }
    }

    public ObservableCollection<KeyVaultWebsiteCredentialRow> CredentialRows { get; } = [];
    public ICommand AddCredentialRowCommand { get; }
    public int ActiveRowCount => CredentialRows.Count(row => !row.MarkedForDelete);

    public bool IsHttpOrigin => WebsiteOriginPolicy.IsHttpOrigin(SiteOrigin);
    public string? Error { get => error; set => SetProperty(ref error, value); }
    public bool IsSaving { get => isSaving; set { if (SetProperty(ref isSaving, value)) CommandManager.InvalidateRequerySuggested(); } }
    public string Title => EntryId is null ? Loc.T("KeyVault.Website.Editor.CreateTitle") : Loc.T("KeyVault.Website.Editor.EditTitle");

    public void ClearSensitive()
    {
        foreach (var row in CredentialRows) row.ClearSensitive();
    }

    public void Reset() => Reset([]);

    public void Reset(KeyVaultWebsiteAccount? account) =>
        Reset(account is null ? [] : [account]);

    public void Reset(IReadOnlyList<KeyVaultWebsiteAccount> accounts)
    {
        ClearSensitive();
        CredentialRows.Clear();

        var first = accounts.FirstOrDefault();
        SiteOrigin = first?.SiteOrigin ?? string.Empty;
        DisplayName = first?.Label ?? string.Empty;
        Error = null;

        if (accounts.Count == 0)
        {
            CredentialRows.Add(new KeyVaultWebsiteCredentialRow(null, 1, ToggleRemoveRow, () => !IsSaving));
        }
        else
        {
            var idx = 1;
            foreach (var account in accounts)
                CredentialRows.Add(new KeyVaultWebsiteCredentialRow(account, idx++, ToggleRemoveRow, () => !IsSaving));
        }

        RefreshRowStates();
        OnPropertyChanged(nameof(EntryId));
        OnPropertyChanged(nameof(ExpectedVersion));
        OnPropertyChanged(nameof(Title));
    }

    public void AddRow()
    {
        if (IsSaving) return;
        Error = null;
        CredentialRows.Add(new KeyVaultWebsiteCredentialRow(null, CredentialRows.Count + 1, ToggleRemoveRow, () => !IsSaving));
        RefreshRowStates();
    }

    private void ToggleRemoveRow(KeyVaultWebsiteCredentialRow row)
    {
        if (IsSaving) return;
        Error = null;
        var activeCount = ActiveRowCount;
        if (row.IsNew)
        {
            if (activeCount <= 1)
            {
                Error = Loc.T("KeyVault.Website.Editor.CredentialsAtLeastOne");
                return;
            }

            row.ClearSensitive();
            CredentialRows.Remove(row);
            RefreshRowStates();
            return;
        }

        if (!row.MarkedForDelete && activeCount <= 1)
        {
            Error = Loc.T("KeyVault.Website.Editor.CredentialsAtLeastOne");
            return;
        }

        row.MarkedForDelete = !row.MarkedForDelete;
        if (row.MarkedForDelete) row.ClearSensitive();
        RefreshRowStates();
    }

    private void RefreshRowStates()
    {
        OnPropertyChanged(nameof(ActiveRowCount));
        var activeCount = ActiveRowCount;
        for (var i = 0; i < CredentialRows.Count; i++)
        {
            var row = CredentialRows[i];
            row.DisplayIndex = i + 1;
            row.CanRemove = row.MarkedForDelete || activeCount > 1;
        }
    }

    public bool TryBuildDraft(out KeyVaultWebsiteAccountDraft draft)
    {
        if (!TryBuildOperations(out var upserts, out _) || upserts.Count == 0)
        {
            draft = null!;
            return false;
        }

        draft = upserts[0];
        return true;
    }

    public bool TryBuildOperations(
        out IReadOnlyList<KeyVaultWebsiteAccountDraft> upserts,
        out IReadOnlyList<(Guid EntryId, int ExpectedVersion, string Display)> deletes)
    {
        if (!TryBuildRowOperations(out var upsertPairs, out var deletePairs))
        {
            upserts = [];
            deletes = [];
            return false;
        }

        upserts = upsertPairs.Select(pair => pair.Draft).ToArray();
        deletes = deletePairs.Select(pair => (pair.EntryId, pair.ExpectedVersion, pair.Display)).ToArray();
        return true;
    }

    internal bool TryBuildRowOperations(
        out IReadOnlyList<(KeyVaultWebsiteCredentialRow Row, KeyVaultWebsiteAccountDraft Draft)> upserts,
        out IReadOnlyList<(KeyVaultWebsiteCredentialRow Row, Guid EntryId, int ExpectedVersion, string Display)> deletes)
    {
        upserts = [];
        deletes = [];

        if (!KeyVaultWebsiteOrigin.TryNormalize(SiteOrigin, out var origin, out _))
        {
            Error = Loc.T("KeyVault.Website.Editor.OriginInvalid");
            return false;
        }

        var name = DisplayName.Trim();
        if (name.Length is < 1 or > 100)
        {
            Error = Loc.T("KeyVault.Website.Editor.LabelRequired");
            return false;
        }

        var activeRows = CredentialRows.Where(row => !row.MarkedForDelete).ToArray();
        if (activeRows.Length == 0)
        {
            Error = Loc.T("KeyVault.Website.Editor.CredentialsAtLeastOne");
            return false;
        }

        var builtUpserts = new List<(KeyVaultWebsiteCredentialRow Row, KeyVaultWebsiteAccountDraft Draft)>(activeRows.Length);
        foreach (var row in activeRows)
        {
            var user = row.Username?.Trim() ?? string.Empty;
            var pass = row.Password ?? string.Empty;
            var replace = !string.IsNullOrEmpty(user) || !string.IsNullOrEmpty(pass);

            if (row.IsNew && (!replace || string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass)))
            {
                Error = Loc.T("KeyVault.Website.Editor.CredentialsRequired");
                return false;
            }

            if (replace && (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass)))
            {
                Error = Loc.T("KeyVault.Website.Editor.CredentialsRequired");
                return false;
            }

            var purposes = row.IsExisting && row.ExistingPurposes.Count > 0
                ? row.ExistingPurposes.ToArray()
                : [KeyVaultWebsitePurposes.BrowserLogin];

            var draft = new KeyVaultWebsiteAccountDraft(
                row.EntryId,
                row.ExpectedVersion,
                origin,
                row.IsExisting ? row.InternalAccountLabel : null,
                name,
                row.IsExisting ? row.ExistingDescription : null,
                purposes,
                replace ? user : null,
                replace ? pass : null,
                replace);
            builtUpserts.Add((row, draft));
        }

        var builtDeletes = CredentialRows
            .Where(row => row.MarkedForDelete && row.EntryId is not null)
            .Select(row => (row, row.EntryId!.Value, row.ExpectedVersion, row.UsernameHint ?? name))
            .ToArray();

        Error = null;
        upserts = builtUpserts;
        deletes = builtDeletes;
        return true;
    }

    internal void ApplyPartialCommitResults(
        IEnumerable<KeyVaultWebsiteGroup> latestGroups,
        string targetOrigin,
        HashSet<Guid> priorEntryIds,
        HashSet<KeyVaultWebsiteCredentialRow> committedUpdates,
        IReadOnlyList<KeyVaultWebsiteCredentialRow> committedCreates,
        HashSet<KeyVaultWebsiteCredentialRow> committedDeletes)
    {
        var allAccounts = latestGroups.SelectMany(group => group.Accounts).ToArray();
        var refreshedGroupAccounts = latestGroups
            .Where(group => string.Equals(group.PrimaryOrigin, targetOrigin, StringComparison.OrdinalIgnoreCase))
            .SelectMany(group => group.Accounts)
            .ToArray();

        var freshCreatedAccounts = refreshedGroupAccounts
            .Where(account => !priorEntryIds.Contains(account.AccountId))
            .ToList();
        var createMatchIndex = 0;

        for (var i = CredentialRows.Count - 1; i >= 0; i--)
        {
            if (committedDeletes.Contains(CredentialRows[i]))
            {
                CredentialRows[i].ClearSensitive();
                CredentialRows.RemoveAt(i);
            }
        }

        for (var i = 0; i < CredentialRows.Count; i++)
        {
            var row = CredentialRows[i];
            if (committedUpdates.Contains(row) && row.EntryId is { } existingId)
            {
                var refreshed = allAccounts.FirstOrDefault(account => account.AccountId == existingId);
                row.ClearSensitive();
                if (refreshed is not null)
                {
                    CredentialRows[i] = new KeyVaultWebsiteCredentialRow(refreshed, i + 1, ToggleRemoveRow, () => !IsSaving);
                }
                else
                {
                    CredentialRows.RemoveAt(i);
                    i--;
                }
            }
        }

        foreach (var createdRow in committedCreates)
        {
            var index = CredentialRows.IndexOf(createdRow);
            if (index < 0) continue;

            KeyVaultWebsiteAccount? matchedAccount = null;
            if (createMatchIndex < freshCreatedAccounts.Count)
            {
                matchedAccount = freshCreatedAccounts[createMatchIndex++];
            }

            createdRow.ClearSensitive();
            if (matchedAccount is not null)
            {
                CredentialRows[index] = new KeyVaultWebsiteCredentialRow(matchedAccount, index + 1, ToggleRemoveRow, () => !IsSaving);
            }
            else if (CredentialRows.Count(row => !object.ReferenceEquals(row, createdRow) && !row.MarkedForDelete) >= 1)
            {
                CredentialRows.RemoveAt(index);
            }
        }

        RefreshRowStates();
        OnPropertyChanged(nameof(EntryId));
        OnPropertyChanged(nameof(ExpectedVersion));
        OnPropertyChanged(nameof(Title));
    }
}

public sealed class KeyVaultWebsiteViewModel : ObservableObject
{
    private readonly IKeyVaultWebsiteSource? source;
    private KeyVaultWebsiteGroup? selectedGroup;
    private KeyVaultWebsiteAccount? selectedAccount;
    private string? pendingFocusSiteOrigin;
    private string? pendingFocusAccountLabel;
    private string statusText = string.Empty;
    private bool busy;
    private bool opened;
    private KeyVaultWebsiteAccountEditor? accountEditor;
    private long currentGeneration;
    private object? currentScope;
    private bool currentSupported;
    private bool currentUsernamesSupported;
    private bool currentDeviceBindingsSupported;
    private long capabilityEpoch;
    private CancellationTokenSource? catalogRead;

    public event Action? EditorRequested;

    public KeyVaultWebsiteViewModel(IKeyVaultWebsiteSource? source = null)
    {
        this.source = source;
        currentGeneration = source?.Generation ?? 0;
        currentScope = source?.ScopeIdentity;
        currentSupported = source?.IsSupported == true;
        currentUsernamesSupported = source?.SupportsUsernames == true;
        currentDeviceBindingsSupported = source?.SupportsDeviceBindings == true;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        NewAccountCommand = new RelayCommand(StartNewAccount, () => IsSupported && !busy && AccountEditor is null);
        EditAccountCommand = new RelayCommand(parameter =>
        {
            if (ResolveTargetAccount(parameter) is { } account) StartEditAccount(account);
        }, parameter => ResolveTargetAccount(parameter) is not null && !busy && AccountEditor is null);
        SaveAccountCommand = new RelayCommand(() => _ = SaveAccountAsync(), () => AccountEditor is { IsSaving: false });
        CancelAccountCommand = new RelayCommand(CloseAccountEditor, () => AccountEditor is { IsSaving: false });
        DeleteAccountCommand = new RelayCommand(parameter =>
        {
            if (ResolveTargetAccount(parameter) is { } account) _ = DeleteAccountAsync(account);
        }, parameter => ResolveTargetAccount(parameter) is not null && !busy);
        RevokeAccountCommand = new RelayCommand(parameter =>
        {
            if (ResolveTargetAccount(parameter) is { } account) _ = RevokeAccountAsync(account);
        }, parameter => ResolveTargetAccount(parameter) is { CanRevoke: true } && !busy);
        ApproveAccountCommand = new RelayCommand(parameter =>
        {
            if (ResolveTargetAccount(parameter) is { IsPendingApproval: true } account) _ = ApproveAccountAsync(account);
        }, parameter => ResolveTargetAccount(parameter) is { IsPendingApproval: true } && !busy);
        ObserveLanguage<KeyVaultWebsiteViewModel>(static self =>
        {
            self.RefreshLocalizedGroups();
            self.OnPropertyChanged(nameof(UnavailableText));
            self.OnPropertyChanged(nameof(SelectedDeviceBindingsSummary));
        });
    }

    public Func<ConfirmRequest, Task<bool>>? ConfirmDelete { get; set; }

    public bool IsSupported => source?.IsSupported == true;
    public bool IsUnavailable => !IsSupported;
    public bool SupportsDeviceBindings => source?.SupportsDeviceBindings == true;
    public bool ShowsLoginNotConnected => IsSupported && !SupportsDeviceBindings;
    public bool ShowsDeviceBindingSummary => IsSupported && SupportsDeviceBindings && HasSelection && SelectedAccount is { IsHttpOnly: false };
    public string SelectedDeviceBindingsSummary => BuildDeviceBindingsSummary(SelectedAccount);
    public string UnavailableText => Loc.T("KeyVault.Website.Unavailable");
    public ObservableCollection<KeyVaultWebsiteGroup> Groups { get; } = [];

    public KeyVaultWebsiteGroup? SelectedGroup
    {
        get => selectedGroup;
        set
        {
            if (!SetProperty(ref selectedGroup, value)) return;
            SelectedAccount = value?.Accounts.FirstOrDefault();
            OnPropertyChanged(nameof(HasAccounts));
        }
    }

    public KeyVaultWebsiteAccount? SelectedAccount
    {
        get => selectedAccount;
        set
        {
            if (!SetProperty(ref selectedAccount, value)) return;
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(ShowsDeviceBindingSummary));
            OnPropertyChanged(nameof(SelectedDeviceBindingsSummary));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public void FocusSiteOrigin(string? siteOrigin)
    {
        pendingFocusAccountLabel = null;
        pendingFocusSiteOrigin = string.IsNullOrWhiteSpace(siteOrigin) ? null : siteOrigin.Trim();
        if (!opened || busy) return;
        if (pendingFocusSiteOrigin is not null && Groups.Count > 0)
            _ = ApplyFocusSiteOrigin(pendingFocusSiteOrigin);
        StatusText = string.Empty;
        pendingFocusSiteOrigin = null;
    }

    public void FocusAccountLabel(string? accountLabel)
    {
        pendingFocusSiteOrigin = null;
        pendingFocusAccountLabel = string.IsNullOrWhiteSpace(accountLabel) ? null : accountLabel.Trim();
        if (pendingFocusAccountLabel is null || !opened || busy) return;
        _ = TryFocusAccountLabel(pendingFocusAccountLabel, out var notice);
        StatusText = notice ?? string.Empty;
        pendingFocusAccountLabel = null;
    }

    public bool HasGroups => Groups.Count > 0;
    public bool ShowsEmptyState => !IsUnavailable && Groups.Count == 0;
    public bool HasAccounts => SelectedGroup is { Accounts.Count: > 0 };
    public bool HasSelection => SelectedAccount is not null;
    public string StatusText
    {
        get => statusText;
        private set
        {
            if (SetProperty(ref statusText, value)) OnPropertyChanged(nameof(HasStatusText));
        }
    }

    public bool HasStatusText => StatusText.Length > 0;
    public bool IsBusy { get => busy; private set { if (SetProperty(ref busy, value)) CommandManager.InvalidateRequerySuggested(); } }

    public ICommand RefreshCommand { get; }
    public ICommand NewAccountCommand { get; }
    public ICommand EditAccountCommand { get; }
    public ICommand SaveAccountCommand { get; }
    public ICommand CancelAccountCommand { get; }
    public ICommand DeleteAccountCommand { get; }
    public ICommand RevokeAccountCommand { get; }
    public ICommand ApproveAccountCommand { get; }

    public KeyVaultWebsiteAccountEditor? AccountEditor
    {
        get => accountEditor;
        private set
        {
            if (SetProperty(ref accountEditor, value))
            {
                OnPropertyChanged(nameof(IsAccountEditorOpen));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsAccountEditorOpen => AccountEditor is not null;

    internal void MarkClosed()
    {
        opened = false;
        capabilityEpoch++;
        catalogRead?.Cancel();
        IsBusy = false;
        ClearSensitiveDraft();
        // Keep the masked catalog and selection for reopening, never the optional full names.
        var selectedId = SelectedAccount?.AccountId;
        for (var i = 0; i < Groups.Count; i++)
        {
            var group = Groups[i];
            if (!group.Accounts.Any(account => account.Username is not null)) continue;
            var masked = group with { Accounts = group.Accounts.Select(a => a with { Username = null }).ToArray() };
            Groups[i] = masked;
            if (SelectedGroup != group) continue;
            SelectedGroup = masked;
            SelectedAccount = masked.Accounts.FirstOrDefault(a => a.AccountId == selectedId);
        }
    }

    public async Task OpenAsync()
    {
        if (opened) return;
        opened = true;
        await RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (source is null || !source.IsSupported)
        {
            StatusText = string.Empty;
            return;
        }

        catalogRead?.Cancel();
        using var read = new CancellationTokenSource();
        catalogRead = read;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        bool IsLatest() => !read.IsCancellationRequested && IsCurrent(generation, scope);
        IsBusy = true;
        try
        {
            var groups = await source.GetAsync(read.Token);
            if (!IsLatest()) return;
            var focusOrigin = pendingFocusSiteOrigin;
            var focusLabel = pendingFocusAccountLabel;
            pendingFocusSiteOrigin = null;
            pendingFocusAccountLabel = null;
            string? focusNotice = null;
            var previousOrigin = SelectedGroup?.PrimaryOrigin;
            var previousDomain = SelectedGroup?.SiteDomain;
            var previousAccountId = SelectedAccount?.AccountId;
            Groups.Clear();
            foreach (var group in groups) Groups.Add(group);
            if (!ApplyFocusSiteOrigin(focusOrigin)
                && !TryFocusAccountLabel(focusLabel, out focusNotice))
            {
                var nextGroup = previousOrigin is not null
                    ? Groups.FirstOrDefault(group => string.Equals(group.PrimaryOrigin, previousOrigin, StringComparison.OrdinalIgnoreCase))
                    : null;
                nextGroup ??= previousDomain is not null
                    ? Groups.FirstOrDefault(group => string.Equals(group.SiteDomain, previousDomain, StringComparison.OrdinalIgnoreCase))
                    : null;
                nextGroup ??= Groups.FirstOrDefault();
                SelectedGroup = nextGroup;
                if (previousAccountId is { } accountId && nextGroup is not null
                    && nextGroup.Accounts.FirstOrDefault(account => account.AccountId == accountId) is { } matchedAccount)
                {
                    SelectedAccount = matchedAccount;
                }
            }
            OnPropertyChanged(nameof(ShowsDeviceBindingSummary));
            OnPropertyChanged(nameof(SelectedDeviceBindingsSummary));
            CommandManager.InvalidateRequerySuggested();
            StatusText = focusNotice ?? string.Empty;
            OnPropertyChanged(nameof(HasGroups));
            OnPropertyChanged(nameof(ShowsEmptyState));
        }
        catch (Exception)
        {
            if (IsLatest()) StatusText = Loc.T("KeyVault.Website.LoadFailed");
        }
        finally
        {
            if (catalogRead == read) catalogRead = null;
            if (IsLatest()) IsBusy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public void OnConnectionChanged()
    {
        var nextGeneration = source?.Generation ?? 0;
        var nextScope = source?.ScopeIdentity;
        var supported = IsSupported;
        var usernamesSupported = source?.SupportsUsernames == true;
        var supportChanged = supported != currentSupported || usernamesSupported != currentUsernamesSupported;
        currentUsernamesSupported = usernamesSupported;
        var deviceSupported = SupportsDeviceBindings;
        var deviceSupportChanged = deviceSupported != currentDeviceBindingsSupported;
        currentSupported = supported;
        currentDeviceBindingsSupported = deviceSupported;
        if (supportChanged || deviceSupportChanged) capabilityEpoch++;
        var changed = nextGeneration != currentGeneration || !ReferenceEquals(nextScope, currentScope);
        if (!changed && !supportChanged && !deviceSupportChanged)
        {
            OnPropertyChanged(nameof(IsSupported));
            OnPropertyChanged(nameof(IsUnavailable));
            OnPropertyChanged(nameof(SupportsDeviceBindings));
            OnPropertyChanged(nameof(ShowsLoginNotConnected));
            OnPropertyChanged(nameof(ShowsDeviceBindingSummary));
            OnPropertyChanged(nameof(SelectedDeviceBindingsSummary));
            if (opened && Groups.Count == 0) _ = RefreshAsync();
            return;
        }

        catalogRead?.Cancel();
        currentGeneration = nextGeneration;
        currentScope = nextScope;
        pendingFocusSiteOrigin = null;
        pendingFocusAccountLabel = null;
        IsBusy = false;
        ClearSensitiveDraft();
        Groups.Clear();
        SelectedGroup = null;
        SelectedAccount = null;
        StatusText = string.Empty;
        OnPropertyChanged(nameof(IsSupported));
        OnPropertyChanged(nameof(IsUnavailable));
        OnPropertyChanged(nameof(SupportsDeviceBindings));
        OnPropertyChanged(nameof(ShowsLoginNotConnected));
        OnPropertyChanged(nameof(HasGroups));
        OnPropertyChanged(nameof(ShowsEmptyState));
        OnPropertyChanged(nameof(HasAccounts));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(ShowsDeviceBindingSummary));
        OnPropertyChanged(nameof(SelectedDeviceBindingsSummary));
        if (IsSupported && opened) _ = RefreshAsync();
    }

    public void ClearSensitiveDraft()
    {
        if (AccountEditor is { } editor)
        {
            editor.ClearSensitive();
            AccountEditor = null;
        }
    }

    private void StartNewAccount()
    {
        if (AccountEditor is not null)
        {
            EditorRequested?.Invoke();
            return;
        }
        AccountEditor = new KeyVaultWebsiteAccountEditor();
        AccountEditor.Reset();
        EditorRequested?.Invoke();
    }

    private void StartEditAccount(KeyVaultWebsiteAccount account)
    {
        if (AccountEditor is not null)
        {
            EditorRequested?.Invoke();
            return;
        }
        var ownerGroup = FindOwnerGroup(account);
        if (ownerGroup is not null)
        {
            SelectedGroup = ownerGroup;
            SelectedAccount = account;
        }
        var siblings = ownerGroup?.Accounts
            .Where(item => string.Equals(item.Label, account.Label, StringComparison.Ordinal))
            .ToList() ?? [];
        if (siblings.All(item => item.AccountId != account.AccountId))
            siblings.Insert(0, account);
        AccountEditor = new KeyVaultWebsiteAccountEditor();
        AccountEditor.Reset(siblings);
        EditorRequested?.Invoke();
    }

    private void CloseAccountEditor()
    {
        if (AccountEditor is { IsSaving: true }) return;
        AccountEditor?.ClearSensitive();
        AccountEditor = null;
    }

    internal async Task SaveAccountAsync()
    {
        if (source is null || AccountEditor is not { } editor || !editor.TryBuildRowOperations(out var upserts, out var deletes))
            return;

        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        var priorEntryIds = Groups
            .SelectMany(group => group.Accounts)
            .Select(account => account.AccountId)
            .ToHashSet();
        var targetOrigin = upserts[0].Draft.SiteOrigin;
        var committedUpdates = new HashSet<KeyVaultWebsiteCredentialRow>();
        var committedCreates = new List<KeyVaultWebsiteCredentialRow>();
        var committedDeletes = new HashSet<KeyVaultWebsiteCredentialRow>();

        editor.IsSaving = true;
        var anyCommitted = false;
        try
        {
            foreach (var pair in upserts.Where(item => item.Draft.EntryId is not null))
            {
                await source.SaveAccountAsync(pair.Draft, CancellationToken.None);
                anyCommitted = true;
                committedUpdates.Add(pair.Row);
                if (!IsCurrent(generation, scope) || !ReferenceEquals(AccountEditor, editor)) return;
            }

            foreach (var pair in upserts.Where(item => item.Draft.EntryId is null))
            {
                await source.SaveAccountAsync(pair.Draft, CancellationToken.None);
                anyCommitted = true;
                committedCreates.Add(pair.Row);
                if (!IsCurrent(generation, scope) || !ReferenceEquals(AccountEditor, editor)) return;
            }

            foreach (var deleteTarget in deletes)
            {
                await source.DeleteAccountAsync(deleteTarget.EntryId, deleteTarget.ExpectedVersion, CancellationToken.None);
                anyCommitted = true;
                committedDeletes.Add(deleteTarget.Row);
                if (!IsCurrent(generation, scope) || !ReferenceEquals(AccountEditor, editor)) return;
            }

            pendingFocusSiteOrigin = targetOrigin;
            pendingFocusAccountLabel = null;
            editor.ClearSensitive();
            editor.IsSaving = false;
            AccountEditor = null;
            await RefreshAsync();
        }
        catch (Exception exception)
        {
            var detail = UiError.From(exception).Message;
            if (anyCommitted && IsCurrent(generation, scope))
            {
                pendingFocusSiteOrigin = targetOrigin;
                pendingFocusAccountLabel = null;
                try
                {
                    await RefreshAsync();
                }
                catch
                {
                    // Keep editor open with best-known committed state if refresh itself fails.
                }
            }

            if (IsCurrent(generation, scope) && ReferenceEquals(AccountEditor, editor))
            {
                editor.IsSaving = false;
                if (anyCommitted)
                {
                    editor.ApplyPartialCommitResults(
                        Groups,
                        targetOrigin,
                        priorEntryIds,
                        committedUpdates,
                        committedCreates,
                        committedDeletes);
                    editor.Error = Loc.F("KeyVault.Website.Editor.PartialSaveFailed", detail);
                }
                else
                {
                    editor.Error = string.IsNullOrWhiteSpace(detail)
                        ? Loc.T("KeyVault.Website.Editor.SaveFailed")
                        : detail;
                }
            }
        }
        finally
        {
            editor.IsSaving = false;
        }
    }

    internal async Task DeleteAccountAsync(KeyVaultWebsiteAccount? target = null)
    {
        if (source is null || (target ?? SelectedAccount) is not { } account || IsBusy) return;
        if (FindOwnerGroup(account) is { } ownerGroup)
        {
            SelectedGroup = ownerGroup;
            SelectedAccount = account;
        }
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;

        if (ConfirmDelete is { } confirm)
        {
            var body = string.IsNullOrWhiteSpace(account.DisplayUsername)
                ? Loc.F("KeyVault.Website.DeleteConfirmBody", account.Label, account.SiteOrigin)
                : Loc.F("KeyVault.Website.DeleteConfirmBodyWithUser", account.Label, account.DisplayUsername, account.SiteOrigin);
            var confirmed = await confirm(new ConfirmRequest(
                Loc.T("KeyVault.Website.DeleteConfirmTitle"),
                body,
                Loc.T("KeyVault.Website.Delete"),
                async () =>
                {
                    if (!IsCurrent(generation, scope)) return Loc.T("KeyVault.Website.DeleteFailed");
                    try
                    {
                        await source.DeleteAccountAsync(account.AccountId, account.Version, CancellationToken.None);
                        return null;
                    }
                    catch (Exception exception)
                    {
                        return UiError.From(exception).Message;
                    }
                }));
            if (!confirmed || !IsCurrent(generation, scope)) return;
            await RefreshAsync();
            return;
        }

        IsBusy = true;
        try
        {
            await source.DeleteAccountAsync(account.AccountId, account.Version, CancellationToken.None);
            if (!IsCurrent(generation, scope)) return;
            await RefreshAsync();
        }
        catch (Exception)
        {
            if (IsCurrent(generation, scope)) StatusText = Loc.T("KeyVault.Website.DeleteFailed");
        }
        finally
        {
            if (IsCurrent(generation, scope)) IsBusy = false;
        }
    }

    internal async Task ApproveAccountAsync(KeyVaultWebsiteAccount? target = null)
    {
        if (source is null || (target ?? SelectedAccount) is not { } account) return;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        IsBusy = true;
        try
        {
            await source.ApproveAccountAsync(account.AccountId, account.Version, CancellationToken.None);
            if (!IsCurrent(generation, scope)) return;
            await RefreshAsync();
        }
        catch (Exception)
        {
            if (IsCurrent(generation, scope)) StatusText = Loc.T("KeyVault.Website.LoadFailed");
        }
        finally
        {
            if (IsCurrent(generation, scope)) IsBusy = false;
        }
    }

    internal async Task RevokeAccountAsync(KeyVaultWebsiteAccount? target = null)
    {
        if (source is null || (target ?? SelectedAccount) is not { } account) return;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        IsBusy = true;
        try
        {
            await source.RevokeAccountAsync(account.AccountId, account.Version, CancellationToken.None);
            if (!IsCurrent(generation, scope)) return;
            await RefreshAsync();
        }
        catch (Exception)
        {
            if (IsCurrent(generation, scope)) StatusText = Loc.T("KeyVault.Website.LoadFailed");
        }
        finally
        {
            if (IsCurrent(generation, scope)) IsBusy = false;
        }
    }

    private KeyVaultWebsiteAccount? ResolveTargetAccount(object? parameter) =>
        parameter as KeyVaultWebsiteAccount ?? SelectedAccount;

    private KeyVaultWebsiteGroup? FindOwnerGroup(KeyVaultWebsiteAccount account) =>
        Groups.FirstOrDefault(group => group.Accounts.Any(item => item.AccountId == account.AccountId))
        ?? Groups.FirstOrDefault(group => string.Equals(group.PrimaryOrigin, account.SiteOrigin, StringComparison.OrdinalIgnoreCase));

    private void RefreshLocalizedGroups()
    {
        if (Groups.Count == 0) return;
        var selectedAccountId = SelectedAccount?.AccountId;
        var selectedOrigin = SelectedGroup?.PrimaryOrigin;
        for (var i = 0; i < Groups.Count; i++)
        {
            Groups[i] = Groups[i] with { };
        }
        if (selectedOrigin is not null)
        {
            var matchedGroup = Groups.FirstOrDefault(g => string.Equals(g.PrimaryOrigin, selectedOrigin, StringComparison.OrdinalIgnoreCase));
            if (matchedGroup is not null)
            {
                selectedGroup = matchedGroup;
                if (selectedAccountId is { } id)
                    selectedAccount = matchedGroup.Accounts.FirstOrDefault(a => a.AccountId == id) ?? selectedAccount;
            }
        }
    }

    private readonly record struct ConnectionStamp(long Generation, long CapabilityEpoch);

    private ConnectionStamp CurrentStamp() => new(source?.Generation ?? 0, capabilityEpoch);

    private bool IsCurrent(ConnectionStamp stamp, object? scope) =>
        source is not null && stamp == CurrentStamp() && ReferenceEquals(scope, source.ScopeIdentity);

    private bool ApplyFocusSiteOrigin(string? siteOrigin)
    {
        if (!TryParseSiteTarget(siteOrigin, out var targetOrigin, out var targetDomain)) return false;

        foreach (var group in Groups)
        {
            if (group.Accounts.FirstOrDefault(account =>
                    string.Equals(account.SiteOrigin, targetOrigin, StringComparison.OrdinalIgnoreCase)) is { } exactAccount)
            {
                SelectedGroup = group;
                SelectedAccount = exactAccount;
                return true;
            }
        }

        if (Groups.FirstOrDefault(group =>
                string.Equals(group.PrimaryOrigin, targetOrigin, StringComparison.OrdinalIgnoreCase)) is { } originGroup)
        {
            SelectedGroup = originGroup;
            return true;
        }

        if (Groups.FirstOrDefault(group =>
                string.Equals(group.SiteDomain, targetDomain, StringComparison.OrdinalIgnoreCase)) is { } matchedGroup)
        {
            SelectedGroup = matchedGroup;
            return true;
        }

        return false;
    }

    private bool TryFocusAccountLabel(string? accountLabel, out string? notice)
    {
        if (string.IsNullOrWhiteSpace(accountLabel))
        {
            notice = null;
            return false;
        }

        var target = accountLabel.Trim();
        var exactMatches = new List<(KeyVaultWebsiteGroup Group, KeyVaultWebsiteAccount Account)>();
        var caseInsensitiveMatches = new List<(KeyVaultWebsiteGroup Group, KeyVaultWebsiteAccount Account)>();
        foreach (var group in Groups)
        {
            foreach (var account in group.Accounts)
            {
                var candidates = new[] { account.Label?.Trim(), account.InternalAccountLabel?.Trim() };
                if (candidates.Any(c => !string.IsNullOrEmpty(c) && string.Equals(c, target, StringComparison.Ordinal)))
                    exactMatches.Add((group, account));
                else if (candidates.Any(c => !string.IsNullOrEmpty(c) && string.Equals(c, target, StringComparison.OrdinalIgnoreCase)))
                    caseInsensitiveMatches.Add((group, account));
            }
        }

        var matches = exactMatches.Count > 0 ? exactMatches : caseInsensitiveMatches;
        if (matches.Count == 1)
        {
            SelectedGroup = matches[0].Group;
            SelectedAccount = matches[0].Account;
            notice = null;
            return true;
        }

        notice = matches.Count > 1
            ? Loc.F("KeyVault.Website.ShortcutAmbiguous", target)
            : Loc.F("KeyVault.Website.ShortcutNotFound", target);
        return false;
    }

    private static bool TryParseSiteTarget(string? siteOrigin, out string origin, out string domain)
    {
        if (!string.IsNullOrWhiteSpace(siteOrigin))
        {
            if (KeyVaultWebsiteOrigin.TryNormalize(siteOrigin, out origin, out domain)) return true;

            if (Uri.TryCreate(siteOrigin.Trim(), UriKind.Absolute, out var uri)
                && !string.IsNullOrWhiteSpace(uri.Host))
            {
                origin = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
                domain = uri.Host.ToLowerInvariant();
                return true;
            }
        }

        origin = string.Empty;
        domain = string.Empty;
        return false;
    }

    private static string BuildDeviceBindingsSummary(KeyVaultWebsiteAccount? account)
    {
        if (account is null) return string.Empty;

        var activeGrants = (account.Grants ?? [])
            .Where(static grant =>
                string.Equals(grant.Status, KeyVaultStatuses.Active, StringComparison.OrdinalIgnoreCase)
                && (grant.ExpiresAt is null || grant.ExpiresAt > DateTimeOffset.UtcNow))
            .ToList();

        if (activeGrants.Count == 0)
            return Loc.T("KeyVault.Website.DevicesSummaryNoGrants");

        var seen = new HashSet<Guid>();
        var namedWithoutIdCount = 0;
        foreach (var grant in activeGrants)
        {
            foreach (var device in grant.DeviceBindings ?? [])
            {
                if (device.ConnectorId == Guid.Empty)
                {
                    if (!string.IsNullOrWhiteSpace(device.DisplayName)) namedWithoutIdCount++;
                    continue;
                }
                seen.Add(device.ConnectorId);
            }
        }

        var boundCount = seen.Count + namedWithoutIdCount;
        return boundCount > 0
            ? Loc.F("KeyVault.Website.DevicesSummaryBound", boundCount)
            : Loc.F("KeyVault.Website.DevicesSummaryUnbound", activeGrants.Count);
    }
}
