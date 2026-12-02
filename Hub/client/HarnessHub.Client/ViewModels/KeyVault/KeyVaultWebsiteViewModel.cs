using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;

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
    IReadOnlyList<KeyVaultGrantItem>? Grants = null)
{
    public string StatusLabel => Loc.T("KeyVault.Status." + Status);
    public string SecretLabel => HasPassword
        ? Loc.T("KeyVault.Website.PasswordStored")
        : Loc.T("KeyVault.Website.PasswordMissing");
    public string LastUsedLabel => LastUsedAt is { } value
        ? Loc.F("KeyVault.Website.LastUsedFormat", value.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))
        : Loc.T("KeyVault.Website.NeverUsed");
}

public sealed record KeyVaultWebsiteGroup(
    string SiteDomain,
    IReadOnlyList<string> Origins,
    IReadOnlyList<KeyVaultWebsiteAccount> Accounts)
{
    /// <summary>All normalized HTTPS origins in this domain group; non-default ports stay visible.</summary>
    public string DisplayOrigin => string.Join(" · ", Origins.Select(NormalizeOrigin).Distinct(StringComparer.Ordinal));

    public string CountLabel => Loc.F("KeyVault.Website.AccountCount", Accounts.Count);

    private static string NormalizeOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            ? uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)
            : origin;
}

/// <summary>UI seam for website groups; the shared contract adapter will implement it later.</summary>
public sealed record KeyVaultWebsiteAccountDraft(
    Guid? EntryId,
    int ExpectedVersion,
    string SiteOrigin,
    string AccountLabel,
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
    bool SupportsDeviceBindings { get; }
    long Generation { get; }
    object ScopeIdentity { get; }
    Task<IReadOnlyList<KeyVaultWebsiteGroup>> GetAsync(CancellationToken cancellationToken);
    Task SaveAccountAsync(KeyVaultWebsiteAccountDraft draft, CancellationToken cancellationToken);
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
    public static bool TryNormalize(string input, out string origin, out string domain)
    {
        origin = string.Empty;
        domain = string.Empty;
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.HostNameType is not UriHostNameType.Dns
            || uri.UserInfo.Length > 0
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0
            || uri.AbsolutePath != "/"
            || uri.Host.Contains('*')
            || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        domain = uri.Host.ToLowerInvariant();
        origin = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        return origin.Length <= 270 && domain.Length <= 253;
    }
}

public sealed class KeyVaultWebsiteAccountEditor : ObservableObject
{
    private string siteOrigin = string.Empty;
    private string accountLabel = string.Empty;
    private string displayName = string.Empty;
    private string? description;
    private string purposesText = "browser_login";
    private string? username;
    private string? password;
    private string? error;
    private bool isSaving;
    private IReadOnlyList<string> allowedPurposes = ["browser_login"];

    public Guid? EntryId { get; private set; }
    public int ExpectedVersion { get; private set; }

    public string SiteOrigin { get => siteOrigin; set => SetProperty(ref siteOrigin, value); }
    public string AccountLabel { get => accountLabel; set => SetProperty(ref accountLabel, value); }
    public string DisplayName { get => displayName; set => SetProperty(ref displayName, value); }
    public string? Description { get => description; set => SetProperty(ref description, value); }
    public string PurposesText { get => purposesText; set => SetProperty(ref purposesText, value); }
    public string? Username { get => username; set => SetProperty(ref username, value); }
    public string? Password { get => password; set => SetProperty(ref password, value); }
    public string? Error { get => error; set => SetProperty(ref error, value); }
    public bool IsSaving { get => isSaving; set { if (SetProperty(ref isSaving, value)) CommandManager.InvalidateRequerySuggested(); } }
    public string Title => EntryId is null ? Loc.T("KeyVault.Website.Editor.CreateTitle") : Loc.T("KeyVault.Website.Editor.EditTitle");

    public void ClearSensitive()
    {
        Username = null;
        Password = null;
    }

    public void Reset(KeyVaultWebsiteAccount? account)
    {
        EntryId = account?.AccountId;
        ExpectedVersion = account?.Version ?? 0;
        SiteOrigin = account?.SiteOrigin ?? string.Empty;
        AccountLabel = account?.Label ?? string.Empty;
        DisplayName = account?.Label ?? string.Empty;
        Description = account?.Description;
        PurposesText = account is { Purposes.Count: > 0 } ? string.Join(", ", account.Purposes) : "browser_login";
        allowedPurposes = account?.Purposes ?? ["browser_login"];
        Username = null;
        Password = null;
        Error = null;
        OnPropertyChanged(nameof(Title));
    }

