using System.Globalization;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Decisions;
using HarnessHub.Client.ViewModels.KeyVault;
using HarnessHub.Client.ViewModels.Settings;

namespace HarnessHub.Client.ViewModels;

public enum SettingsCategory
{
    Profile,
    Appearance,
    Input,
    Roles,
    /// <summary>“扩展 → MCP”（保留原名以兼容既有入口）。</summary>
    Extensions,
    Deleted,
    DecisionProviders,
    DecisionPresets,
    Proxy,
    Server,
    Update,
    /// <summary>“扩展 → Skill”。</summary>
    Skills,
    /// <summary>“Key Vault → 网站账号”。</summary>
    KeyVaultWebsite,
    /// <summary>“Key Vault → 其他凭据”。</summary>
    KeyVaultCredentials,
    /// <summary>“Memory”：Receiver 本地记忆开关（总开关与三级范围）。</summary>
    Memory,
    /// <summary>“实验室”：实验性功能的开关。</summary>
    Lab
}

/// <summary>
/// The "全部设置" window: every preference grouped by category. The settings flyout keeps only
/// everyday switches and links here.
/// </summary>
public sealed class AllSettingsViewModel : ObservableObject
{
    private readonly LabPreferencesStore? labStore;
    private readonly Func<bool>? supportsBrowserPreviews;
    private SettingsCategory category = SettingsCategory.Appearance;
    private string searchText = string.Empty;
    private bool decisionApiEnabled;
    private bool browserUseEnabled;

    public AllSettingsViewModel(
        SettingsViewModel settings,
        ArchivedConversationsViewModel archived,
        RoleManagementViewModel roles,
        ExtensionCatalogViewModel extensions,
        UserProfileViewModel profile,
        ServerConnectionViewModel? server = null,
        ClientUpdateViewModel? update = null,
        DecisionProvidersViewModel? decisionProviders = null,
        DecisionPresetsViewModel? decisionPresets = null,
        DecisionServerProxyViewModel? serverProxy = null,
        LabPreferencesStore? labStore = null,
        Func<bool>? supportsBrowserPreviews = null,
        KeyVaultViewModel? keyVault = null,
        ReceiverMemoryViewModel? memory = null)
    {
        this.labStore = labStore;
        this.supportsBrowserPreviews = supportsBrowserPreviews;
        KeyVault = keyVault;
        Memory = memory;
        decisionApiEnabled = labStore?.Current.DecisionApiEnabled ?? false;
        browserUseEnabled = labStore?.Current.BrowserUseEnabled ?? false;
        Settings = settings;
        Archived = archived;
        Roles = roles;
        Extensions = extensions;
        Profile = profile;
        Server = server;
        Update = update;
        DecisionProviders = decisionProviders;
        DecisionPresets = decisionPresets;
        ServerProxy = serverProxy;
        Nav = new SettingsNavFilter(this);
        ObserveLanguage(nameof(LabSupportNotice));
        ClearSearchCommand = new RelayCommand(() => SearchText = string.Empty);
    }

    public SettingsViewModel Settings { get; }

    /// <summary>"已删除": deleted groups and direct chats, read each time the category opens.</summary>
    public ArchivedConversationsViewModel Archived { get; }

    /// <summary>"角色管理": the team's roles, read each time the category opens.</summary>
    public RoleManagementViewModel Roles { get; }

    /// <summary>“扩展”: shared MCP definitions (MCP page) and skill requests (Skill page) share one catalog.</summary>
    public ExtensionCatalogViewModel Extensions { get; }

    /// <summary>“我”: what friends call the user, read from the Hub each time the category opens.</summary>
    public UserProfileViewModel Profile { get; }

    /// <summary>“连接服务”: server address, desktop token and connection state; null without a remote connection (checks).</summary>
    public ServerConnectionViewModel? Server { get; }

    /// <summary>“应用更新”: in-app update manifest check, download and installation.</summary>
    public ClientUpdateViewModel? Update { get; }

    public bool HasServer => Server is not null;

