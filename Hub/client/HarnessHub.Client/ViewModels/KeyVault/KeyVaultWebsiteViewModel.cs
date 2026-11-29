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
    string Status,
    bool HasPassword,
    int GrantCount,
    DateTimeOffset? LastUsedAt)
{
    public string StatusLabel => Loc.T("KeyVault.Status." + Status);
    public string SecretLabel => HasPassword
        ? Loc.T("KeyVault.Website.PasswordStored")
        : Loc.T("KeyVault.Website.PasswordMissing");
    public string LastUsedLabel => LastUsedAt is { } value
        ? Loc.F("KeyVault.Website.LastUsedFormat", value.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))
        : Loc.T("KeyVault.Website.NeverUsed");
}

public sealed record KeyVaultWebsiteGroup(string Origin, IReadOnlyList<KeyVaultWebsiteAccount> Accounts)
{
    public string Domain => Uri.TryCreate(Origin, UriKind.Absolute, out var uri) ? uri.Host : Origin;
    public string CountLabel => Loc.F("KeyVault.Website.AccountCount", Accounts.Count);
}

/// <summary>UI seam for website groups; the shared contract adapter will implement it later.</summary>
public interface IKeyVaultWebsiteSource
{
    bool IsSupported { get; }
    Task<IReadOnlyList<KeyVaultWebsiteGroup>> GetAsync(CancellationToken cancellationToken);
}

public sealed class KeyVaultWebsiteViewModel : ObservableObject
{
    private readonly IKeyVaultWebsiteSource? source;
    private KeyVaultWebsiteGroup? selectedGroup;
    private KeyVaultWebsiteAccount? selectedAccount;
    private string statusText = string.Empty;
    private bool busy;
    private bool opened;

    public KeyVaultWebsiteViewModel(IKeyVaultWebsiteSource? source = null)
    {
        this.source = source;
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        ObserveLanguage();
    }

    public bool IsSupported => source?.IsSupported == true;
    public bool IsUnavailable => !IsSupported;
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
        }
    }

    public bool HasGroups => Groups.Count > 0;
    public bool HasAccounts => SelectedGroup is { Accounts.Count: > 0 };
    public bool HasSelection => SelectedAccount is not null;
    public string StatusText { get => statusText; private set => SetProperty(ref statusText, value); }
    public bool IsBusy { get => busy; private set => SetProperty(ref busy, value); }

    public ICommand RefreshCommand { get; }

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
            StatusText = UnavailableText;
            return;
        }

        IsBusy = true;
        try
        {
            var groups = await source.GetAsync(CancellationToken.None);
            Groups.Clear();
            foreach (var group in groups) Groups.Add(group);
            SelectedGroup = Groups.FirstOrDefault();
            StatusText = Loc.F("KeyVault.Website.Loaded", Groups.Count);
            OnPropertyChanged(nameof(HasGroups));
        }
        catch (Exception)
        {
            StatusText = Loc.T("KeyVault.Website.LoadFailed");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void OnConnectionChanged()
    {
        Groups.Clear();
        SelectedGroup = null;
        SelectedAccount = null;
        StatusText = IsSupported ? string.Empty : UnavailableText;
        OnPropertyChanged(nameof(HasGroups));
        OnPropertyChanged(nameof(HasAccounts));
        OnPropertyChanged(nameof(HasSelection));
        if (IsSupported && opened) _ = RefreshAsync();
    }
}