    public bool TryBuildDraft(out KeyVaultWebsiteAccountDraft draft)
    {
        if (!KeyVaultWebsiteOrigin.TryNormalize(SiteOrigin, out var origin, out _))
        {
            Error = Loc.T("KeyVault.Website.Editor.OriginInvalid");
            draft = null!;
            return false;
        }

        var label = AccountLabel.Trim();
        var name = DisplayName.Trim();
        if (label.Length is < 1 or > 120 || name.Length is < 1 or > 100)
        {
            Error = Loc.T("KeyVault.Website.Editor.LabelRequired");
            draft = null!;
            return false;
        }

        // 新建使用固定默认用途；编辑保留原有用途，避免元数据修改意外改变授权范围。
        var purposes = EntryId is null ? new[] { "browser_login" } : allowedPurposes.ToArray();

        var replace = !string.IsNullOrEmpty(Username) || !string.IsNullOrEmpty(Password);
        if (EntryId is null && (!replace || string.IsNullOrEmpty(Username) || string.IsNullOrEmpty(Password)))
        {
            Error = Loc.T("KeyVault.Website.Editor.CredentialsRequired");
            draft = null!;
            return false;
        }

        if (replace && (string.IsNullOrEmpty(Username) || string.IsNullOrEmpty(Password)))
        {
            Error = Loc.T("KeyVault.Website.Editor.CredentialsRequired");
            draft = null!;
            return false;
        }

        Error = null;
        draft = new KeyVaultWebsiteAccountDraft(
            EntryId,
            ExpectedVersion,
            origin,
            label,
            name,
            string.IsNullOrWhiteSpace(Description) ? null : Description.Trim(),
            purposes,
            Username,
            Password,
            replace);
        return true;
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
    private KeyVaultGrantEditor? grantEditor;
    private IReadOnlyList<KeyVaultFriendItem> friends = [];
    private IReadOnlyList<KeyVaultDeviceChoiceItem> devices = [];
    private string? usageCursor;
    private bool showAllSiteUsage = true;
    private long usageRequestGeneration;
    private long currentGeneration;
    private object? currentScope;
    private bool currentSupported;
    private bool currentDeviceBindingsSupported;
    private long capabilityEpoch;

    public event Action? EditorRequested;

    public KeyVaultWebsiteViewModel(IKeyVaultWebsiteSource? source = null)
    {
        this.source = source;
        currentGeneration = source?.Generation ?? 0;
        currentScope = source?.ScopeIdentity;
        currentSupported = source?.IsSupported == true;
        currentDeviceBindingsSupported = source?.SupportsDeviceBindings == true;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        NewAccountCommand = new RelayCommand(StartNewAccount, () => IsSupported && !busy && AccountEditor is null);
        EditAccountCommand = new RelayCommand(() =>
        {
            if (SelectedAccount is { } account) StartEditAccount(account);
        }, () => SelectedAccount is not null && !busy && AccountEditor is null);
        SaveAccountCommand = new RelayCommand(() => _ = SaveAccountAsync(), () => AccountEditor is { IsSaving: false });
        CancelAccountCommand = new RelayCommand(CloseAccountEditor, () => AccountEditor is { IsSaving: false });
        RevokeAccountCommand = new RelayCommand(() => _ = RevokeAccountAsync(), () => SelectedAccount is { Status: not KeyVaultStatuses.Revoked } && !busy);
        ApproveAccountCommand = new RelayCommand(() => _ = ApproveAccountAsync(), () => SelectedAccount is { Status: KeyVaultStatuses.PendingApproval } && !busy);
        NewGrantCommand = new RelayCommand(StartNewGrant, () => SelectedAccount is { Status: not KeyVaultStatuses.Revoked } && friends.Count > 0 && !busy);
        EditGrantCommand = new RelayCommand(parameter =>
        {
            if (parameter is KeyVaultGrantItem grant) StartEditGrant(grant);
        }, parameter => parameter is KeyVaultGrantItem && !busy);
        SaveGrantCommand = new RelayCommand(() => _ = SaveGrantAsync(), () => GrantEditor is { IsSaving: false });
        CancelGrantCommand = new RelayCommand(CloseGrantEditor, () => GrantEditor is { IsSaving: false });
        RevokeGrantCommand = new RelayCommand(parameter =>
        {
            if (parameter is KeyVaultGrantItem grant) _ = RevokeGrantAsync(grant);
        });
        RefreshUsageCommand = new RelayCommand(() => _ = LoadUsageAsync(), () => SelectedAccount is not null && !busy);
        LoadMoreUsageCommand = new RelayCommand(() => _ = LoadMoreUsageAsync(), () => HasMoreUsage && !busy);
        ToggleUsageScopeCommand = new RelayCommand(() =>
        {
            showAllSiteUsage = !showAllSiteUsage;
            OnPropertyChanged(nameof(ShowAllSiteUsage));
            OnPropertyChanged(nameof(UsageScopeLabel));
            ResetUsage();
            _ = LoadUsageAsync();
        }, () => SelectedAccount is not null && !busy);
        ObserveLanguage();
    }

    public bool IsSupported => source?.IsSupported == true;
    public bool IsUnavailable => !IsSupported;
    public bool SupportsDeviceBindings => source?.SupportsDeviceBindings == true;
    public bool ShowsLoginNotConnected => IsSupported && !SupportsDeviceBindings;
    public bool ShowsDeviceBindingSummary => IsSupported && SupportsDeviceBindings && HasSelection;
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
            OnPropertyChanged(nameof(HasGrants));
            OnPropertyChanged(nameof(ShowsDeviceBindingSummary));
            OnPropertyChanged(nameof(SelectedDeviceBindingsSummary));
            CommandManager.InvalidateRequerySuggested();
            ResetUsage();
            if (value is not null) _ = LoadUsageAsync();
        }
    }

    public void FocusSiteOrigin(string? siteOrigin)
    {
        pendingFocusAccountLabel = null;
        pendingFocusSiteOrigin = string.IsNullOrWhiteSpace(siteOrigin) ? null : siteOrigin.Trim();
        if (!opened || busy) return;
        if (pendingFocusSiteOrigin is not null && Groups.Count > 0)
            _ = ApplyFocusSiteOrigin(pendingFocusSiteOrigin);
        StatusText = Groups.Count > 0 ? Loc.F("KeyVault.Website.Loaded", Groups.Count) : string.Empty;
        pendingFocusSiteOrigin = null;
    }

    public void FocusAccountLabel(string? accountLabel)
    {
        pendingFocusSiteOrigin = null;
        pendingFocusAccountLabel = string.IsNullOrWhiteSpace(accountLabel) ? null : accountLabel.Trim();
        if (pendingFocusAccountLabel is null || !opened || busy) return;
        _ = TryFocusAccountLabel(pendingFocusAccountLabel, out var notice);
        StatusText = notice
            ?? (Groups.Count > 0 ? Loc.F("KeyVault.Website.Loaded", Groups.Count) : string.Empty);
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
    public ICommand RevokeAccountCommand { get; }
    public ICommand ApproveAccountCommand { get; }
    public ICommand NewGrantCommand { get; }
    public ICommand EditGrantCommand { get; }
    public ICommand SaveGrantCommand { get; }
    public ICommand CancelGrantCommand { get; }
    public ICommand RevokeGrantCommand { get; }
    public ICommand RefreshUsageCommand { get; }
    public ICommand LoadMoreUsageCommand { get; }
    public ICommand ToggleUsageScopeCommand { get; }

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
    public IReadOnlyList<KeyVaultFriendItem> Friends => friends;
    public IReadOnlyList<KeyVaultDeviceChoiceItem> Devices => devices;
    public ObservableCollection<KeyVaultUsageItem> Usage { get; } = [];
    public bool HasUsage => Usage.Count > 0;
    public bool HasMoreUsage => usageCursor is not null;
    public bool ShowAllSiteUsage => showAllSiteUsage;
    public string UsageScopeLabel => showAllSiteUsage
        ? Loc.T("KeyVault.Website.UsageSite")
        : Loc.T("KeyVault.Website.UsageAccount");
    public bool HasGrants => SelectedAccount?.Grants is { Count: > 0 };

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

        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        IsBusy = true;
        try
        {
            var groups = await source.GetAsync(CancellationToken.None);
            if (!IsCurrent(generation, scope)) return;
            var focusOrigin = pendingFocusSiteOrigin;
            var focusLabel = pendingFocusAccountLabel;
            pendingFocusSiteOrigin = null;
            pendingFocusAccountLabel = null;
            string? focusNotice = null;
            var previousDomain = SelectedGroup?.SiteDomain;
            var previousAccountId = SelectedAccount?.AccountId;
            Groups.Clear();
            foreach (var group in groups) Groups.Add(group);
            if (!ApplyFocusSiteOrigin(focusOrigin)
                && !TryFocusAccountLabel(focusLabel, out focusNotice))
            {
                var nextGroup = previousDomain is not null
                    ? Groups.FirstOrDefault(group => string.Equals(group.SiteDomain, previousDomain, StringComparison.Ordinal)) ?? Groups.FirstOrDefault()
                    : Groups.FirstOrDefault();
                SelectedGroup = nextGroup;
                if (previousAccountId is { } accountId && nextGroup is not null
                    && nextGroup.Accounts.FirstOrDefault(account => account.AccountId == accountId) is { } matchedAccount)
                {
                    SelectedAccount = matchedAccount;
                }
            }
            OnPropertyChanged(nameof(ShowsDeviceBindingSummary));
            OnPropertyChanged(nameof(SelectedDeviceBindingsSummary));
            try
            {
                friends = await source.GetFriendsAsync(CancellationToken.None);
            }
            catch (Exception)
            {
                friends = [];
            }
            if (!IsCurrent(generation, scope)) return;
            OnPropertyChanged(nameof(Friends));
            try
            {
                devices = source.SupportsDeviceBindings
                    ? await source.GetDevicesAsync(CancellationToken.None)
                    : [];
            }
            catch (Exception)
            {
                devices = [];
            }
            if (!IsCurrent(generation, scope)) return;
            OnPropertyChanged(nameof(Devices));
            CommandManager.InvalidateRequerySuggested();
            StatusText = focusNotice ?? (Groups.Count > 0 ? Loc.F("KeyVault.Website.Loaded", Groups.Count) : string.Empty);
            OnPropertyChanged(nameof(HasGroups));
            OnPropertyChanged(nameof(ShowsEmptyState));
        }
        catch (Exception)
        {
            if (IsCurrent(generation, scope)) StatusText = Loc.T("KeyVault.Website.LoadFailed");
        }
        finally
        {
            if (IsCurrent(generation, scope)) IsBusy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public void OnConnectionChanged()
    {
        var nextGeneration = source?.Generation ?? 0;
        var nextScope = source?.ScopeIdentity;
        var supported = IsSupported;
        var supportChanged = supported != currentSupported;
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

        currentGeneration = nextGeneration;
        currentScope = nextScope;
        pendingFocusSiteOrigin = null;
        pendingFocusAccountLabel = null;
        IsBusy = false;
        ClearSensitiveDraft();
        friends = [];
        devices = [];
        OnPropertyChanged(nameof(Friends));
        OnPropertyChanged(nameof(Devices));
        ResetUsage();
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

        GrantEditor = null;
    }

    private void StartNewAccount()
    {
        if (AccountEditor is not null)
        {
            EditorRequested?.Invoke();
            return;
        }
        GrantEditor = null;
        AccountEditor = new KeyVaultWebsiteAccountEditor();
        AccountEditor.Reset(null);
        EditorRequested?.Invoke();
    }

    private void StartEditAccount(KeyVaultWebsiteAccount account)
    {
        if (AccountEditor is not null)
        {
            EditorRequested?.Invoke();
            return;
        }
        GrantEditor = null;
        AccountEditor = new KeyVaultWebsiteAccountEditor();
        AccountEditor.Reset(account);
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
        if (source is null || AccountEditor is not { } editor || !editor.TryBuildDraft(out var draft)) return;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        editor.IsSaving = true;
        try
        {
            await source.SaveAccountAsync(draft, CancellationToken.None);
            if (!IsCurrent(generation, scope) || !ReferenceEquals(AccountEditor, editor)) return;
            editor.ClearSensitive();
            AccountEditor = null;
            await RefreshAsync();
        }
        catch (Exception)
        {
            if (IsCurrent(generation, scope) && ReferenceEquals(AccountEditor, editor))
                editor.Error = Loc.T("KeyVault.Website.Editor.SaveFailed");
        }
        finally
        {
            editor.IsSaving = false;
        }
    }

    internal async Task ApproveAccountAsync()
    {
        if (source is null || SelectedAccount is not { } account) return;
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

    internal async Task RevokeAccountAsync()
    {
        if (source is null || SelectedAccount is not { } account) return;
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

    internal async Task LoadUsageAsync()
    {
        if (source is null || SelectedAccount is not { } account) return;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        var request = ++usageRequestGeneration;
        var allSites = showAllSiteUsage;
        try
        {
            var page = await source.GetUsageAsync(account.SiteOrigin, allSites ? null : account.AccountId, null, CancellationToken.None);
            if (!IsUsageRequestCurrent(generation, scope, request, allSites) || SelectedAccount?.AccountId != account.AccountId) return;
            Usage.Clear();
            usageCursor = page.NextCursor;
            foreach (var item in page.Items) Usage.Add(item);
            OnPropertyChanged(nameof(HasUsage));
            OnPropertyChanged(nameof(HasMoreUsage));
        }
        catch (Exception)
        {
            if (IsUsageRequestCurrent(generation, scope, request, allSites)) StatusText = Loc.T("KeyVault.Website.LoadFailed");
        }
    }

    internal async Task LoadMoreUsageAsync()
    {
        if (source is null || SelectedAccount is not { } account || usageCursor is not { } cursor) return;
        var generation = CurrentStamp();
        var scope = source.ScopeIdentity;
        var request = usageRequestGeneration;
        var allSites = showAllSiteUsage;
        try
        {
            var page = await source.GetUsageAsync(account.SiteOrigin, allSites ? null : account.AccountId, cursor, CancellationToken.None);
            if (!IsUsageRequestCurrent(generation, scope, request, allSites)
                || SelectedAccount?.AccountId != account.AccountId || usageCursor != cursor) return;
            foreach (var item in page.Items) Usage.Add(item);
            usageCursor = page.NextCursor;
            OnPropertyChanged(nameof(HasUsage));
            OnPropertyChanged(nameof(HasMoreUsage));
        }
        catch (Exception)
        {
            if (IsUsageRequestCurrent(generation, scope, request, allSites)) StatusText = Loc.T("KeyVault.Website.LoadFailed");
        }
    }

    private void ResetUsage()
    {
        usageRequestGeneration++;
        Usage.Clear();
        usageCursor = null;
        OnPropertyChanged(nameof(HasUsage));
        OnPropertyChanged(nameof(HasMoreUsage));
    }

    private void StartNewGrant()
    {
        if (SelectedAccount is not { } account) return;
        if (AccountEditor is { } editor)
        {
            editor.ClearSensitive();
            AccountEditor = null;
        }
        var nextEditor = new KeyVaultGrantEditor();
        nextEditor.Reset(account.AccountId, account.Version, grant: null, Friends, account.SiteOrigin, SupportsDeviceBindings, devices);
        GrantEditor = nextEditor;
    }

    private void StartEditGrant(KeyVaultGrantItem grant)
    {
        if (SelectedAccount is not { } account) return;
        if (AccountEditor is { } editor)
        {
            editor.ClearSensitive();
            AccountEditor = null;
        }
        var nextEditor = new KeyVaultGrantEditor();
        nextEditor.Reset(account.AccountId, account.Version, grant, Friends, account.SiteOrigin, SupportsDeviceBindings, devices);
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
            if (IsCurrent(generation, scope)) StatusText = Loc.T("KeyVault.Website.LoadFailed");
        }
    }

    private bool IsUsageRequestCurrent(ConnectionStamp generation, object? scope, long request, bool allSites) =>
        IsCurrent(generation, scope) && request == usageRequestGeneration && allSites == showAllSiteUsage;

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
                var candidateLabel = account.Label?.Trim();
                if (string.IsNullOrEmpty(candidateLabel)) continue;
                if (string.Equals(candidateLabel, target, StringComparison.Ordinal))
                    exactMatches.Add((group, account));
                else if (string.Equals(candidateLabel, target, StringComparison.OrdinalIgnoreCase))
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