    /// <summary>“Decision API → Provider”: the tenant's provider catalog (single active provider).</summary>
    public DecisionProvidersViewModel? DecisionProviders { get; }

    /// <summary>“Decision API → 预设”: the team's named task → friend presets.</summary>
    public DecisionPresetsViewModel? DecisionPresets { get; }

    /// <summary>“代理 → 服务端”: the Hub's outbound proxy for Decision requests (stored on the server).</summary>
    public DecisionServerProxyViewModel? ServerProxy { get; }

    public bool HasDecision => DecisionProviders is not null && DecisionPresets is not null;

    /// <summary>“Key Vault” settings page; null until the client adapter is available.</summary>
    public KeyVaultViewModel? KeyVault { get; }

    /// <summary>客户端具备 Key Vault 设置页；不具备时导航隐藏。</summary>
    public bool HasKeyVault => KeyVault is not null;

    /// <summary>Receiver-owned local memory switches; null until wired.</summary>
    public ReceiverMemoryViewModel? Memory { get; }

    public bool HasMemory => Memory is not null;

    /// <summary>当前连接的 Hub 是否提供 Key Vault；入口始终保留，页面自行显示不支持/待更新状态。</summary>
    public bool SupportsKeyVault => KeyVault?.IsSupported == true;

    /// <summary>当前连接的 Hub 是否支持 Decision API。</summary>
    public bool SupportsDecisionApi => DecisionProviders?.IsSupported == true;

    /// <summary>
    /// 实验室 → Decision API。默认关闭并持久化到本机 client-labs.json；关闭时隐藏导航、搜索与群规则入口，
    /// 不删除 Hub 已保存的 Provider / 预设 / 代理配置，也不停用服务端已激活 Provider。
    /// </summary>
    public bool IsDecisionApiEnabled
    {
        get => decisionApiEnabled;
        set
        {
            if (!SetProperty(ref decisionApiEnabled, value)) return;
            _ = labStore?.SaveDecisionApiEnabledAsync(value);
            OnPropertyChanged(nameof(ShowsDecisionNav));
            OnPropertyChanged(nameof(ShowsDecisionServerProxy));
            Nav.Refresh();
            DecisionApiEnabledChanged?.Invoke();
            if (!ShowsDecisionNav && IsDecisionCategory) Category = SettingsCategory.Lab;
            if (Category == SettingsCategory.Proxy)
            {
                if (ShowsDecisionServerProxy) _ = ServerProxy?.OpenAsync();
                else ServerProxy?.Close();
            }
        }
    }

    public event Action? DecisionApiEnabledChanged;

    /// <summary>Decision API 分组在导航中可见（实验室已开启且当前 Hub 支持）。</summary>
    public bool ShowsDecisionNav => HasDecision && IsDecisionApiEnabled && SupportsDecisionApi;

    /// <summary>代理页的 Hub 出站代理区块（Decision API 专用）随实验室与 Hub 能力联动显示。</summary>
    public bool ShowsDecisionServerProxy => ServerProxy is not null && IsDecisionApiEnabled && SupportsDecisionApi;

    /// <summary>实验室页在当前 Hub 不支持 Decision API 时展示明确说明。</summary>
    public bool ShowsDecisionLabHubUnsupported => HasDecision && !SupportsDecisionApi;

    /// <summary>当前连接的 Hub 是否支持 Browser Use 实时观察。</summary>
    public bool SupportsBrowserUse => supportsBrowserPreviews?.Invoke() ?? true;

    /// <summary>
    /// 实验室 → Browser Use。默认关闭并持久化到本机 client-labs.json；关闭时隐藏实时观察入口并关闭已打开的观察窗，
    /// 不影响网页草稿（Web Draft）、静态网页作品预览与原生工具审批。
    /// </summary>
    public bool IsBrowserUseEnabled
    {
        get => browserUseEnabled;
        set
        {
            if (!SetProperty(ref browserUseEnabled, value)) return;
            _ = labStore?.SaveBrowserUseEnabledAsync(value);
            BrowserUseEnabledChanged?.Invoke();
        }
    }

