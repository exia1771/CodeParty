using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Decisions;

namespace HarnessHub.Client.ViewModels;

public enum SettingsCategory
{
    Profile,
    Appearance,
    Input,
    Roles,
    Extensions,
    Deleted,
    DecisionProviders,
    DecisionPresets,
    Proxy,
    Server,
    Update
}

/// <summary>
/// The "全部设置" window: every preference grouped by category. The settings flyout keeps only
/// everyday switches and links here.
/// </summary>
public sealed class AllSettingsViewModel(
    SettingsViewModel settings,
    ArchivedConversationsViewModel archived,
    RoleManagementViewModel roles,
    ExtensionCatalogViewModel extensions,
    UserProfileViewModel profile,
    ServerConnectionViewModel? server = null,
    ClientUpdateViewModel? update = null,
    DecisionProvidersViewModel? decisionProviders = null,
    DecisionPresetsViewModel? decisionPresets = null,
    DecisionServerProxyViewModel? serverProxy = null) : ObservableObject
{
    private SettingsCategory category = SettingsCategory.Appearance;

    public SettingsViewModel Settings { get; } = settings;

    /// <summary>"已删除": deleted groups and direct chats, read each time the category opens.</summary>
    public ArchivedConversationsViewModel Archived { get; } = archived;

    /// <summary>"角色管理": the team's roles, read each time the category opens.</summary>
    public RoleManagementViewModel Roles { get; } = roles;
    public ExtensionCatalogViewModel Extensions { get; } = extensions;

    /// <summary>“我”: what friends call the user, read from the Hub each time the category opens.</summary>
    public UserProfileViewModel Profile { get; } = profile;

    /// <summary>“连接服务”: server address, desktop token and connection state; null without a remote connection (checks).</summary>
    public ServerConnectionViewModel? Server { get; } = server;

    /// <summary>“应用更新”: in-app update manifest check, download and installation.</summary>
    public ClientUpdateViewModel? Update { get; } = update;

    public bool HasServer => Server is not null;

    /// <summary>“Decision API → Provider”: the tenant's provider catalog (single active provider).</summary>
    public DecisionProvidersViewModel? DecisionProviders { get; } = decisionProviders;

    /// <summary>“Decision API → 预设”: the team's named task → friend presets.</summary>
    public DecisionPresetsViewModel? DecisionPresets { get; } = decisionPresets;

    /// <summary>“代理 → 服务端”: the Hub's outbound proxy for Decision requests (stored on the server).</summary>
    public DecisionServerProxyViewModel? ServerProxy { get; } = serverProxy;

    public bool HasDecision => DecisionProviders is not null && DecisionPresets is not null;

    /// <summary>The 「Decision API」 group header: opens its first sub-page, sub-items stay visible while inside.</summary>
    public ICommand OpenDecisionCommand => openDecisionCommand ??= new RelayCommand(() =>
    {
        if (!IsDecisionCategory) Category = SettingsCategory.DecisionProviders;
    }, () => HasDecision);
    private ICommand? openDecisionCommand;

    /// <summary>Jumps between 连接服务 and 代理 without dropping either page's unsaved draft (they share one draft).</summary>
    public ICommand OpenProxyCommand => openProxyCommand ??= new RelayCommand(() => Category = SettingsCategory.Proxy, () => HasServer);
    public ICommand OpenServerCommand => openServerCommand ??= new RelayCommand(() => Category = SettingsCategory.Server, () => HasServer);
    private ICommand? openProxyCommand;
    private ICommand? openServerCommand;
    public bool HasUpdate => Update is not null;

    public SettingsCategory Category
    {
        get => category;
        set
        {
            var previous = category;
            if (SetProperty(ref category, value))
            {
                OnPropertyChanged(nameof(IsProfileCategory));
                OnPropertyChanged(nameof(IsAppearance));
                OnPropertyChanged(nameof(IsInput));
                OnPropertyChanged(nameof(IsRolesCategory));
                OnPropertyChanged(nameof(IsExtensionsCategory));
                OnPropertyChanged(nameof(IsDeletedCategory));
                OnPropertyChanged(nameof(IsDecisionCategory));
                OnPropertyChanged(nameof(IsDecisionProvidersCategory));
                OnPropertyChanged(nameof(IsDecisionPresetsCategory));
                OnPropertyChanged(nameof(IsProxyCategory));
                OnPropertyChanged(nameof(IsServerCategory));
                OnPropertyChanged(nameof(IsUpdateCategory));
                // 连接服务 and 代理 edit one connection draft (address + token + client proxy): entering the pair from
                // elsewhere reloads the saved values; moving between the two keeps what was typed.
                if (IsConnectionPage(value))
                {
                    if (!IsConnectionPage(previous)) Server?.Open();
                }
                else
                {
                    Server?.Close();
                }
                if (value == SettingsCategory.Update) Update?.Open();
                if (value == SettingsCategory.Profile) _ = Profile.LoadAsync();
                if (value == SettingsCategory.Deleted)
                {
                    _ = Archived.LoadAsync();
                }
                else if (value == SettingsCategory.Roles)
                {
                    _ = Roles.LoadAsync();
                }
                if (value == SettingsCategory.Extensions) _ = Extensions.OpenAsync();
                else Extensions.Close();
                if (value == SettingsCategory.DecisionProviders) _ = DecisionProviders?.OpenAsync();
                else DecisionProviders?.Close();
                if (value == SettingsCategory.DecisionPresets) _ = DecisionPresets?.OpenAsync();
                else DecisionPresets?.Close();
                if (value == SettingsCategory.Proxy) _ = ServerProxy?.OpenAsync();
                else ServerProxy?.Close();
            }
        }
    }

    public bool IsProfileCategory
    {
        get => Category == SettingsCategory.Profile;
        set => Select(value, SettingsCategory.Profile);
    }

    public bool IsAppearance
    {
        get => Category == SettingsCategory.Appearance;
        set => Select(value, SettingsCategory.Appearance);
    }

    public bool IsInput
    {
        get => Category == SettingsCategory.Input;
        set => Select(value, SettingsCategory.Input);
    }

    public bool IsRolesCategory
    {
        get => Category == SettingsCategory.Roles;
        set => Select(value, SettingsCategory.Roles);
    }

    public bool IsDeletedCategory
    {
        get => Category == SettingsCategory.Deleted;
        set => Select(value, SettingsCategory.Deleted);
    }
    public bool IsExtensionsCategory
    {
        get => Category == SettingsCategory.Extensions;
        set => Select(value, SettingsCategory.Extensions);
    }

    /// <summary>Either Decision API sub-page is shown (expands the group in the navigation).</summary>
    public bool IsDecisionCategory => Category is SettingsCategory.DecisionProviders or SettingsCategory.DecisionPresets;

    public bool IsDecisionProvidersCategory
    {
        get => Category == SettingsCategory.DecisionProviders;
        set => Select(value, SettingsCategory.DecisionProviders);
    }

    public bool IsDecisionPresetsCategory
    {
        get => Category == SettingsCategory.DecisionPresets;
        set => Select(value, SettingsCategory.DecisionPresets);
    }

    /// <summary>“代理”: the client proxy used to reach the Hub (saved on this computer with the connection).</summary>
    public bool IsProxyCategory
    {
        get => Category == SettingsCategory.Proxy;
        set => Select(value, SettingsCategory.Proxy);
    }

    public bool IsServerCategory
    {
        get => Category == SettingsCategory.Server;
        set => Select(value, SettingsCategory.Server);
    }

    public bool IsUpdateCategory
    {
        get => Category == SettingsCategory.Update;
        set => Select(value, SettingsCategory.Update);
    }

    public static bool IsConnectionPage(SettingsCategory value) => value is SettingsCategory.Server or SettingsCategory.Proxy;

    private void Select(bool value, SettingsCategory target)
    {
        if (value)
        {
            Category = target;
        }
    }
}