    public event Action? BrowserUseEnabledChanged;

    /// <summary>实验室页在当前 Hub 不支持 Browser Use 实时观察时展示明确说明。</summary>
    public bool ShowsBrowserUseLabHubUnsupported => supportsBrowserPreviews is not null && !supportsBrowserPreviews();

    public string LabSupportNotice => (ShowsDecisionLabHubUnsupported, ShowsBrowserUseLabHubUnsupported) switch
    {
        (true, true) => Loc.T("Settings.LabUnsupported"),
        (true, false) => Loc.T("Settings.0355"),
        (false, true) => Loc.T("Settings.0550"),
        _ => string.Empty
    };

    public void OnConnectionChanged()
    {
        OnPropertyChanged(nameof(SupportsDecisionApi));
        OnPropertyChanged(nameof(ShowsDecisionNav));
        OnPropertyChanged(nameof(ShowsDecisionServerProxy));
        OnPropertyChanged(nameof(ShowsDecisionLabHubUnsupported));
        OnPropertyChanged(nameof(SupportsBrowserUse));
        OnPropertyChanged(nameof(ShowsBrowserUseLabHubUnsupported));
        OnPropertyChanged(nameof(LabSupportNotice));
        KeyVault?.OnConnectionChanged();
        OnPropertyChanged(nameof(SupportsKeyVault));
        Nav.Refresh();
        DecisionApiEnabledChanged?.Invoke();
        BrowserUseEnabledChanged?.Invoke();
        if (IsDecisionCategory && !ShowsDecisionNav) Category = SettingsCategory.Lab;
        if (Category is SettingsCategory.KeyVaultWebsite or SettingsCategory.KeyVaultCredentials && !HasKeyVault)
            Category = SettingsCategory.Appearance;
        if (Category == SettingsCategory.Proxy && !ShowsDecisionServerProxy) ServerProxy?.Close();
    }

    /// <summary>Kept for existing entry points: opens Decision → Provider, or 实验室 while the group is hidden.</summary>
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

    // ==================== 左栏搜索 ====================

    /// <summary>左栏设置名称搜索：只过滤导航项，不改变右侧当前页面。</summary>
    public string SearchText
    {
        get => searchText;
        set
        {
            if (!SetProperty(ref searchText, value ?? string.Empty)) return;
            OnPropertyChanged(nameof(HasSearchText));
            Nav.Refresh();
        }
    }

    public bool HasSearchText => SearchText.Trim().Length > 0;
    public ICommand ClearSearchCommand { get; }

    /// <summary>导航可见性：XAML 用 <c>Nav[Server]</c>、<c>Nav[ExtensionsGroup]</c> 等键绑定。</summary>
    public SettingsNavFilter Nav { get; }

    /// <summary>有搜索词但没有匹配项。</summary>
    public bool HasNoSearchResults => HasSearchText && Nav.VisibleCount == 0;

    internal void OnNavFilterChanged() => OnPropertyChanged(nameof(HasNoSearchResults));

    /// <summary>该页面当前是否可用（与搜索无关）。</summary>
    internal bool IsAvailable(SettingsCategory value) => value switch
    {
        SettingsCategory.Deleted => false,
        SettingsCategory.DecisionProviders or SettingsCategory.DecisionPresets => ShowsDecisionNav,
        SettingsCategory.Proxy or SettingsCategory.Server => HasServer,
        // Key Vault 入口由客户端适配器决定；服务端能力只影响页面内的不可用提示。
        SettingsCategory.KeyVaultWebsite or SettingsCategory.KeyVaultCredentials => HasKeyVault,
        SettingsCategory.Memory => HasMemory,
        SettingsCategory.Update => HasUpdate,
        _ => true
    };

    public SettingsCategory Category
    {
        get => category;
        set
        {
            // 已删除设置页入口已移除，历史调用落回外观页；底层删除/归档语义保留。
            if (value == SettingsCategory.Deleted)
            {
                value = SettingsCategory.Appearance;
            }

            // Decision API 分组隐藏或当前 Hub 不支持时，外部入口落到实验室，用户可在那里查看状态或开启。
            if (value is SettingsCategory.DecisionProviders or SettingsCategory.DecisionPresets && !ShowsDecisionNav)
            {
                value = SettingsCategory.Lab;
            }

            // 无客户端适配器时不进入空白 Key Vault 页；有适配器但服务端不支持时仍进入并显示状态。
            if (value is SettingsCategory.KeyVaultWebsite or SettingsCategory.KeyVaultCredentials && !HasKeyVault)
            {
                value = SettingsCategory.Appearance;
            }
            if (value == SettingsCategory.Memory && !HasMemory)
            {
                value = SettingsCategory.Appearance;
            }

            var previous = category;
            if (SetProperty(ref category, value))
            {
                OnPropertyChanged(nameof(IsProfileCategory));
                OnPropertyChanged(nameof(IsAppearance));
                OnPropertyChanged(nameof(IsInput));
                OnPropertyChanged(nameof(IsRolesCategory));
                OnPropertyChanged(nameof(IsExtensionsCategory));
                OnPropertyChanged(nameof(IsSkillsCategory));
                OnPropertyChanged(nameof(IsExtensionsGroup));
                OnPropertyChanged(nameof(IsDeletedCategory));
                OnPropertyChanged(nameof(IsDecisionCategory));
                OnPropertyChanged(nameof(IsDecisionProvidersCategory));
                OnPropertyChanged(nameof(IsDecisionPresetsCategory));
                OnPropertyChanged(nameof(IsProxyCategory));
                OnPropertyChanged(nameof(IsServerCategory));
                OnPropertyChanged(nameof(IsKeyVaultCategory));
                OnPropertyChanged(nameof(IsKeyVaultWebsiteCategory));
                OnPropertyChanged(nameof(IsKeyVaultCredentialsCategory));
                OnPropertyChanged(nameof(IsMemoryCategory));
                OnPropertyChanged(nameof(IsLabCategory));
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
                if (value == SettingsCategory.KeyVaultWebsite)
                {
                    KeyVault?.SelectSection(KeyVaultSection.Website);
                    _ = KeyVault?.Websites.OpenAsync();
                }
                if (value == SettingsCategory.KeyVaultCredentials)
                {
                    KeyVault?.SelectSection(KeyVaultSection.Credentials);
                    _ = KeyVault?.OpenAsync();
                }
                if (previous == SettingsCategory.Profile && value != SettingsCategory.Profile) _ = Profile.CommitPendingAsync();
                if (value == SettingsCategory.Profile) _ = Profile.LoadAsync();
                if (value == SettingsCategory.Roles)
                {
                    _ = Roles.LoadAsync();
                }
                // MCP 与 Skill 两页共用同一份扩展目录：在两页之间切换不重读。
                if (IsExtensionsPage(value))
                {
                    if (!IsExtensionsPage(previous)) _ = Extensions.OpenAsync();
                }
                else
                {
                    Extensions.Close();
                }
                if (value == SettingsCategory.DecisionProviders) _ = DecisionProviders?.OpenAsync();
                else DecisionProviders?.Close();
                if (value == SettingsCategory.DecisionPresets) _ = DecisionPresets?.OpenAsync();
                else DecisionPresets?.Close();
                if (value == SettingsCategory.Memory) _ = Memory?.OpenAsync();
                else Memory?.Close();
                if (value == SettingsCategory.Proxy && ShowsDecisionServerProxy) _ = ServerProxy?.OpenAsync();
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

    /// <summary>“扩展 → MCP”。</summary>
    public bool IsExtensionsCategory
    {
        get => Category == SettingsCategory.Extensions;
        set => Select(value, SettingsCategory.Extensions);
    }

    /// <summary>“扩展 → Skill”。</summary>
    public bool IsSkillsCategory
    {
        get => Category == SettingsCategory.Skills;
        set => Select(value, SettingsCategory.Skills);
    }

    /// <summary>Either 扩展 sub-page is shown.</summary>
    public bool IsExtensionsGroup => IsExtensionsPage(Category);

    /// <summary>Either Decision API sub-page is shown.</summary>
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

    public bool IsKeyVaultCategory => Category is SettingsCategory.KeyVaultWebsite or SettingsCategory.KeyVaultCredentials;

    public bool IsKeyVaultWebsiteCategory
    {
        get => Category == SettingsCategory.KeyVaultWebsite;
        set => Select(value, SettingsCategory.KeyVaultWebsite);
    }

    public bool IsKeyVaultCredentialsCategory
    {
        get => Category == SettingsCategory.KeyVaultCredentials;
        set => Select(value, SettingsCategory.KeyVaultCredentials);
    }

    public bool IsMemoryCategory
    {
        get => Category == SettingsCategory.Memory;
        set => Select(value, SettingsCategory.Memory);
    }

    public bool IsLabCategory
    {
        get => Category == SettingsCategory.Lab;
        set => Select(value, SettingsCategory.Lab);
    }

    public bool IsUpdateCategory
    {
        get => Category == SettingsCategory.Update;
        set => Select(value, SettingsCategory.Update);
    }

    public static bool IsConnectionPage(SettingsCategory value) => value is SettingsCategory.Server or SettingsCategory.Proxy;

    public static bool IsExtensionsPage(SettingsCategory value) => value is SettingsCategory.Extensions or SettingsCategory.Skills;

    private void Select(bool value, SettingsCategory target)
    {
        if (value)
        {
            if (Category != target
                && Category is SettingsCategory.KeyVaultWebsite or SettingsCategory.KeyVaultCredentials)
                KeyVault?.ClearSensitiveDraft();
            Category = target;
        }
    }
}

/// <summary>
/// 全部设置左栏的搜索过滤。按页面标题、所属分组标题及少量设置项名称匹配（忽略大小写与全半角）；
/// 分组标题命中时显示组内全部子项，子项命中时同时显示分组标题。不可用的页面（未连接服务、Decision API 未开启等）始终隐藏；
/// Key Vault 只要客户端有适配器就保留入口，由页面显示服务端不支持或待更新状态。
/// XAML 以字符串键绑定索引器：页面键为 <see cref="SettingsCategory"/> 名称，分组键为 ExtensionsGroup / DecisionGroup。
/// </summary>
public sealed class SettingsNavFilter : ObservableObject
{
    public const string ExtensionsGroup = nameof(ExtensionsGroup);
    public const string DecisionGroup = nameof(DecisionGroup);
    public const string KeyVaultGroup = nameof(KeyVaultGroup);

    private sealed record Entry(SettingsCategory Category, string TitleZh, string TitleEn, string? Group, string[] Keywords);

    private static readonly Entry[] Entries =
    [
        new(SettingsCategory.Profile, "我", "Me", null, ["称呼", "名字", "昵称", "个人资料", "profile", "name", "display name"]),
        new(SettingsCategory.Appearance, "外观", "Appearance", null, ["字体", "字号", "中文字体", "英文字体", "Chinese font", "English font", "菜单字体", "会话正文字体", "轨迹正文字体", "同时用于输入框", "输入框", "composer", "message input", "font", "font size", "主题", "浅色", "深色", "玻璃", "透视", "动态效果", "柔光", "好友状态", "语言", "中文", "英文", "简体中文", "English", "theme", "light", "dark", "language", "locale", "glass", "motion", "activity", "恢复独立会话窗口", "托盘", "Restore pop-out chats", "tray"]),
        new(SettingsCategory.Input, "聊天输入", "Chat Input", null, ["Enter", "发送", "会话分支", "快速列表", "长文本", "粘贴", "附件", "字符", "行数", "消息", "消息自动收起行数", "自动收起", "收起", "折叠", "展开", "长消息", "send", "input", "branch", "quick list", "paste", "attachment", "characters", "lines", "message", "fold", "collapse", "auto collapse"]),
        new(SettingsCategory.Roles, "角色管理", "Roles", null, ["角色", "提示词", "role", "prompt"]),
        new(SettingsCategory.Extensions, "MCP", "MCP", ExtensionsGroup, ["共享 MCP", "服务器", "server", "shared mcp", "extension"]),
        new(SettingsCategory.Skills, "Skill", "Skill", ExtensionsGroup, ["技能", "skill", "extension"]),
        new(SettingsCategory.DecisionProviders, "Provider", "Provider", DecisionGroup, ["Google", "API Key", "密钥", "provider", "key"]),
        new(SettingsCategory.DecisionPresets, "预设", "Presets", DecisionGroup, ["规则", "preset", "rule"]),
        new(SettingsCategory.Proxy, "代理", "Proxy", null, ["HTTP", "直连", "proxy", "direct"]),
        new(SettingsCategory.Server, "连接服务", "Server", null, ["服务器地址", "令牌", "token", "租户", "设备", "重新连接", "初始化", "server", "connection", "tenant", "reconnect", "initialize"]),
        new(SettingsCategory.KeyVaultWebsite, "网站账号", "Website accounts", KeyVaultGroup, ["Key Vault", "网站", "账号", "密码", "website", "account", "password", "login"]),
        new(SettingsCategory.KeyVaultCredentials, "其他凭据", "Other credentials", KeyVaultGroup, ["Key Vault", "凭据", "密钥", "Vault", "secret", "credential", "token", "api key"]),
        new(SettingsCategory.Memory, "Memory", "Memory", null, ["记忆", "memory", "开关", "范围", "receiver", "global", "friend", "conversation"]),
        new(SettingsCategory.Lab, "实验室", "Labs", null, ["实验", "实验性", "Decision API", "Browser Use", "browser", "浏览器", "实时观察", "lab", "labs", "experimental"]),
        new(SettingsCategory.Update, "应用更新", "App Updates", null, ["版本", "更新", "安装", "GitHub", "Release", "Releases", "update", "updates", "version", "install"])
    ];

    private static readonly Dictionary<string, (string Zh, string En)> GroupTitles = new(StringComparer.Ordinal)
    {
        [ExtensionsGroup] = ("扩展", "Extensions"),
        [DecisionGroup] = ("Decision API", "Decision API"),
        [KeyVaultGroup] = ("Key Vault", "Key Vault")
    };

    private readonly AllSettingsViewModel owner;
    private Dictionary<string, bool> visible = new(StringComparer.Ordinal);

    internal SettingsNavFilter(AllSettingsViewModel owner)
    {
        this.owner = owner;
        Compute();
        ObserveLanguage<SettingsNavFilter>(static self => self.Refresh());
    }

    /// <summary>Visible navigation entry (page or group header) for <paramref name="key"/>.</summary>
    public bool this[string key] => visible.TryGetValue(key, out var value) && value;

    /// <summary>Visible pages (group headers not counted).</summary>
    public int VisibleCount { get; private set; }

    internal void Refresh()
    {
        Compute();
        OnPropertyChanged("Item[]");
        OnPropertyChanged(nameof(VisibleCount));
        owner.OnNavFilterChanged();
    }

    private void Compute()
    {
        var query = owner.SearchText.Trim();
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);
        var count = 0;
        foreach (var entry in Entries)
        {
            var groupTitles = entry.Group is { } group ? GroupTitles[group] : ((string Zh, string En)?)null;
            var shown = owner.IsAvailable(entry.Category)
                        && (query.Length == 0
                            || Matches(entry.TitleZh, query)
                            || Matches(entry.TitleEn, query)
                            || (groupTitles is { } gt && (Matches(gt.Zh, query) || Matches(gt.En, query)))
                            || entry.Keywords.Any(keyword => Matches(keyword, query)));
            result[entry.Category.ToString()] = shown;
            if (!shown) continue;
            count++;
            if (entry.Group is { } visibleGroup) result[visibleGroup] = true;
        }

        visible = result;
        VisibleCount = count;
    }

    private static bool Matches(string text, string query) =>
        AppLocalization.Current.Culture.CompareInfo.IndexOf(text, query,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType) >= 0;
}
