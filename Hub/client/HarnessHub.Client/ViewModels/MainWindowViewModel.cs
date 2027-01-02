using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.Data.Local;
using HarnessHub.Client.Data.Updates;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.KeyVault;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IChatHost
{
    private static readonly TimeSpan FriendsRefreshInterval = TimeSpan.FromSeconds(30);

    private readonly ServiceGateway gateway;
    private readonly ServerConnection? server;
    private readonly AvatarStore avatars;
    private readonly AttachmentFiles? attachments;
    private readonly TeamRoleCatalog roles;
    private readonly TeamRoleCatalog friendsRoles;
    private readonly TeamRoleCatalog editFriendRoles;
    private readonly ObservableCollection<GroupViewModel> serviceGroups = [];
    private Dispatcher? dispatcher;
    private IncomingMentionReader? mentionReader;
    private ProjectConnection? connection;
    private GroupViewModel? connectedGroup;
    private readonly Dictionary<GroupViewModel, GroupWatcher> watchers = [];
    private readonly Dictionary<GroupViewModel, LiveConnection> live = [];
    private const int DormantConnectionLimit = 3;
    private readonly Dictionary<GroupViewModel, ProjectConnection> dormant = [];
    private readonly LinkedList<GroupViewModel> dormantOrder = [];
    private readonly Dictionary<GroupViewModel, long> watchRequests = [];
    private long watchRequestSequence;
    private bool isShuttingDown;
    private GroupViewModel? selectedGroup;
    private MemberViewModel? detailMember;
    private UiError? serviceError;
    private bool isLoading = true;
    private bool isSettingsOpen;
    private bool isAllSettingsOpen;
    private bool isUsageDashboardOpen;
    private bool isOverviewOpen;
    private bool isRailExpanded;
    private bool isCompact;
    private readonly ShellLayoutStore layoutStore;
    private readonly OverviewTileLayoutStore tileLayoutStore;
    private readonly LabPreferencesStore labStore;
    private readonly LanguagePreferencesStore languageStore;
    private bool isCreateGroupOpen;
    private bool isFriendsOpen;
    private int rightTab;
    private RailSection section = RailSection.Conversations;
    private ListCollectionView? conversationEntries;
    private ListCollectionView? groupEntries;
    private MemberViewModel? selectedFriend;
    private GroupViewModel? observedGroup;
    private IReadOnlyList<MemberViewModel> teamFriends = [];
    private Guid? teamFriendsTeamId;
    private DialogScope? groupSettingsScope;
    private DialogScope? createGroupScope;
    private DialogScope? inviteScope;
    private DialogScope? friendsScope;
    private DialogScope? editFriendScope;
    private GroupViewModel? directObserved;
    private bool showsDirectSetup;
    private string? directSetupText;
    private bool directNeedsAccess;
    private string? directError;
    private bool isDirectBusy;
    private bool isInviteOpen;
    private string? detailError;
    private bool isGroupSettingsOpen;
    private DispatcherTimer? dayClock;
    private DispatcherTimer? friendsClock;
    private int friendsLoadSequence;
    private bool isInBackground;
    private DateTime today = DateTime.Today;
    private bool isAccessOpen;
    private bool isEditFriendOpen;
    private bool isDeleteConfirmOpen;

    /// <summary>
    /// The desktop client: everything goes through the remote connection to the HarnessHub service. The window
    /// opens whether or not the service is online; it loads when the connection succeeds and reloads after
    /// each reconnect.
    /// </summary>
    public MainWindowViewModel(
        ServerConnection server,
        AvatarStore avatars,
        AttachmentFiles? attachments = null,
        IUpdateInstallerLauncher? updateLauncher = null)
        : this(ContractInfo.ProductName, server.Gateway, avatars, attachments, server, updateLauncher)
    {
    }

    /// <summary>Direct services without a connection (in-memory checks): always treated as connected.</summary>
    public MainWindowViewModel(
        IApplicationInfoQuery applicationInfoQuery,
        IQueryService queries,
        ICommandService commands,
        IAdminService admin,
        IEventStreamService events,
        AvatarStore avatars,
        AttachmentFiles? attachments = null,
        IReadOnlyList<string>? uiCapabilities = null,
        MetaEntriesView? entries = null)
        : this(applicationInfoQuery.GetApplicationInfo().ProductName,
            new ServiceGateway(queries, commands, admin, events, entries: entries, uiCapabilities: uiCapabilities),
            avatars, attachments, null, null)
    {
    }

    internal ServiceGateway Gateway => gateway;
    internal ServiceGateway GatewayForTest => gateway;

    public Task WaitForPreferenceSavesAsync() =>
        Task.WhenAll(labStore.WaitForPendingSavesAsync(), languageStore.WaitForPendingSavesAsync(), layoutStore.WaitForPendingSavesAsync());

    private MainWindowViewModel(
        string productName,
        ServiceGateway gateway,
        AvatarStore avatars,
        AttachmentFiles? attachments,
        ServerConnection? server,
        IUpdateInstallerLauncher? updateLauncher)
    {
        // No service call here: the window calls InitializeAsync once it is on screen. The product name is
        // local (ContractInfo), never a synchronous request to the server.
        ProductName = productName;
        this.gateway = gateway;
        this.server = server;
        this.avatars = avatars;
        this.attachments = attachments;
        layoutStore = new ShellLayoutStore(avatars.DataDirectory);
        ShellLayoutStore.Shared = layoutStore;
        tileLayoutStore = new OverviewTileLayoutStore(avatars.DataDirectory);
        OverviewTileLayoutStore.Shared = tileLayoutStore;
        BrowserPreviewPreferencesStore.Shared = new BrowserPreviewPreferencesStore(avatars.DataDirectory);
        BrowserSiteAccountPreferencesStore.Shared = new BrowserSiteAccountPreferencesStore(avatars.DataDirectory);
        labStore = new LabPreferencesStore(avatars.DataDirectory);
        languageStore = new LanguagePreferencesStore(avatars.DataDirectory);
        var savedLanguage = languageStore.Current;
        AppLocalization.Current.Apply(savedLanguage);
        Search = CreateConversationSearch(null);
        Settings = new SettingsViewModel { Language = savedLanguage };
        Settings.PropertyChanged += (_, changed) =>
        {
            if (changed.PropertyName == nameof(SettingsViewModel.Language))
            {
                AppLocalization.Current.Apply(Settings.Language);
                _ = languageStore.SaveAsync(Settings.Language);
            }
        };
        InitializeRail();

        roles = new TeamRoleCatalog(gateway, ResolveTeamAsync);
        // These forms may stay open while a different team's chat or settings are selected.
        friendsRoles = new TeamRoleCatalog(gateway, ResolveFriendsDialogTeamAsync);
        editFriendRoles = new TeamRoleCatalog(gateway, () => editFriendScope is { } scope ? ResolveDialogTeamAsync(scope) : Task.FromResult<Guid?>(null));
        CreateGroup = new CreateGroupViewModel { Submit = SubmitCreateGroupAsync };
        InviteFriends = new InviteFriendsViewModel { Submit = SubmitInviteAsync };
        AddFriend = new AddFriendViewModel(friendsRoles) { Submit = SubmitAddFriendAsync };
        GroupSettings = new GroupSettingsViewModel { Submit = SubmitGroupSettingsAsync, Avatars = avatars };
        Access = new AccessSetupViewModel(gateway, roles);
        Discover = new DiscoverFriendsViewModel(gateway, ResolveFriendsDialogTeamAsync, EnsureFriendsDialogTeamAsync, friendsRoles)
        {
            Accepted = OnReceiverAcceptedAsync,
            OpenFriend = OpenFriendProfile
        };
        var updateService = new ClientUpdateService(avatars.DataDirectory, installerLauncher: updateLauncher);
        var updateViewModel = new ClientUpdateViewModel(updateService, () => server?.Endpoint);
        AllSettings = new AllSettingsViewModel(
            Settings,
            new ArchivedConversationsViewModel(gateway, ResolveTeamAsync)
            {
                Restored = OnConversationRestoredAsync
            },
            new RoleManagementViewModel(gateway, ResolveTeamAsync, roles)
            {
                RolesChanged = OnRolesChangedAsync
            },
            new ExtensionCatalogViewModel(gateway, ResolveTeamAsync),
            new UserProfileViewModel(gateway, ResolveTeamAsync) { Saved = ApplyUserCallName },
            server is null ? null : new ServerConnectionViewModel(server),
            updateViewModel,
            new Decisions.DecisionProvidersViewModel(gateway),
            new Decisions.DecisionPresetsViewModel(gateway, ResolveTeamAsync),
            new Decisions.DecisionServerProxyViewModel(gateway),
            labStore,
            () => gateway.SupportsBrowserPreviews,
            new KeyVaultViewModel(
                new GatewayKeyVaultSource(gateway, ResolveTeamAsync),
                new KeyVaultWebsiteViewModel(new GatewayKeyVaultWebsiteSource(gateway, ResolveTeamAsync))),
            new Settings.ReceiverMemoryViewModel(gateway));
        AllSettings.DecisionApiEnabledChanged += () =>
        {
            OnPropertyChanged(nameof(ShowsDecisionGroupTool));
            CommandManager.InvalidateRequerySuggested();
        };
        AllSettings.BrowserUseEnabledChanged += () =>
        {
            if (!IsBrowserUseEnabled)
            {
                Views.Preview.BrowserPreviewWindow.CloseFor(gateway);
            }

            OnPropertyChanged(nameof(IsBrowserUseEnabled));
            CommandManager.InvalidateRequerySuggested();
        };
        AllSettings.Extensions.CatalogChanged += RefreshGroupExtensionsFromSettings;
        OpenServerSettingsCommand = new RelayCommand(OpenServerSettings, () => server is not null);
        OpenUpdateSettingsCommand = new RelayCommand(OpenUpdateSettings);
        ReconnectServerCommand = new RelayCommand(() => _ = server?.ReconnectAsync(), () => server is { State: not ServerConnectionState.Connecting });
        OpenAllSettingsCommand = new RelayCommand(() =>
        {
            IsSettingsOpen = false;
            if (IsAllSettingsOpen)
            {
                // Already open: raising the change again lets the view bring the window to the front.
                OnPropertyChanged(nameof(IsAllSettingsOpen));
                return;
            }

            IsAllSettingsOpen = true;
        });
        UsageDashboard = new UsageDashboardViewModel(
            gateway, () => SelectedGroup?.TeamId ?? serviceGroups.FirstOrDefault()?.TeamId, avatars: avatars);
        OpenUsageDashboardCommand = new RelayCommand(() =>
        {
            IsSettingsOpen = false;
            if (IsUsageDashboardOpen)
            {
                OnPropertyChanged(nameof(IsUsageDashboardOpen));
                return;
            }

            IsUsageDashboardOpen = true;
            _ = UsageDashboard.EnsureLoadedAsync();
        });
        EditFriend = new EditFriendViewModel(editFriendRoles) { Submit = SubmitEditFriendAsync, Avatars = avatars };
        FriendModelSettings = new FriendModelSettingsViewModel(gateway)
        {
            IsResponding = (agent, connector) => serviceGroups.Any(group => group.Members.Any(member =>
                member.AgentId == agent && member.ParticipationConnectorId == connector && member.Receiver.IsResponding))
        };
        FriendReceivers = new FriendReceiversViewModel(gateway, RefreshAfterReceiverChangeAsync)
        {
            ResolveAgentVersion = agentId =>
                (teamFriends.FirstOrDefault(friend => friend.AgentId == agentId)
                 ?? friendsScope?.Friends.FirstOrDefault(friend => friend.AgentId == agentId)) is { Version: > 0 } known
                    ? known.Version
                    : null,
            OnAgentUpdated = OnFriendAgentUpdatedAsync
        };
        FriendThoughts = new FriendThoughtsViewModel(
            gateway,
            async () =>
            {
                await LoadFriendsAsync();
                if (connection is not null)
                {
                    await connection.RefreshAsync();
                }
            },
            agentId => connection?.ForgetThoughts(agentId));
        FriendThoughts.DisplayPreferenceChanged += (agentId, confirmed, hiding) =>
        {
            foreach (var member in AllTrackedGroups().SelectMany(group => group.Members).Distinct())
                if (member.AgentId == agentId) member.ApplyThoughtPreference(confirmed, hiding);
        };

        // Open forms follow a fresh role list in place (a selection survives; a deleted role is unselected).
        friendsRoles.Changed += AddFriend.Roles.Sync;
        editFriendRoles.Changed += EditFriend.Roles.Sync;
        DeleteConfirm = new DeleteConfirmViewModel();

        OpenMemberCommand = new RelayCommand(parameter =>
        {
            if (parameter is MemberViewModel member)
            {
                var resolved = SelectedGroup?.ResolveCurrentMember(member) ?? member;
                if (ReferenceEquals(detailMember, resolved))
                    OnPropertyChanged(nameof(IsMemberDetailOpen));
                else
                    DetailMember = resolved;
            }
            else
            {
                DetailMember = null;
            }
        });
        CloseMemberCommand = new RelayCommand(() => DetailMember = null);
        ToggleSettingsCommand = new RelayCommand(() => IsSettingsOpen = !IsSettingsOpen);
        CloseSettingsCommand = new RelayCommand(() => IsSettingsOpen = false);
        ToggleOverviewCommand = new RelayCommand(() => IsOverviewOpen = !IsOverviewOpen);
        CloseOverviewCommand = new RelayCommand(() => IsOverviewOpen = false);
        OpenWorkspaceCommand = new RelayCommand(() =>
        {
            SetRightTab(1);
            if (IsCompact)
            {
                IsOverviewOpen = true;
            }
        }, () => SelectedGroup?.WorkspaceSessions is not null);
        ToggleRailCommand = new RelayCommand(() => IsRailExpanded = !IsRailExpanded);
        RetryCommand = new RelayCommand(() => _ = ReloadAsync());
        // A form that is still submitting keeps its key and is not reset or closed underneath it.
        OpenCreateGroupCommand = new RelayCommand(() => _ = OpenCreateGroupAsync());
        OpenCreateGroupForFriendCommand = new RelayCommand(
            parameter =>
            {
                if (parameter is MemberViewModel { AgentId: { } agentId, IsClone: false } member)
                {
                    var fromFriendsDialog = IsFriendsOpen && friendsScope is { } scope && scope.Friends.Contains(member);
                    var target = fromFriendsDialog ? friendsScope : null;
                    if (IsCreateGroupOpen)
                    {
                        OnPropertyChanged(nameof(IsCreateGroupOpen));
                        return;
                    }
                    _ = OpenCreateGroupAsync(agentId, member, target?.TeamId, target?.Friends);
                }
            },
            parameter => parameter is MemberViewModel { AgentId: not null, IsClone: false } && !CreateGroup.IsBusy);
        CloseCreateGroupCommand = new RelayCommand(() => { CreateGroup.ClearOutsideRootConfirmation(); IsCreateGroupOpen = false; }, () => !CreateGroup.IsBusy);
        OpenFriendsCommand = new RelayCommand(() =>
        {
            if (IsFriendsOpen)
            {
                OnPropertyChanged(nameof(IsFriendsOpen));
                return;
            }

            if (AddFriend.IsBusy || Discover.IsBusy) return;
            AddFriend.Start(string.Empty);
            IsFriendsOpen = true;
        });
        CloseFriendsCommand = new RelayCommand(() => IsFriendsOpen = false, () => !AddFriend.IsBusy && !Discover.IsBusy);
        AddInSectionCommand = new RelayCommand(() =>
        {
            var command = IsFriendsSection ? OpenFriendsCommand : OpenCreateGroupCommand;
            if (command.CanExecute(null))
            {
                command.Execute(null);
            }
        });
        OpenFriendDetailCommand = new RelayCommand(() =>
        {
            if (SelectedFriend is null) return;
            if (ReferenceEquals(detailMember, SelectedFriend))
                OnPropertyChanged(nameof(IsMemberDetailOpen));
            else
                DetailMember = SelectedFriend;
        }, () => SelectedFriend is not null);
        OpenAccessCommand = new RelayCommand(() => _ = OpenAccessAsync(), CanOpenAccess);
        CloseAccessCommand = new RelayCommand(CloseAccess, () => !Access.IsBusy);
        OpenEditFriendCommand = new RelayCommand(OpenEditFriend, CanOpenEditFriend);
        OpenContextFriendEditorCommand = new RelayCommand(OpenContextFriendEditor,
            parameter => !EditFriend.IsBusy && !FriendReceivers.IsSubmitting && ResolveContextFriend(parameter) is not null);
        RefreshFriendProfileCommand = new RelayCommand(() => _ = RefreshFriendProfileAsync(),
            () => IsEditFriendOpen && !EditFriend.IsBusy && !FriendReceivers.IsBusy && !FriendModelSettings.IsSubmitting);
        CloseEditFriendCommand = new RelayCommand(() => IsEditFriendOpen = false,
            () => !EditFriend.IsBusy && !EditFriend.IsImporting && !FriendReceivers.IsSubmitting && !FriendModelSettings.IsSubmitting);
        OpenInviteCommand = new RelayCommand(
            parameter => _ = OpenInviteAsync(parameter as GroupViewModel ?? SelectedGroup, parameter is GroupViewModel ? null : this),
            parameter => (parameter as GroupViewModel ?? SelectedGroup) is { ProjectId: not null, IsDirect: false } target
                && (inviteScope is null || ReferenceEquals(inviteScope.Group, target)));
        RefreshInviteCommand = new RelayCommand(() => _ = RefreshInviteAsync(), () => IsInviteOpen && !InviteFriends.IsBusy);
        PopOutCommand = new RelayCommand(parameter => _ = PopOutAsync(parameter), parameter => parameter switch
        {
            GroupViewModel => true,
            MemberViewModel { AgentId: not null, IsClone: false } => !CreateGroup.IsBusy,
            _ => false
        });
        OpenDirectChatCommand = new RelayCommand(
            parameter => _ = OpenDirectChatAsync(parameter as MemberViewModel ?? SelectedFriend),
            parameter => (parameter as MemberViewModel ?? SelectedFriend) is { AgentId: not null, IsClone: false } && !CreateGroup.IsBusy);
        ChooseDirectConnectorCommand = new RelayCommand(
            parameter => _ = ChooseDirectConnectorAsync(parameter as ConnectorOption),
            parameter => parameter is ConnectorOption && !IsDirectBusy);
        SetUpDirectAccessCommand = new RelayCommand(() =>
        {
            if (SelectedGroup?.DirectFriend is { } friend)
            {
                SelectedFriend = friend;
                _ = OpenAccessAsync();
            }
        }, () => SelectedGroup?.DirectFriend is not null);
        TogglePinCommand = new RelayCommand(
            parameter => _ = TogglePinAsync(parameter as GroupViewModel),
            parameter => parameter is GroupViewModel { ProjectId: not null });
        HideConversationCommand = new RelayCommand(
            parameter => _ = HideConversationAsync(parameter as GroupViewModel),
            parameter => parameter is GroupViewModel { ProjectId: not null });
        DeleteGroupCommand = new RelayCommand(
            parameter => ConfirmDeleteGroup(parameter as GroupViewModel ?? SelectedGroup),
            parameter => (parameter as GroupViewModel ?? SelectedGroup) is { ProjectId: not null, IsDirect: false });
        DeleteFriendCommand = new RelayCommand(
            parameter => ConfirmDeleteFriend(parameter as MemberViewModel),
            parameter => CanDeleteDirectoryFriend(parameter as MemberViewModel));
        CloseDeleteConfirmCommand = new RelayCommand(() => IsDeleteConfirmOpen = false, () => !DeleteConfirm.IsBusy);
        CloseInviteCommand = new RelayCommand(() => { InviteFriends.ClearOutsideRootConfirmation(); IsInviteOpen = false; }, () => !InviteFriends.IsBusy);
        // The rail's context menu passes its row (2026-11-07): edit that group without switching the chat to it.
        OpenGroupSettingsCommand = new RelayCommand(parameter =>
        {
            if (IsGroupSettingsOpen)
            {
                OnPropertyChanged(nameof(IsGroupSettingsOpen));
                return;
            }
            if (!GroupSettings.IsBusy && !GroupSettings.IsImporting && (parameter as GroupViewModel ?? SelectedGroup) is { IsDirect: false } target)
            {
                var listed = target.BranchViewSource ?? target;
                groupSettingsScope = CaptureDialogScope(listed);
                PrepareRailTip(listed);
                GroupSettings.Load(target);
                IsGroupSettingsOpen = true;
            }
        }, parameter => (parameter as GroupViewModel ?? SelectedGroup) is { IsDirect: false }
            && (IsGroupSettingsOpen || !GroupSettings.IsBusy && !GroupSettings.IsImporting));
        // Rail context menu "查看详情": the friend of a direct conversation, or a friend row, without selecting it.
        OpenContextDetailCommand = new RelayCommand(
            parameter =>
            {
                if (ResolveContextDetail(parameter) is not { } target) return;
                if (ReferenceEquals(detailMember, target))
                    OnPropertyChanged(nameof(IsMemberDetailOpen));
                else
                    DetailMember = target;
            },
            parameter => ResolveContextDetail(parameter) is not null);
        CloseGroupSettingsCommand = new RelayCommand(() => IsGroupSettingsOpen = false, () => !GroupSettings.IsBusy && !GroupSettings.IsImporting);
        RemoveFromGroupCommand = new RelayCommand(parameter =>
        {
            if (parameter is MemberViewModel member)
            {
                _ = RemoveFromGroupAsync(member);
            }
        }, parameter => CanRemoveFromGroup(parameter as MemberViewModel));
        SelectRunCommand = new RelayCommand(parameter =>
        {
            if (DetailMember is { } member && parameter is RunViewModel run)
            {
                member.SelectedRun = run;
            }
        });
    }

    public string ProductName { get; }

    public SettingsViewModel Settings { get; }

    public ObservableCollection<GroupViewModel> Groups => serviceGroups;

    /// <summary>Lets the view cover the old history before selection bindings start changing.</summary>
    public event Action<GroupViewModel?>? ConversationChanging;

    public ConversationSearchViewModel Search { get; }

    // 搜索聊天记录（2026-11-10）：左侧图标组的搜索按钮与窗口内任何位置的 Ctrl+F 都走这里；窗口订阅后打开当前会话的搜索面板。
    private ICommand? openSearchCommand;

    /// <summary>Raised by <see cref="OpenSearchCommand"/>; the main window opens its chat's search palette.</summary>
    public event Action? SearchRequested;

    /// <summary>Opens 搜索聊天记录 for the shown conversation; disabled while no conversation can be searched.</summary>
    public ICommand OpenSearchCommand => openSearchCommand ??= new RelayCommand(() => SearchRequested?.Invoke(), () => Search.CanOpen);

    public async Task<MessageNavigationTarget> NavigateToMessageAsync(Guid messageId, CancellationToken cancellationToken)
    {
        var group = SelectedGroup ?? throw new InvalidOperationException(Loc.T("Shell.0070"));
        var target = await NavigateToMessageAsync(group, messageId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReferenceEquals(SelectedGroup, group)) throw new OperationCanceledException(cancellationToken);
        IsFriendsSection = false;
        return target;
    }

    internal async Task<MessageNavigationTarget> NavigateToMessageAsync(GroupViewModel group, Guid messageId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (isShuttingDown || !live.TryGetValue(group, out var entry))
            throw new InvalidOperationException(Loc.T("Shell.0071"));
        await entry.Ready.WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (isShuttingDown || live.GetValueOrDefault(group) != entry)
            throw new OperationCanceledException(cancellationToken);
        var active = entry.Connection;
        var result = await active.EnsureMessageVisibleAsync(messageId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (isShuttingDown || !live.TryGetValue(group, out entry) || !ReferenceEquals(entry.Connection, active))
            throw new OperationCanceledException(cancellationToken);
        return result;
    }

    internal event Func<GroupViewModel, Guid?, Guid, Task>? SearchNavigationRequested;

    internal ConversationSearchViewModel CreateConversationSearch(GroupViewModel? group)
    {
        var search = new ConversationSearchViewModel(gateway, attachments, serviceGroups,
            (target, branch, message) => SearchNavigationRequested?.Invoke(target.BranchViewSource ?? target, branch, message)
                ?? Task.CompletedTask);
        search.SetConversation(group);
        return search;
    }

    public GroupViewModel? SelectedGroup
    {
        get => selectedGroup;
        set
        {
            if (ReferenceEquals(selectedGroup, value)) return;
            NoteMainChatOpened();
            HideMembersTile();
            Search.SetConversation(value);
            selectedGroup?.LeaveNewConversation();
            ConversationChanging?.Invoke(value);
            if (!SetProperty(ref selectedGroup, value))
            {
                return;
            }

            DetailMember = null;
            if (value is not null)
            {
                MarkConversationRead(value);
            }

            OnPropertyChanged(nameof(SelectedGroupEntry));
            OnPropertyChanged(nameof(SelectedConversationEntry));
            OnPropertyChanged(nameof(SelectedRailEntry));
            Connect(value);
            ObserveFriends(value);
            OnDirectChanged(value);
            OnPropertyChanged(nameof(HasGroup));
            OnPropertyChanged(nameof(CanPopOut));
            OnPropertyChanged(nameof(ShowFirstRun));
        }
    }

    public bool HasGroup => SelectedGroup is not null;

    /// <summary>
    /// A rail click opens this conversation and clears its badge. Unlike assigning <see cref="SelectedGroup"/>, this also
    /// works when the same conversation is already shown (2026-11-08 user: “点击对应会话后应清除，现在会一直留着”; a repeat
    /// click does not change the selection). Right-click still only opens the menu and never calls this.
    /// </summary>
    public void OpenConversation(GroupViewModel group)
    {
        if (group is null) return;
        InvalidateRailBranchNavigation();
        if (!ReferenceEquals(SelectedGroup, group))
        {
            SelectedGroup = group;
            return;
        }

        NoteMainChatOpened();
        MarkConversationRead(group);
        if (group.ProjectId is not null && dispatcher is not null && !live.ContainsKey(group))
        {
            // The selected conversation lost its live connection (e.g. a project-list refresh): follow it again.
            Connect(group);
        }
        else if (live.TryGetValue(group, out var entry))
        {
            _ = EnterEmptyGroupDraftAsync(group, entry);
        }
    }

    /// <summary>
    /// Clears the badge and records the event sequence already seen, so a watcher resumed from an older cursor cannot
    /// add these old messages back. Disposes any stray watcher that was following the now-open conversation.
    /// </summary>
    private void MarkConversationRead(GroupViewModel group)
    {
        long? through = live.TryGetValue(group, out var entry) ? entry.Connection.LastEventSeq : null;
        if (watchers.Remove(group, out var watcher))
        {
            through = Math.Max(through ?? 0, watcher.Cursor);
            watcher.Dispose();
        }

        if (through is null && dormant.TryGetValue(group, out var cached))
        {
            through = cached.LastEventSeq;
        }

        group.MarkRead(through);
    }

    /// <summary>The chat header's 在新窗口打开 button.</summary>
    public bool CanPopOut => SelectedGroup is not null;

    /// <summary>Where the numbers come from, shown under the overview.</summary>
    public string SourceLabel => Loc.T("Ui.0042");

    public bool IsLoading
    {
        get => isLoading;
        private set
        {
            if (SetProperty(ref isLoading, value))
            {
                OnPropertyChanged(nameof(ShowFirstRun));
            }
        }
    }

    /// <summary>Gentle, persistent notice when the local service cannot be reached; cleared on success.</summary>
    public UiError? ServiceError
    {
        get => serviceError;
        private set
        {
            if (SetProperty(ref serviceError, value))
            {
                OnPropertyChanged(nameof(ServiceErrorText));
                OnPropertyChanged(nameof(ShowFirstRun));
            }
        }
    }

    public string? ServiceErrorText => ServiceError?.Message;

    /// <summary>No groups exist yet: the chat area becomes a friendly "create your first group" card.</summary>
    public bool ShowFirstRun => !IsLoading && ServiceError is null && serviceGroups.Count == 0 && IsServerConnected;

    /// <summary>The remote connection (status chip, 连接服务 page); null for in-memory checks.</summary>
    public ServerConnection? Server => server;

    /// <summary>In-memory checks have no connection and count as connected.</summary>
    public bool IsServerConnected => server?.IsConnected ?? true;

    /// <summary>No service to show yet: the chat area explains why and links to 连接服务.</summary>
    public bool ShowServerSetup => !IsServerConnected && serviceGroups.Count == 0;

    /// <summary>Opens 全部设置 on the 连接服务 page (status chip, setup card), or on 代理 while an unusable proxy holds the connection.</summary>
    public ICommand OpenServerSettingsCommand { get; }

    /// <summary>Opens 全部设置 on the 应用更新 page (quick settings, incompatible banner, retry).</summary>
    public ICommand OpenUpdateSettingsCommand { get; }

    public ICommand ReconnectServerCommand { get; }

    public ClientUpdateViewModel Update => AllSettings.Update!;

    public void SetExitForUpdateHandler(Action? handler) => Update.SetExitHandler(handler);

    private void OpenServerSettings()
    {
        // An unusable saved proxy is fixed on 代理 (the connection stays held there); everything else on 连接服务.
        AllSettings.Category = server?.State == ServerConnectionState.ConnectionBlocked ? SettingsCategory.Proxy : SettingsCategory.Server;
        OpenAllSettingsCommand.Execute(null);
    }

    public void OpenUpdateSettings()
    {
        AllSettings.Category = SettingsCategory.Update;
        OpenAllSettingsCommand.Execute(null);
    }

    public bool CanOpenWebsiteSettings => AllSettings.HasKeyVault && AllSettings.KeyVault?.Websites.IsSupported == true;

    public void OpenWebsiteSettings(string? siteOrigin = null, string? accountLabel = null)
    {
        if (!CanOpenWebsiteSettings) return;
        if (!string.IsNullOrWhiteSpace(accountLabel))
            AllSettings.KeyVault?.Websites.FocusAccountLabel(accountLabel);
        else
            AllSettings.KeyVault?.Websites.FocusSiteOrigin(siteOrigin);
        AllSettings.Category = SettingsCategory.KeyVaultWebsite;
        OpenAllSettingsCommand.Execute(null);
    }

    public bool CanEditFriend(MemberViewModel? member) =>
        !EditFriend.IsBusy && !FriendReceivers.IsSubmitting && ResolveContextFriend(member) is not null;

    public void RequestEditFriend(MemberViewModel member) => OpenContextFriendEditor(member);

    /// <summary>
    /// A pop-out window's friend editor: the dialog opens in that window, and the main window keeps its own
    /// conversation and branch. The clicked member is edited even when the main list holds another team's friends.
    /// </summary>
    public bool CanOpenFriendEditorFor(MemberViewModel? member) =>
        member is not null && !EditFriend.IsBusy && !FriendReceivers.IsSubmitting && ResolveWindowFriend(member) is not null;

    public void OpenFriendEditorFor(MemberViewModel member, Guid? teamId, GroupViewModel? group = null)
    {
        if (!CanOpenFriendEditorFor(member) || ResolveWindowFriend(member) is not { } friend) return;
        OpenFriendEditor(friend, teamId ?? SelectedGroup?.TeamId ?? serviceGroups.FirstOrDefault()?.TeamId, group);
    }

    /// <summary>
    /// The window presenting the editor is gone (its owner closed, which bypasses the dialog's Closing event):
    /// drop the editor state with it so the next request opens a fresh editor.
    /// </summary>
    public void CloseEditFriendWithHost() => IsEditFriendOpen = false;

    /// <summary>The team's friend instance when a loaded list has it, else the clicked member itself (it carries its own version).</summary>
    private MemberViewModel? ResolveWindowFriend(MemberViewModel member) =>
        ResolveContextFriend(member)
        ?? (member.AgentId is { } agentId && agentId != Guid.Empty && member.Version is > 0 ? member : null);

    public MemberViewModel? DetailMember
    {
        get => detailMember;
        set
        {
            if (SetProperty(ref detailMember, value))
            {
                DetailError = null;
                OnPropertyChanged(nameof(IsMemberDetailOpen));
                OnPropertyChanged(nameof(CanRemoveDetailMember));
            }
        }
    }

    public bool IsMemberDetailOpen => DetailMember is not null;

    public bool IsSettingsOpen
    {
        get => isSettingsOpen;
        set => SetProperty(ref isSettingsOpen, value);
    }

    /// <summary>The separate "全部设置" window; the view opens / activates it and resets this when it closes.</summary>
    public bool IsAllSettingsOpen
    {
        get => isAllSettingsOpen;
        set => SetProperty(ref isAllSettingsOpen, value);
    }

    public AllSettingsViewModel AllSettings { get; }

    public ICommand OpenAllSettingsCommand { get; }

    /// <summary>The separate global usage dashboard window; the view activates it and resets this when closed.</summary>
    public bool IsUsageDashboardOpen
    {
        get => isUsageDashboardOpen;
        set => SetProperty(ref isUsageDashboardOpen, value);
    }

    public UsageDashboardViewModel UsageDashboard { get; }

    public ICommand OpenUsageDashboardCommand { get; }

    private async Task<Guid?> ResolveTeamAsync()
    {
        var teamId = SelectedGroup?.TeamId ?? serviceGroups.FirstOrDefault()?.TeamId;
        if (teamId is null)
        {
            var teams = await gateway.AdminAsync(admin => admin.GetTeamsAsync());
            teamId = teams.Teams.FirstOrDefault()?.TeamId;
        }

        return teamId;
    }

    // A non-modal form belongs to its opening target, not the conversation selected later in the
    // main window. Every await that can precede another service call rechecks this scope.
    private sealed class DialogScope(long generation, Guid? teamId, GroupViewModel? group,
        IReadOnlyList<MemberViewModel> friends, Guid? friendsTeamId)
    {
        public long Generation { get; } = generation;
        public GroupViewModel? Group { get; } = group;
        public Guid? TeamId { get; set; } = teamId;
        public IReadOnlyList<MemberViewModel> Friends { get; set; } = friends;
        public Guid? FriendsTeamId { get; set; } = friendsTeamId;
        public bool Closed { get; set; }
    }

    private static string DialogScopeChanged => Loc.T("Shell.0072");

    private DialogScope CaptureDialogScope(GroupViewModel? group = null, Guid? team = null,
        IReadOnlyList<MemberViewModel>? friends = null) =>
        new(gateway.Generation, group?.TeamId ?? team ?? SelectedGroup?.TeamId ?? serviceGroups.FirstOrDefault()?.TeamId,
            group, friends ?? teamFriends.ToArray(), friends is null ? teamFriendsTeamId : team);

    private bool IsDialogScopeCurrent(DialogScope scope) => !scope.Closed && !isShuttingDown && scope.Generation == gateway.Generation;

    private void RequireDialogScope(DialogScope scope)
    {
        if (!IsDialogScopeCurrent(scope)) throw new InvalidOperationException(DialogScopeChanged);
    }

    private static void EndDialogScope(ref DialogScope? scope)
    {
        if (scope is not null) scope.Closed = true;
        scope = null;
    }

    private async Task<Guid?> ResolveDialogTeamAsync(DialogScope scope)
    {
        RequireDialogScope(scope);
        if (scope.TeamId is null)
        {
            var teams = await gateway.AdminAsync(admin => admin.GetTeamsAsync());
            RequireDialogScope(scope);
            scope.TeamId ??= teams.Teams.FirstOrDefault()?.TeamId;
        }
        return scope.TeamId;
    }

    private async Task<Guid> EnsureDialogTeamAsync(DialogScope scope)
    {
        var team = await ResolveDialogTeamAsync(scope);
        RequireDialogScope(scope);
        if (team is { } existing) return existing;
        var created = await gateway.AdminAsync(admin => admin.CreateTeamAsync(
            new CreateTeamCommand { Name = Loc.T("Shell.0073") },
            new CommandOptions { IdempotencyKey = "desktop-default-team-v1" }));
        RequireDialogScope(scope);
        return (scope.TeamId = created.Data.TeamId).Value;
    }

    private Task<Guid?> ResolveFriendsDialogTeamAsync() =>
        friendsScope is { } scope ? ResolveDialogTeamAsync(scope) : Task.FromResult<Guid?>(null);

    private Task<Guid> EnsureFriendsDialogTeamAsync() =>
        friendsScope is { } scope ? EnsureDialogTeamAsync(scope) : Task.FromException<Guid>(new InvalidOperationException(DialogScopeChanged));

    // The ordinary shell keeps one live friend list. A form opened for another team takes its own
    // snapshot instead of accidentally offering the selected conversation's friends.
    private async Task<IReadOnlyList<MemberViewModel>> GetDialogFriendsAsync(DialogScope scope,
        Guid team, IReadOnlyList<ConnectorView>? connectors = null, bool forceRefresh = false)
    {
        RequireDialogScope(scope);
        if (!forceRefresh)
        {
            if (teamFriendsTeamId == team)
            {
                scope.Friends = teamFriends.ToArray();
                scope.FriendsTeamId = team;
            }
            if (scope.FriendsTeamId is null || scope.FriendsTeamId == team) return scope.Friends;
        }
        var agents = await gateway.AdminAsync(admin => admin.GetTeamAgentsAsync(team));
        RequireDialogScope(scope);
        connectors ??= (await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(team))).Connectors;
        RequireDialogScope(scope);
        var byAgent = connectors.ToLookup(connector => connector.AgentId);
        scope.Friends = agents.Agents.Where(agent => !agent.Archived)
            .Select(agent => ContractMapping.ToFriend(agent, ResolvePreferredHarnessConnector(agent, byAgent), avatars)).ToArray();
        scope.FriendsTeamId = team;
        return scope.Friends;
    }

    private async Task RefreshFriendsDialogAsync(DialogScope scope, bool forceRefresh = false)
    {
        try
        {
            if (await ResolveDialogTeamAsync(scope) is { } team)
            {
                // Refresh this snapshot on open or after discovery even if the main chat changed teams.
                if (forceRefresh || scope.Friends.Count == 0 || scope.FriendsTeamId is { } known && known != team)
                    await GetDialogFriendsAsync(scope, team, forceRefresh: forceRefresh || scope.Friends.Count == 0);
                if (IsDialogScopeCurrent(scope))
                {
                    Discover.FriendsLoadError = null;
                    OnPropertyChanged(nameof(FriendsDialogFriends));
                }
            }
        }
        catch (Exception exception)
        {
            if (IsDialogScopeCurrent(scope))
                Discover.FriendsLoadError = Loc.F("Member.0039", UiError.From(exception).Message);
        }
    }

    /// <summary>Narrow windows hide the overview column and open it as a dialog instead.</summary>
    public bool IsCompact
    {
        get => isCompact;
        set
        {
            if (SetProperty(ref isCompact, value))
            {
                if (!value)
                {
                    IsOverviewOpen = false;
                }

                OnPropertyChanged(nameof(ShowsOverviewButton));
            }
        }
    }

    /// <summary>Group list shows names and latest messages instead of icons only.</summary>
    public bool IsRailExpanded
    {
        get => isRailExpanded;
        set
        {
            if (SetProperty(ref isRailExpanded, value) && value) _ = RefreshRailBranchesAsync();
        }
    }

    public bool IsOverviewOpen
    {
        get => isOverviewOpen;
        set => SetProperty(ref isOverviewOpen, value);
    }

    /// <summary>Floating tiles now work at every width via the chat header toggle, so the compact rail button stays hidden.</summary>
    public bool ShowsOverviewButton => false;

    internal OverviewTileLayoutStore TileLayoutStore => tileLayoutStore;

    public bool ShowsTilesToggle => false;
    public bool IsWorkspaceTileVisible => false;
    public bool IsTilesVisible => IsMembersTileVisible;
    private bool isMembersTileVisible;
    public bool IsMembersTileVisible
    {
        get => isMembersTileVisible;
        private set
        {
            if (SetProperty(ref isMembersTileVisible, value)) OnPropertyChanged(nameof(IsTilesVisible));
        }
    }

    public void ToggleTiles() { }
    public void HideWorkspaceTile() { }
    public void HideMembersTile() => IsMembersTileVisible = false;
    public void ShowMembersTile() => IsMembersTileVisible = true;

    /// <summary>Retired floating tile preference (kept always false for Phase 1 shell).</summary>
    public bool IsRightPanelPreferred
    {
        get => false;
        set { }
    }

    public string RightPanelTitle => IsDirectChat ? Loc.T("Shell.0074") : Loc.T("Shell.0075");

    public ICommand OpenWorkspaceCommand { get; }

    /// <summary>
    /// Left bar section: 会话 (every conversation by latest activity), 群聊 (group entries only) or
    /// 好友 (the center then shows the friend's profile).
    /// </summary>
    public RailSection Section
    {
        get => section;
        set
        {
            var wasFriends = IsFriendsSection;
            if (SetProperty(ref section, value))
            {
                OnPropertyChanged(nameof(IsConversationsSection));
                OnPropertyChanged(nameof(IsGroupsSection));
                OnPropertyChanged(nameof(IsChatSection));
                OnPropertyChanged(nameof(AddInSectionText));
                if (wasFriends != IsFriendsSection)
                {
                    OnPropertyChanged(nameof(IsFriendsSection));
                    ScheduleForegroundReport();
                }

                if (IsFriendsSection)
                {
                    HideMembersTile();
                    SelectedFriend ??= Friends.FirstOrDefault();
                }
            }
        }
    }

    public bool IsConversationsSection
    {
        get => Section == RailSection.Conversations;
        set
        {
            if (value)
            {
                Section = RailSection.Conversations;
            }
        }
    }

    public bool IsGroupsSection
    {
        get => Section == RailSection.Groups;
        set
        {
            if (value)
            {
                Section = RailSection.Groups;
            }
        }
    }

    /// <summary>Setting false leaves 好友 for 会话 (e.g. after opening a direct chat from a profile).</summary>
    public bool IsFriendsSection
    {
        get => Section == RailSection.Friends;
        set
        {
            if (value)
            {
                Section = RailSection.Friends;
            }
            else if (IsFriendsSection)
            {
                Section = RailSection.Conversations;
            }
        }
    }

    /// <summary>The center shows the open chat (会话 or 群聊), not a friend's profile.</summary>
    public bool IsChatSection => !IsFriendsSection;

    /// <summary>会话: every group and direct chat, newest activity first.</summary>
    public ICollectionView ConversationEntries => conversationEntries ??= CreateConversationEntries();

    /// <summary>群聊: the saved group entries only; direct chats live in 会话 and behind each friend.</summary>
    public ICollectionView GroupEntries => groupEntries ??= new ListCollectionView(Groups)
    {
        Filter = item => item is GroupViewModel { IsDirect: false }
    };

    /// <summary>The 群聊 list's selection: the open chat when it is a group; picking one opens it.</summary>
    public GroupViewModel? SelectedGroupEntry
    {
        get => SelectedGroup is { IsDirect: false } group ? group : null;
        set
        {
            // The list pushes null when the open chat is a direct one it does not contain; keep it open.
            if (value is not null)
            {
                SelectedGroup = value;
            }
        }
    }

    /// <summary>The 会话 list's selection: ignores the null it pushes while the open chat is not listed there.</summary>
    public GroupViewModel? SelectedConversationEntry
    {
        get => SelectedGroup is { IsListed: true } group ? group : null;
        set
        {
            if (value is not null)
            {
                SelectedGroup = value;
            }
        }
    }

    /// <summary>Pinned first (newest pin on top), then newest activity; entries removed with 删除会话 wait for new activity.</summary>
    private ListCollectionView CreateConversationEntries()
    {
        var view = new ListCollectionView(Groups)
        {
            IsLiveSorting = true,
            IsLiveFiltering = true,
            Filter = item => item is GroupViewModel { IsListed: true }
        };
        view.SortDescriptions.Add(new SortDescription(nameof(GroupViewModel.PinnedAt), ListSortDirection.Descending));
        view.SortDescriptions.Add(new SortDescription(nameof(GroupViewModel.LastActivityAt), ListSortDirection.Descending));
        view.LiveSortingProperties.Add(nameof(GroupViewModel.PinnedAt));
        // 2026-11-10 第三轮（Exia：“左边点击不同会话有时候会发生顺序重排，固定他们的位置”）：最近活动只在列表载入 / 增删时排序，
        // 打开会话、切分支或新消息都不再让行实时挪位；置顶仍立即生效。
        view.LiveFilteringProperties.Add(nameof(GroupViewModel.LastActivityAt));
        view.LiveFilteringProperties.Add(nameof(GroupViewModel.HiddenAt));
        return view;
    }

    /// <summary>
    /// Every friend in the team (from the team query). A friend who is in the open group is shown through
    /// the group's live instance, so status and runs stay current.
    /// </summary>
    public IReadOnlyList<MemberViewModel> Friends
    {
        get
        {
            var live = SelectedGroup?.Members.Where(member => member.AgentId is not null).ToDictionary(member => member.AgentId!.Value)
                ?? new Dictionary<Guid, MemberViewModel>();
            return teamFriends.Select(friend => live.GetValueOrDefault(friend.AgentId!.Value) ?? friend).ToList();
        }
    }

    /// <summary>The independently open discovery window keeps its original team's list.</summary>
    public IReadOnlyList<MemberViewModel> FriendsDialogFriends =>
        friendsScope is { } scope
            ? scope.FriendsTeamId is { } known && scope.TeamId is { } team && known != team ? [] : scope.Friends
            : Friends;

    public InviteFriendsViewModel InviteFriends { get; }

    public bool IsInviteOpen
    {
        get => isInviteOpen;
        set
        {
            if (value) inviteScope ??= CaptureDialogScope(SelectedGroup);
            else EndDialogScope(ref inviteScope);
            if (SetProperty(ref isInviteOpen, value))
            {
                OnPropertyChanged(nameof(InviteTargetGroup));
                OnPropertyChanged(nameof(InviteTargetName));
            }
        }
    }

    public GroupViewModel? InviteTargetGroup => inviteScope?.Group;
    public string? InviteTargetName => InviteTargetGroup?.Name;

    public ICommand OpenInviteCommand { get; }

    public bool SupportsDecisionApi => gateway.SupportsDecisionApi;

    public bool IsBrowserUseEnabled => AllSettings.IsBrowserUseEnabled && gateway.SupportsBrowserPreviews;

    public bool ShowsDecisionGroupTool => ShowsGroupTools && gateway.SupportsDecisionApi && AllSettings.IsDecisionApiEnabled && SelectedGroup is { ProjectId: not null };

    private bool CanOpenDecisionRules(GroupViewModel? group) =>
        gateway.SupportsDecisionApi && AllSettings.IsDecisionApiEnabled && group is { ProjectId: not null, IsDirect: false, IsTaskConversation: false };

    internal Decisions.DecisionProjectRulesViewModel? CreateDecisionProjectRules(GroupViewModel group)
    {
        if (!CanOpenDecisionRules(group) || group.ProjectId is not { } projectId) return null;
        var model = new Decisions.DecisionProjectRulesViewModel(
            gateway,
            projectId,
            group.TeamId,
            group.Name,
            () => group.PinnedBranchId ?? group.Branches?.ViewedBranchId ?? group.RailBranches.FirstOrDefault(row => row.IsActive)?.BranchId,
            isInGroup: agentId => group.AvatarMembers.Any(member => member.AgentId == agentId));
        void OnRulesChanged(int version) => model.OnRulesChanged(version);
        void OnBranchChanged() => _ = model.RefreshAsync();
        group.DecisionRulesChanged += OnRulesChanged;
        group.ViewedBranchChanged += OnBranchChanged;
        model.WindowClosed += () =>
        {
            group.DecisionRulesChanged -= OnRulesChanged;
            group.ViewedBranchChanged -= OnBranchChanged;
        };
        return model;
    }

    public GroupSettingsViewModel GroupSettings { get; }

    /// <summary>Manage the pinned group and its members without changing the active conversation.</summary>
    public bool IsGroupSettingsOpen
    {
        get => isGroupSettingsOpen;
        set
        {
            if (value) groupSettingsScope ??= CaptureDialogScope(GroupSettings.Group ?? SelectedGroup);
            else EndDialogScope(ref groupSettingsScope);
            SetProperty(ref isGroupSettingsOpen, value);
        }
    }

    public ICommand OpenGroupSettingsCommand { get; }

    public ICommand OpenContextDetailCommand { get; }

    public ICommand CloseGroupSettingsCommand { get; }

    public AccessSetupViewModel Access { get; }

    public bool IsAccessOpen
    {
        get => isAccessOpen;
        private set => SetProperty(ref isAccessOpen, value);
    }

    public ICommand OpenAccessCommand { get; }

    public ICommand CloseAccessCommand { get; }

    public EditFriendViewModel EditFriend { get; }

    public FriendReceiversViewModel FriendReceivers { get; }

    public FriendModelSettingsViewModel FriendModelSettings { get; }

    public bool IsEditFriendOpen
    {
        get => isEditFriendOpen;
        private set
        {
            // Closing without saving (or after saving) drops a picked picture that was never sent.
            if (SetProperty(ref isEditFriendOpen, value) && !value)
            {
                EndDialogScope(ref editFriendScope);
                EditFriend.ConversationReceiver = null;
                EditFriend.DiscardUnsavedAvatar();
                FriendModelSettings.Close();
                FriendReceivers.Close();
            }
        }
    }

    public DeleteConfirmViewModel DeleteConfirm { get; }

    /// <summary>The "really delete?" box for a group or a friend (a 会话 entry is removed without asking).</summary>
    public bool IsDeleteConfirmOpen
    {
        get => isDeleteConfirmOpen;
        private set => SetProperty(ref isDeleteConfirmOpen, value);
    }

    public ICommand CloseDeleteConfirmCommand { get; }

    /// <summary>会话 menu: pin to the top / unpin.</summary>
    public ICommand TogglePinCommand { get; }

    /// <summary>会话 menu "删除会话": only the entry goes; new messages bring it back.</summary>
    public ICommand HideConversationCommand { get; }

    /// <summary>群聊 menu and 群设置 "删除群聊": archives the group after confirmation.</summary>
    public ICommand DeleteGroupCommand { get; }

    /// <summary>Archives a friend selected in Friends & discovery after confirmation.</summary>
    public ICommand DeleteFriendCommand { get; }

    /// <summary>A conversation left the lists (group deleted, friend deleted); the view closes its pop-out window.</summary>
    public event Action<GroupViewModel>? ConversationRemoved;

    public ICommand OpenEditFriendCommand { get; }

    /// <summary>Edits the friend identified by the right-clicked direct conversation or friend row.</summary>
    public ICommand OpenContextFriendEditorCommand { get; }

    public ICommand RefreshFriendProfileCommand { get; }
    public ICommand CloseEditFriendCommand { get; }

    public ICommand CloseInviteCommand { get; }
    public ICommand RefreshInviteCommand { get; }

    public ICommand RemoveFromGroupCommand { get; }

    /// <summary>Shown inside the friend dialog when an action there fails.</summary>
    public string? DetailError
    {
        get => detailError;
        private set => SetProperty(ref detailError, value);
    }

    public bool CanRemoveDetailMember => CanRemoveFromGroup(DetailMember);

    public MemberViewModel? SelectedFriend
    {
        get => selectedFriend;
        set
        {
            if (SetProperty(ref selectedFriend, value))
            {
                FriendThoughts.Friend = value;
            }
        }
    }

    /// <summary>The friend profile's activity thought preference and clearing historical thoughts.</summary>
    public FriendThoughtsViewModel FriendThoughts { get; }

    public string AddInSectionText => IsFriendsSection ? Loc.T("Shell.0076") : Loc.T("Shell.0077");

    public ICommand AddInSectionCommand { get; }

    public ICommand OpenFriendDetailCommand { get; }

    /// <summary>"发现好友": announced receivers, receiver credentials, manual add and connection records.</summary>
    public DiscoverFriendsViewModel Discover { get; }

    /// <summary>Right panel tab: 全景 / 群资源. Switching to the folder page starts reading it.</summary>
    public bool IsResourcesTab
    {
        get => rightTab == 1;
        set => CheckRightTab(1, value);
    }

    public bool IsOverviewTab
    {
        get => rightTab == 0;
        set => CheckRightTab(0, value);
    }

    /// <summary>Radio buttons push "false" to the others when one is checked; only "true" picks a page.</summary>
    private void CheckRightTab(int tab, bool checked_)
    {
        if (checked_)
        {
            SetRightTab(tab);
        }
    }

    private void SetRightTab(int value)
    {
        if (rightTab == value)
        {
            return;
        }

        rightTab = value;
        OnPropertyChanged(nameof(IsOverviewTab));
        OnPropertyChanged(nameof(IsResourcesTab));
        LoadRightTab();
    }

    /// <summary>Reads the current group's artifacts and folder tree.</summary>
    private void LoadRightTab()
    {
        if (rightTab == 1)
        {
            _ = connection?.LoadResourcesAsync();
            _ = SelectedGroup?.Resources.LoadTreeAsync();
        }
    }

    public CreateGroupViewModel CreateGroup { get; }

    public bool IsCreateGroupOpen
    {
        get => isCreateGroupOpen;
        set
        {
            if (value) createGroupScope ??= CaptureDialogScope();
            else EndDialogScope(ref createGroupScope);
            SetProperty(ref isCreateGroupOpen, value);
        }
    }

    /// <summary>"手动添加" inside 发现好友: name + initial role, for a Harness without a receiver.</summary>
    public AddFriendViewModel AddFriend { get; }

    /// <summary>The 发现好友 dialog; discoveries are polled only while it is open.</summary>
    public bool IsFriendsOpen
    {
        get => isFriendsOpen;
        set
        {
            if (value) friendsScope ??= CaptureDialogScope(SelectedGroup);
            else EndDialogScope(ref friendsScope);
            if (!SetProperty(ref isFriendsOpen, value))
            {
                return;
            }

            if (value)
            {
                friendsRoles.Set([]);
                Discover.Open();
                _ = RefreshFriendsDialogAsync(friendsScope!);
            }
            else
            {
                Discover.Close();
            }
            OnPropertyChanged(nameof(FriendsDialogFriends));
        }
    }

    public ICommand OpenMemberCommand { get; }

    public ICommand CloseMemberCommand { get; }

    public ICommand ToggleSettingsCommand { get; }

    public ICommand CloseSettingsCommand { get; }

    public ICommand ToggleOverviewCommand { get; }

    public ICommand CloseOverviewCommand { get; }

    public ICommand ToggleRailCommand { get; }

    public ICommand SelectRunCommand { get; }

    public ICommand RetryCommand { get; }

    public ICommand OpenCreateGroupCommand { get; }

    public ICommand OpenCreateGroupForFriendCommand { get; }

    public RemoteDirectoryPickerViewModel CreateRemoteDirectoryPicker(ConnectorOption connector, string? initialPath = null) =>
        new(gateway, connector, initialPath);

    public ICommand CloseCreateGroupCommand { get; }

    public ICommand OpenFriendsCommand { get; }

    public ICommand CloseFriendsCommand { get; }

    /// <summary>Follows the open group's member list so the friend list and selection stay current.</summary>
    private void ObserveFriends(GroupViewModel? group)
    {
        if (observedGroup is not null)
        {
            observedGroup.PropertyChanged -= OnObservedGroupChanged;
        }

        observedGroup = group;
        if (group is not null)
        {
            group.PropertyChanged += OnObservedGroupChanged;
        }

        RefreshFriends();
    }

    private void OnObservedGroupChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName == nameof(GroupViewModel.Members))
        {
            RefreshFriends();
        }
    }

    private void RefreshFriends()
    {
        if (IsRailTransitioning)
        {
            railPendingFriendsRefresh = true;
            return;
        }

        OnPropertyChanged(nameof(Friends));
        var keep = SelectedFriend;
        SelectedFriend = Friends.FirstOrDefault(friend => friend == keep || (friend.AgentId is not null && friend.AgentId == keep?.AgentId))
            ?? Friends.FirstOrDefault();
        CommandManager.InvalidateRequerySuggested();
    }

    private bool initialized;

    /// <summary>Called once by the window after it is shown (on the UI thread).</summary>
    public async Task InitializeAsync()
    {
        if (initialized) return;
        initialized = true;
        dispatcher = Dispatcher.CurrentDispatcher;
        mentionReader = new IncomingMentionReader(gateway, dispatcher, group => !isShuttingDown && serviceGroups.Contains(group));
        if (UiState is { } uiState)
        {
            // Read once, off the Dispatcher, before any conversation is listed.
            uiSnapshot = await uiState.LoadAsync();
            if (isShuttingDown) return;
            RestoreBranchDrafts();
            startupWindows = uiSnapshot;
        }

        StartDayClock();
        StartFriendsClock();
        if (server is not null)
        {
            server.PropertyChanged += OnServerPropertyChanged;
            server.Switching += OnServerSwitching;
            server.Connected += OnServerConnected;
            if (Update.ShouldOpenOnStartup)
            {
                OpenUpdateSettings();
            }

            if (!server.IsConnected)
            {
                // Nothing to read yet: the window stays usable and loads when the connection succeeds.
                IsLoading = false;
                // Also when the saved proxy setting is unusable: the connection is held until the user picks a method again.
                if (server.State is ServerConnectionState.NotConfigured or ServerConnectionState.ConnectionBlocked)
                {
                    if (!Update.ShouldOpenOnStartup)
                    {
                        OpenServerSettings();
                    }
                    if (Update.ShouldAutoCheckWithoutServer)
                    {
                        Update.ScheduleAutoCheckIfNeeded();
                    }
                }
                else if (server.State is ServerConnectionState.Incompatible)
                {
                    Update.ScheduleAutoCheckIfNeeded();
                }

                return;
            }

            Update.ScheduleAutoCheckIfNeeded();
        }

        await LoadProjectsAsync(select: null);
        await LoadFriendsAsync();
    }

    private void OnServerPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName == nameof(ServerConnection.State))
        {
            OnPropertyChanged(nameof(IsServerConnected));
            OnPropertyChanged(nameof(ShowFirstRun));
            OnPropertyChanged(nameof(ShowServerSetup));
            OnPropertyChanged(nameof(SupportsDecisionApi));
            OnPropertyChanged(nameof(IsBrowserUseEnabled));
            OnPropertyChanged(nameof(ShowsDecisionGroupTool));
            AllSettings.DecisionProviders?.OnConnectionChanged();
            AllSettings.DecisionPresets?.OnConnectionChanged();
            AllSettings.ServerProxy?.OnConnectionChanged();
            AllSettings.OnConnectionChanged();
            ApplyUnifiedExtensionsCapability();
            CommandManager.InvalidateRequerySuggested();
            if (server?.State == ServerConnectionState.Incompatible)
            {
                Update.ScheduleAutoCheckIfNeeded();
            }
        }
        else if (eventArgs.PropertyName == nameof(ServerConnection.Endpoint))
        {
            Update.OnServerChanged(serverAddressChanged: false);
        }
    }

    /// <summary>
    /// The connection is about to move to a new generation. Another server: everything from the old one
    /// leaves (groups with their connections, watchers, drafts and unread; friends; foreground reports), and
    /// results still in flight are dropped by the generation check. Same server, new token: content stays
    /// and is resynchronised after the new generation connects.
    /// </summary>
    private void OnServerSwitching(bool serverChanged)
    {
        if (isShuttingDown)
        {
            return;
        }

        Update.OnServerChanged(serverChanged);
        reportedForeground.Clear();
        CloseScopedDialogs();
        if (serverChanged)
        {
            startupWindows = null;
            ResetForAnotherServer();
        }
    }

    /// <summary>Usable again (first connect, reconnect, or a new endpoint): reload, resync and re-report.</summary>
    private async void OnServerConnected(bool instanceChanged)
    {
        if (isShuttingDown)
        {
            return;
        }

        Update.ScheduleAutoCheckIfNeeded();

        if (instanceChanged)
        {
            ResetForAnotherServer();
        }

        ServiceError = null;
        ApplyAttachmentLimits();
        OnPropertyChanged(nameof(SupportsDecisionApi));
        OnPropertyChanged(nameof(IsBrowserUseEnabled));
        OnPropertyChanged(nameof(ShowsDecisionGroupTool));
        AllSettings.DecisionProviders?.OnConnectionChanged();
        AllSettings.DecisionPresets?.OnConnectionChanged();
        AllSettings.ServerProxy?.OnConnectionChanged();
        AllSettings.OnConnectionChanged();
        ApplyUnifiedExtensionsCapability();
        // The service drops this desktop's foreground branches when the old desktop session lapses; report them again.
        reportedForeground.Clear();
        await LoadProjectsAsync(select: SelectedGroup?.ProjectId);
        if (connection is { IsLoaded: true })
        {
            await connection.ResyncAsync();
        }

        await LoadFriendsAsync();
        _ = ReportForegroundAsync();
    }

    private void ResetForAnotherServer()
    {
        CancelRailBranchTip();
        CloseScopedDialogs();
        ++friendsLoadSequence;
        foreach (var group in serviceGroups.ToList())
        {
            RemoveConversation(group);
        }

        SelectedGroup = null;
        DetailMember = null;
        SelectedFriend = null;
        teamFriends = [];
        teamFriendsTeamId = null;
        RefreshFriends();
        ServiceError = null;
        AllSettings.DecisionProviders?.Reset();
        AllSettings.DecisionPresets?.Reset();
        AllSettings.ServerProxy?.Reset();
        AllSettings.OnConnectionChanged();
        ApplyUnifiedExtensionsCapability();
        OnPropertyChanged(nameof(SupportsDecisionApi));
        OnPropertyChanged(nameof(IsBrowserUseEnabled));
        OnPropertyChanged(nameof(ShowsDecisionGroupTool));
        OnPropertyChanged(nameof(ShowServerSetup));
    }

    private void CloseScopedDialogs()
    {
        // Credentials and forms opened on a previous service generation must not be submitted
        // to its replacement, even if an asynchronously completed load arrives afterwards.
        Views.Preview.BrowserPreviewWindow.CloseFor(gateway);
        IsCreateGroupOpen = false;
        IsInviteOpen = false;
        IsGroupSettingsOpen = false;
        IsFriendsOpen = false;
        IsEditFriendOpen = false;
        IsDeleteConfirmOpen = false;
        IsAccessOpen = false;
        Access.Reset();
    }

    /// <summary>
    /// Friends outside the open group have no live connection, so their connection dot is re-read from
    /// the team every 30 s while the window is visible, and re-evaluated in between so "recently seen"
    /// expires on time. Existing items are updated in place: selection, focus and scroll stay.
    /// </summary>
    private void StartFriendsClock()
    {
        friendsClock = new DispatcherTimer(DispatcherPriority.Background) { Interval = FriendsRefreshInterval };
        friendsClock.Tick += (_, _) =>
        {
            foreach (var friend in teamFriends)
            {
                friend.RefreshConnection();
            }

            if (!isInBackground)
            {
                _ = LoadFriendsAsync(quiet: true);
            }
        };
        friendsClock.Start();
    }

    /// <summary>Relative day labels ("今天" / "昨天") are refreshed when the date turns, checked once a minute.</summary>
    private void StartDayClock()
    {
        dayClock = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(1) };
        dayClock.Tick += (_, _) =>
        {
            if (DateTime.Today == today)
            {
                return;
            }

            today = DateTime.Today;
            foreach (var group in serviceGroups)
            {
                group.RefreshDayLabels();
            }
        };
        dayClock.Start();
    }

    /// <summary>
    /// Reads the team's friends; the team is the open group's, else the first team the hub has. Friends
    /// already listed are updated in place, and the list itself is replaced only when who is in it
    /// changed. <paramref name="quiet"/> (the periodic re-read) does not raise the service error banner.
    /// </summary>
    private async Task LoadFriendsAsync(bool quiet = false)
    {
        var sequence = ++friendsLoadSequence;
        var generation = gateway.Generation;
        try
        {
            var teamId = SelectedGroup?.TeamId ?? serviceGroups.FirstOrDefault()?.TeamId;
            if (teamId is null)
            {
                var teams = await gateway.AdminAsync(admin => admin.GetTeamsAsync());
                if (generation != gateway.Generation) return;
                teamId = teams.Teams.FirstOrDefault()?.TeamId;
            }

            IReadOnlyList<MemberViewModel> next;
            if (teamId is not { } team)
            {
                next = [];
            }
            else
            {
                var agents = await gateway.AdminAsync(admin => admin.GetTeamAgentsAsync(team));
                if (generation != gateway.Generation) return;
                var connectors = await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(team));
                // Per friend, prefer the saved default receiver when active; otherwise the most recently seen harness connector.
                var byAgent = connectors.Connectors.ToLookup(connector => connector.AgentId);
                var known = teamFriends.Where(friend => friend.AgentId is not null).ToDictionary(friend => friend.AgentId!.Value);
                if (sequence != friendsLoadSequence || generation != gateway.Generation)
                {
                    // A later read started meanwhile; its result wins.
                    return;
                }

                next = agents.Agents
                    .Where(agent => !agent.Archived)
                    .Select(agent =>
                    {
                        var connector = ResolvePreferredHarnessConnector(agent, byAgent);
                        if (known.TryGetValue(agent.AgentId, out var existing))
                        {
                            ContractMapping.UpdateFriend(existing, agent, connector, avatars);
                            return existing;
                        }

                        return ContractMapping.ToFriend(agent, connector, avatars);
                    })
                    .ToList();
            }

            if (sequence != friendsLoadSequence || generation != gateway.Generation)
            {
                return;
            }

            var changed = !next.SequenceEqual(teamFriends);
            teamFriends = next;
            teamFriendsTeamId = teamId;
            if (friendsScope is { } scope && IsDialogScopeCurrent(scope) && scope.TeamId == teamId)
            {
                scope.Friends = next;
                scope.FriendsTeamId = teamId;
                OnPropertyChanged(nameof(FriendsDialogFriends));
            }
            // The friends list may display a group's live member instance. Lifetime costs and default receiver links
            // are independent of that route and also refresh when no group event/runtime changed.
            var friendByAgent = next.Where(friend => friend.AgentId is not null)
                .ToDictionary(friend => friend.AgentId!.Value);
            foreach (var member in serviceGroups.SelectMany(group => group.Members)
                         .Concat(new[] { SelectedFriend, DetailMember }.OfType<MemberViewModel>()))
            {
                if (member.AgentId is { } id && friendByAgent.TryGetValue(id, out var friendData))
                {
                    member.UpdateLifetimeCost(friendData.LifetimeCost);
                    // Quota is account-level too: refresh group members even when no group event arrived (receiver-quotas.md §4).
                    member.UpdateQuota(friendData.QuotaView);
                    member.SetDefaultConnectorId(friendData.DefaultConnectorId);
                }
            }
            LinkDirectPeers();
            if (teamId is { } loadedTeam)
            {
                SyncGroupAvatarFriends(loadedTeam);
            }
            if (changed || !quiet)
            {
                RefreshFriends();
            }
        }
        catch (Exception exception)
        {
            if (!quiet)
            {
                ServiceError = UiError.From(exception);
            }
        }
    }

    /// <summary>Direct conversation entries show their friend's avatar from the team's friend instance.</summary>
    private void LinkDirectPeers()
    {
        var byId = teamFriends.Where(friend => friend.AgentId is not null).ToDictionary(friend => friend.AgentId!.Value);
        foreach (var group in serviceGroups.Where(group => group.IsDirect))
        {
            group.DirectPeer = group.DirectAgentId is { } agentId ? byId.GetValueOrDefault(agentId) : null;
        }
    }

    /// <summary>
    /// A rail avatar's hover card is about to open: a group that is not open has no members loaded, so read
    /// them (this group's receiver runtime and quota, no runs) for the card.
    /// </summary>
    public void PrepareRailTip(GroupViewModel group)
    {
        if (group.ProjectId is not { } projectId || !group.NeedsRailTipRead(DateTimeOffset.UtcNow))
        {
            return;
        }

        _ = ReadRailTipAsync(group, projectId);
    }

    private async Task ReadRailTipAsync(GroupViewModel group, Guid projectId)
    {
        var version = group.BeginRailTipRead();
        IReadOnlyList<MemberViewModel>? read = null;
        try
        {
            var result = await gateway.QueryAsync((queries, token) => queries.GetMembersAsync(projectId, token), CancellationToken.None);
            read = result.Members.Where(member => !member.Archived && MemberVisibility.IsOrdinary(member))
                .Select(member => ContractMapping.ToMember(member, [], avatars)).ToArray();
        }
        catch (Exception)
        {
            // The card says the read failed; the next hover tries again.
        }

        group.CompleteRailTipRead(read, DateTimeOffset.UtcNow, version);
    }

    /// <summary>
    /// One successful friends read belongs to one team. Point that team's unopened groups at the refreshed
    /// friend instances (an empty list clears the montage); never touch another team's groups, and leave
    /// everything alone when the read failed (the caller only invokes this after a successful read).
    /// </summary>
    private void SyncGroupAvatarFriends(Guid teamId) =>
        GroupAvatarSync.Apply(serviceGroups, teamId, teamFriends, connectedGroup);

    /// <summary>
    /// A friend's name or picture changed, or members were invited. Groups that are not open get no event for
    /// that, so their default avatars are recomposed from one fresh read of their friends (2026-11-08).
    /// </summary>
    private async Task RefreshGroupAvatarsAsync(GroupViewModel? invitedGroup = null)
    {
        var generation = gateway.Generation;
        foreach (var group in serviceGroups.ToArray())
        {
            if (generation != gateway.Generation) return;
            if (group.ProjectId is not { } projectId || ReferenceEquals(group, connectedGroup))
            {
                continue;
            }

            try
            {
                var result = await gateway.QueryAsync((queries, token) => queries.GetMembersAsync(projectId, token), CancellationToken.None);
                if (generation != gateway.Generation) return;
                var ordinary = result.Members.Where(member => !member.Archived && MemberVisibility.IsOrdinary(member)).ToArray();
                // An unopened chat has no live roster. Refresh its management pane without reloading the draft.
                if (ReferenceEquals(group, invitedGroup) && group.Members.Count == 0)
                    group.CompleteRailTipRead(ordinary.Select(member => ContractMapping.ToMember(member, [], avatars)).ToArray(), DateTimeOffset.UtcNow);
                var members = ordinary.Select(member => teamFriends.FirstOrDefault(friend => friend.AgentId == member.AgentId)
                        ?? ContractMapping.ToMember(member, [], avatars))
                    .ToArray();
                group.SetAvatarMembers(members);
            }
            catch (Exception)
            {
                // Keep the previous montage; the next member event or reconnect fills it in.
            }
        }
    }

    /// <summary>A receiver became a friend: it emits no project event, so reload the friends explicitly.</summary>
    private async Task OnReceiverAcceptedAsync(Guid agentId)
    {
        var scope = friendsScope;
        await LoadFriendsAsync();
        if (scope is { } acceptedScope && IsDialogScopeCurrent(acceptedScope) && acceptedScope.TeamId is { } team && team != teamFriendsTeamId)
        {
            await RefreshFriendsDialogAsync(acceptedScope, forceRefresh: true);
        }
        if (scope is not null && !IsDialogScopeCurrent(scope)) return;
        if (connection is not null)
        {
            await connection.RefreshAsync();
        }
    }

    /// <summary>"查看资料" after adding a friend: switch to 好友 and select them.</summary>
    private void OpenFriendProfile(Guid agentId)
    {
        if (FriendsDialogFriends.FirstOrDefault(friend => friend.AgentId == agentId) is not { } friend)
        {
            return;
        }

        // An accepted friend may belong to the still-open discovery window's original team.
        // Its profile uses the actual friend rather than silently selecting a row in another team.
        if (friendsScope?.TeamId != teamFriendsTeamId)
        {
            DetailMember = friend;
            return;
        }
        IsFriendsOpen = false;
        Section = RailSection.Friends;
        SelectedFriend = friend;
    }

    /// <summary>Only a friend who is currently in the open group can receive access to that group.</summary>
    private bool CanOpenAccess() =>
        IsAccessOpen || SelectedFriend?.AgentId is not null;

    private async Task OpenAccessAsync(MemberViewModel? target = null, Guid? targetTeam = null)
    {
        if (IsAccessOpen)
        {
            OnPropertyChanged(nameof(IsAccessOpen));
            return;
        }
        if ((target ?? SelectedFriend) is not { AgentId: not null } friend || Access.IsBusy)
        {
            return;
        }

        var generation = gateway.Generation;
        var group = targetTeam is { } teamOverride && SelectedGroup?.TeamId != teamOverride ? null : SelectedGroup;
        var teamId = targetTeam ?? group?.TeamId;
        if (teamId is null)
        {
            var teams = await gateway.AdminAsync(admin => admin.GetTeamsAsync());
            teamId = teams.Teams.FirstOrDefault()?.TeamId;
        }
        if (generation != gateway.Generation || isShuttingDown || IsAccessOpen) return;

        if (teamId is not { } team)
        {
            ServiceError = UiError.From(new InvalidOperationException(Loc.T("Shell.0078")));
            return;
        }

        // Only a group this friend is actually in may be granted here; a direct chat or an unrelated
        // group selected elsewhere must not be. Direct chats grant a connector explicitly (OpenDirectConversation).
        var inGroup = group is { IsDirect: false } && group.Members.Any(member => member.AgentId == friend.AgentId);
        // Receivers report per conversation, so the open chat (group or direct) shows its own receiver state.
        var chatMember = group?.Members.FirstOrDefault(member => member.AgentId == friend.AgentId);
        Access.SetContext(friend, inGroup ? group!.ProjectId : null, team, inGroup ? group!.Name : Loc.T("Shell.0079"), chatMember?.Receiver);
        IsAccessOpen = true;
        await Access.LoadAsync();
    }

    private void CloseAccess()
    {
        if (Access.IsBusy)
        {
            return;
        }

        IsAccessOpen = false;
        Access.Reset();
    }

    private bool CanOpenEditFriend() =>
        IsEditFriendOpen || SelectedFriend is { AgentId: not null, Version: > 0 };

    private void OpenEditFriend()
    {
        if (IsEditFriendOpen)
        {
            OnPropertyChanged(nameof(IsEditFriendOpen));
            return;
        }
        if (SelectedFriend is not { } friend || !CanOpenEditFriend())
        {
            return;
        }

        OpenFriendEditor(friend, SelectedGroup?.TeamId ?? serviceGroups.FirstOrDefault()?.TeamId, SelectedGroup);
    }

    /// <summary>The live instance when the conversation is open (it carries this chat's runs), else the team's friend.</summary>
    private MemberViewModel? ResolveContextDetail(object? parameter) => parameter switch
    {
        GroupViewModel { IsDirect: true } group => group.DirectFriend ?? group.DirectPeer,
        MemberViewModel friend => friend,
        _ => null
    };

    private MemberViewModel? ResolveContextFriend(object? parameter)
    {
        // Never fall back to SelectedFriend/SelectedGroup: a context menu can be
        // opened on a different row without changing the current selection.
        var agentId = parameter switch
        {
            GroupViewModel { IsDirect: true, ProjectId: { } projectId, DirectAgentId: { } directId }
                when projectId != Guid.Empty && directId != Guid.Empty => directId,
            MemberViewModel { AgentId: { } friendId } when friendId != Guid.Empty => friendId,
            _ => (Guid?)null
        };
        if (agentId is not { } id) return null;
        if (parameter is MemberViewModel row && friendsScope is { } scope && scope.Friends.Contains(row))
            return scope.Friends.FirstOrDefault(friend => friend.AgentId == id && friend.Version > 0);
        return teamFriends.FirstOrDefault(friend => friend.AgentId == id && friend.Version > 0)
            ?? friendsScope?.Friends.FirstOrDefault(friend => friend.AgentId == id && friend.Version > 0);
    }

    private void OpenContextFriendEditor(object? parameter)
    {
        if (EditFriend.IsBusy || FriendReceivers.IsSubmitting || ResolveContextFriend(parameter) is not { } friend) return;
        if (parameter is MemberViewModel row && friendsScope is { } scope && scope.Friends.Contains(row))
        {
            OpenFriendEditor(friend, scope.TeamId, scope.Group);
            return;
        }

        var group = parameter as GroupViewModel;
        if (parameter is MemberViewModel member && SelectedGroup?.Members.Contains(member) == true)
            group = SelectedGroup;
        OpenFriendEditor(friend, group?.TeamId ?? SelectedGroup?.TeamId ?? serviceGroups.FirstOrDefault()?.TeamId, group);
    }

    // The directory has already resolved any unsaved edits. Keep the same editor and its role list.
    internal void SwitchFriendEditor(MemberViewModel row)
    {
        if (!CloseEditFriendCommand.CanExecute(null) || ResolveContextFriend(row) is not { } friend) return;
        // Reverting the open editor also works without the directory. Preserve its original branch.
        if (IsEditFriendOpen && EditFriend.AgentId == friend.AgentId &&
            editFriendScope is { } current && IsDialogScopeCurrent(current))
        {
            var receiver = EditFriend.ConversationReceiver;
            receiver?.DiscardDraft();
            LoadFriendEditor(friend, current.TeamId, receiver);
            return;
        }
        if (friendsScope is { } scope && IsDialogScopeCurrent(scope) && scope.Friends.Contains(friend))
            LoadFriendEditor(friend, scope.TeamId, CreateFriendReceiver(friend, scope.TeamId, scope.Group));
    }

    private void OpenFriendEditor(MemberViewModel friend, Guid? teamId, GroupViewModel? group)
    {
        if (IsEditFriendOpen)
        {
            OnPropertyChanged(nameof(IsEditFriendOpen));
            return;
        }
        if (EditFriend.IsBusy || EditFriend.IsImporting || FriendModelSettings.IsSubmitting) return;
        LoadFriendEditor(friend, teamId, CreateFriendReceiver(friend, teamId, group));
    }

    // The directory owns its opening conversation. A different selected chat, even one containing
    // the same friend, must never supply the membership, branch or workspace for this edit.
    private static ConversationReceiverPickerViewModel? CreateFriendReceiver(
        MemberViewModel friend, Guid? teamId, GroupViewModel? group)
    {
        if (teamId is null || group is null || group.TeamId != teamId || group.FindCurrentMember(friend) is not { } current ||
            current.AgentId != friend.AgentId || group.Branches is not { } branches ||
            !branches.CanConfigureReceiver(current)) return null;

        var failure = group.WorkspaceFailures.FirstOrDefault(row => row.MembershipId == current.MembershipId);
        var receiver = failure?.CreateRecoveryPicker(() => branches.CanConfigureReceiver(current))
            ?? branches.CreateReceiverPicker(current);
        if (receiver is not null)
        {
            receiver.SetDefaultConnectorId(friend.DefaultConnectorId);
            receiver.ConversationLabel = receiver.ScopeKey.BranchId is { } branch && branches.TitleOf(branch) is { } title
                ? $"{group.Name} · {title}" : group.Name;
        }
        return receiver;
    }

    private void LoadFriendEditor(MemberViewModel friend, Guid? teamId, ConversationReceiverPickerViewModel? receiver = null)
    {
        var keepRoles = teamId is not null && editFriendScope is { } prior && prior.TeamId == teamId && IsDialogScopeCurrent(prior);
        EndDialogScope(ref editFriendScope);
        editFriendScope = CaptureDialogScope(team: teamId);
        if (!keepRoles) editFriendRoles.Set([]);
        EditFriend.ConversationReceiver = receiver;
        EditFriend.Load(friend);
        IsEditFriendOpen = true;
        var connectors = teamId is { } team ? gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(team)) : null;
        _ = FriendReceivers.OpenAsync(friend.AgentId!.Value, teamId, friend.Name, friend.DefaultConnectorId, connectors);
        _ = FriendModelSettings.OpenAsync(friend.AgentId!.Value, teamId, friend.DefaultConnectorId, connectors);
        _ = editFriendRoles.RefreshAsync(teamId);
    }

    private async Task OnFriendAgentUpdatedAsync(AgentAdminView updated)
    {
        if (IsEditFriendOpen && EditFriend.AgentId == updated.AgentId)
        {
            EditFriend.SyncExpectedVersion(updated.Version);
        }

        foreach (var member in teamFriends
                     .Concat(friendsScope?.Friends ?? [])
                     .Concat(serviceGroups.SelectMany(group => group.Members))
                     .Concat(new[] { SelectedFriend, DetailMember }.OfType<MemberViewModel>()))
        {
            if (member.AgentId == updated.AgentId)
            {
                member.SetDefaultConnectorId(updated.DefaultConnectorId);
            }
        }

        FriendModelSettings.SetDefaultConnectorId(updated.DefaultConnectorId, selectIfPresent: updated.DefaultConnectorId is not null);
        if (EditFriend.AgentId == updated.AgentId)
            EditFriend.ConversationReceiver?.SetDefaultConnectorId(updated.DefaultConnectorId);
        await LoadFriendsAsync();
        if (friendsScope is { } scope && IsDialogScopeCurrent(scope))
        {
            await RefreshFriendsDialogAsync(scope, forceRefresh: true);
        }
        if (SelectedGroup is { IsDirect: true } group && group.DirectAgentId == updated.AgentId)
        {
            await RefreshDirectSetupAsync(group);
        }
    }

    private static ConnectorView? ResolvePreferredHarnessConnector(AgentAdminView agent, ILookup<Guid, ConnectorView> byAgent)
    {
        ConnectorView? fallback = null;
        foreach (var connector in byAgent[agent.AgentId])
        {
            if (connector.RevokedAt is not null || connector.HarnessName is null) continue;
            if (agent.DefaultConnectorId == connector.ConnectorId) return connector;
            if (fallback is null || connector.LastSeenAt > fallback.LastSeenAt) fallback = connector;
        }
        return fallback;
    }

    private async Task RefreshFriendProfileAsync()
    {
        if (editFriendScope is not { } scope) return;
        // RefreshAsync also reloads the conversation receiver and the model connector list.
        await FriendReceivers.RefreshAsync();
        if (ReferenceEquals(scope, editFriendScope) && IsDialogScopeCurrent(scope)
            && FriendModelSettings.RefreshCommand.CanExecute(null))
            FriendModelSettings.RefreshCommand.Execute(null);
    }

    private async Task RefreshAfterReceiverChangeAsync()
    {
        if (EditFriend.ConversationReceiver is { HasDraft: false } receiver)
            _ = receiver.LoadAsync();
        await FriendModelSettings.ReloadConnectorsAsync();
        await LoadFriendsAsync();
        if (friendsScope is { } scope && IsDialogScopeCurrent(scope))
        {
            await RefreshFriendsDialogAsync(scope, forceRefresh: true);
        }
    }

    private async Task<string?> SubmitEditFriendAsync()
    {
        if (FriendReceivers.IsSubmitting || FriendModelSettings.IsSubmitting)
            return Loc.T("Shell.0080");
        var scope = editFriendScope ??= CaptureDialogScope();
        if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
        if (EditFriend.AgentId == Guid.Empty || EditFriend.ExpectedVersion <= 0)
        {
            return Loc.T("Shell.0081");
        }

        if (FriendModelSettings.DraftError is { } invalidDraft) return invalidDraft;
        var modelDraft = FriendModelSettings.CaptureDraft();
        var receiver = EditFriend.ConversationReceiver;
        if (receiver?.DraftError is { } receiverError) return receiverError;
        try
        {
            var profileChanged = EditFriend.HasProfileEdits;
            if (profileChanged)
            {
                var avatarChange = EditFriend.AvatarChange;
                if (avatarChange is { Length: > 0 }) EditFriend.MarkAvatarSubmitted();
                var result = await gateway.AdminAsync(admin => admin.UpdateAgentAsync(
                    EditFriend.AgentId,
                    new UpdateAgentCommand
                    {
                        ExpectedVersion = EditFriend.ExpectedVersion,
                        Name = EditFriend.Name.Trim(),
                        AvatarRef = avatarChange,
                        Role = EditFriend.RoleChange,
                        Responsibilities = EditFriend.ResponsibilitiesChange
                    },
                    new CommandOptions { IdempotencyKey = $"friend-edit-{EditFriend.Key}" }));
                if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
                EditFriend.AcceptProfile(result.Data);
            }

            var failure = await FriendModelSettings.SaveDraftAsync(modelDraft);
            if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
            if (failure is not null)
            {
                if (!profileChanged) return failure;
                await LoadFriendsAsync();
                return Loc.F("Settings.ProfileOnlySaved", failure);
            }
            if (receiver is { HasDraft: true } && !await receiver.ApplyAsync())
            {
                if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
                var error = receiver.Error ?? receiver.DraftError ?? Loc.T("Member.0245");
                if (!profileChanged && modelDraft is null) return error;
                await LoadFriendsAsync();
                return Loc.F("Member.ConversationReceiverPartialSave", error);
            }
            if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
            IsEditFriendOpen = false;
            await LoadFriendsAsync();
            if (scope.Generation != gateway.Generation) return DialogScopeChanged;
            if (connection is not null)
            {
                await connection.RefreshAsync();
            }

            await RefreshGroupAvatarsAsync();
            return null;
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.VersionConflict)
        {
            // Someone else saved first: take the latest version and let the user save again; never re-send on our own.
            await LoadFriendsAsync();
            if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
            if (teamFriends.FirstOrDefault(friend => friend.AgentId == EditFriend.AgentId) is not { } fresh)
            {
                return Loc.T("Shell.0082");
            }

            EditFriend.Refresh(fresh);
            return Loc.T("Shell.0083");
        }
        catch (Exception exception)
        {
            return UiError.From(exception).Message;
        }
    }

    private async Task TogglePinAsync(GroupViewModel? group)
    {
        if (group?.ProjectId is not { } projectId)
        {
            return;
        }

        var pin = !group.IsPinned;
        try
        {
            var result = await gateway.AdminAsync(admin => admin.SetProjectPinnedAsync(
                projectId,
                new SetProjectPinnedCommand { Pinned = pin },
                new CommandOptions { IdempotencyKey = $"pin-{Guid.NewGuid():N}" }));
            group.PinnedAt = result.Data.PinnedAt;
            group.HiddenAt = result.Data.HiddenAt;
        }
        catch (Exception exception)
        {
            ServiceError = UiError.From(exception);
        }
    }

    /// <summary>
    /// "删除会话": the entry leaves 会话 without asking, because nothing is lost; the group stays in
    /// 群聊, the friend in 好友, and the next message brings the entry back.
    /// </summary>
    private async Task HideConversationAsync(GroupViewModel? group)
    {
        if (group?.ProjectId is not { } projectId)
        {
            return;
        }

        try
        {
            var result = await gateway.AdminAsync(admin => admin.SetProjectHiddenAsync(
                projectId,
                new SetProjectHiddenCommand { Hidden = true },
                new CommandOptions { IdempotencyKey = $"hide-{Guid.NewGuid():N}" }));
            if (group == SelectedGroup)
            {
                SelectedGroup = NextConversation(group);
            }

            group.PinnedAt = result.Data.PinnedAt;
            group.HiddenAt = result.Data.HiddenAt;
        }
        catch (Exception exception)
        {
            ServiceError = UiError.From(exception);
        }
    }

    private void ConfirmDeleteGroup(GroupViewModel? group)
    {
        if (group is not { ProjectId: not null, IsDirect: false })
        {
            return;
        }

        // Keep the draft through cancellation or a failed delete. RemoveConversation closes it on success.
        if (IsGroupSettingsOpen && ReferenceEquals(GroupSettings.Group, group)
            && !CloseGroupSettingsCommand.CanExecute(null)) return;

        DeleteConfirm.Start(
            group,
            Loc.F("Shell.0084", group.Name),
            Loc.T("Shell.0085"),
            Loc.T("Shell.0086"),
            () => DeleteGroupAsync(group));
        IsDeleteConfirmOpen = true;
    }

    private async Task<string?> DeleteGroupAsync(GroupViewModel group)
    {
        var version = group.ProjectVersion;
        try
        {
            // The version is part of the key: a retry after a conflict sends a new request, a plain retry replays.
            await gateway.AdminAsync(admin => admin.ArchiveProjectAsync(
                group.ProjectId!.Value,
                new ArchiveProjectCommand { ExpectedVersion = version },
                new CommandOptions { IdempotencyKey = $"archive-{DeleteConfirm.Key}-v{version}" }));
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.VersionConflict)
        {
            await LoadProjectsAsync(select: null);
            return Loc.T("Shell.0087");
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.ActiveRunExists)
        {
            return Loc.T("Shell.0088");
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.NotFound)
        {
            // Already deleted (another window, a replay): just catch the list up.
        }
        catch (Exception exception)
        {
            return UiError.From(exception).Message;
        }

        IsDeleteConfirmOpen = false;
        RemoveConversation(group);
        return null;
    }

    private bool CanDeleteDirectoryFriend(MemberViewModel? friend) =>
        IsFriendsOpen && friend is { AgentId: { } id, Version: > 0, IsClone: false }
        && id != Guid.Empty && FriendsDialogFriends.Contains(friend);

    private void ConfirmDeleteFriend(MemberViewModel? friend)
    {
        if (!CanDeleteDirectoryFriend(friend) || friend?.AgentId is not { } agentId)
        {
            return;
        }

        // Keep the active draft intact if the reader cancels or the archive request fails.
        if (IsEditFriendOpen && EditFriend.AgentId == agentId && !CloseEditFriendCommand.CanExecute(null)) return;

        DeleteConfirm.Start(
            agentId,
            Loc.F("Shell.0089", friend.Name),
            Loc.T("Shell.0090") +
            Loc.T("Shell.0091"),
            Loc.T("Shell.0092"),
            () => DeleteFriendAsync(agentId));
        IsDeleteConfirmOpen = true;
    }

    private async Task<string?> DeleteFriendAsync(Guid agentId)
    {
        // Always the latest version read, so a retry after a conflict uses the refreshed one.
        var target = teamFriends.FirstOrDefault(friend => friend.AgentId == agentId)
            ?? friendsScope?.Friends.FirstOrDefault(friend => friend.AgentId == agentId);
        if (target is not { Version: int version and > 0 })
        {
            IsDeleteConfirmOpen = false;
            return null;
        }

        try
        {
            await gateway.AdminAsync(admin => admin.UpdateAgentAsync(
                agentId,
                new UpdateAgentCommand { ExpectedVersion = version, Archived = true },
                new CommandOptions { IdempotencyKey = $"friend-delete-{DeleteConfirm.Key}-v{version}" }));
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.VersionConflict)
        {
            await LoadFriendsAsync();
            if (friendsScope is { } conflictScope && IsDialogScopeCurrent(conflictScope))
            {
                await RefreshFriendsDialogAsync(conflictScope, forceRefresh: true);
            }
            return Loc.T("Shell.0093");
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.NotFound)
        {
            // Already removed elsewhere; catch local friend/discovery lists up cleanly.
        }
        catch (Exception exception)
        {
            return UiError.From(exception).Message;
        }

        if (IsEditFriendOpen && EditFriend.AgentId == agentId) IsEditFriendOpen = false;
        Discover.ClearAcceptedIf(agentId);
        await LoadFriendsAsync();
        if (friendsScope is { } scope && IsDialogScopeCurrent(scope))
        {
            await RefreshFriendsDialogAsync(scope, forceRefresh: true);
            if (IsFriendsOpen && IsDialogScopeCurrent(scope))
            {
                _ = Discover.RefreshNowAsync();
            }
        }
        IsDeleteConfirmOpen = false;
        // The service archived their direct chat too; the reload takes it out of the lists.
        await LoadProjectsAsync(select: null);
        if (connection is not null)
        {
            await connection.RefreshAsync();
        }

        return null;
    }

    /// <summary>Where the selection goes when the open conversation leaves the 会话 list: the next entry, else the one above.</summary>
    private GroupViewModel? NextConversation(GroupViewModel leaving)
    {
        var ordered = ConversationEntries.Cast<GroupViewModel>().ToList();
        var index = ordered.IndexOf(leaving);
        var rest = ordered.Where(item => item != leaving).ToList();
        if (rest.Count == 0)
        {
            return serviceGroups.FirstOrDefault(item => item != leaving);
        }

        return index < 0 ? rest[0] : rest[Math.Min(index, rest.Count - 1)];
    }

    private void RemoveConversation(GroupViewModel group)
    {
        if (ReferenceEquals(inviteScope?.Group, group)) IsInviteOpen = false;
        if (ReferenceEquals(groupSettingsScope?.Group, group)) IsGroupSettingsOpen = false;
        if (group == SelectedGroup)
        {
            SelectedGroup = NextConversation(group);
        }

        serviceGroups.Remove(group);
        watchRequests.Remove(group);
        if (dormant.Remove(group, out var cached))
        {
            dormantOrder.Remove(group);
            cached.Dispose();
        }
        if (watchers.Remove(group, out var watcher))
        {
            watcher.Dispose();
        }

        CloseBranchViews(group);
        ConversationRemoved?.Invoke(group);
        OnPropertyChanged(nameof(ShowFirstRun));
    }

    /// <summary>
    /// "全部设置 → 角色管理" saved, created or deleted a role: the friend list and the open group re-read
    /// their members, so the profile shows the role's new name.
    /// </summary>
    private async Task OnRolesChangedAsync()
    {
        if (friendsScope is { } friends && IsDialogScopeCurrent(friends)) await friendsRoles.RefreshAsync(friends.TeamId);
        if (editFriendScope is { } edit && IsDialogScopeCurrent(edit)) await editFriendRoles.RefreshAsync(edit.TeamId);
        await LoadFriendsAsync(quiet: true);
        if (connection is not null)
        {
            await connection.RefreshAsync();
        }
    }

    /// <summary>"全部设置 → 已删除 → 恢复": back in the lists and opened.</summary>
    private async Task OnConversationRestoredAsync(Guid projectId)
    {
        Section = RailSection.Conversations;
        await LoadProjectsAsync(select: projectId);
    }

    private bool CanRemoveFromGroup(MemberViewModel? member) =>
        SelectedGroup?.CanRemoveMember(member) == true;

    /// <summary>Takes the friend out of this group and withdraws their connectors' access to it.</summary>
    private async Task RemoveFromGroupAsync(MemberViewModel member)
    {
        if (SelectedGroup is not { } group || !group.CanRemoveMember(member)) return;
        DetailError = null;
        var error = await group.RemoveMemberAsync(member);
        if (!ReferenceEquals(SelectedGroup, group) || !ReferenceEquals(DetailMember, member)) return;
        DetailError = error;
        if (error is null) DetailMember = null;
    }

    // A null host denotes the group editor. Capture the opener before loading choices asynchronously.
    internal event Action<IChatHost?>? InviteRequested;

    internal async Task OpenInviteAsync(GroupViewModel? target, IChatHost? host)
    {
        if (IsInviteOpen)
        {
            if (!ReferenceEquals(inviteScope?.Group, target)) return;
            InviteRequested?.Invoke(host);
            OnPropertyChanged(nameof(IsInviteOpen));
            return;
        }
        if (target is not { ProjectId: not null, TeamId: { } } group || InviteFriends.IsBusy || inviteScope is not null)
        {
            return;
        }

        InviteRequested?.Invoke(host);
        var scope = inviteScope = CaptureDialogScope(group);
        InviteFriends.Reset();
        await LoadInviteChoicesAsync(scope, preserveSelection: false);
        if (IsDialogScopeCurrent(scope))
            IsInviteOpen = true;
    }

    internal async Task RefreshInviteAsync()
    {
        if (IsInviteOpen && !InviteFriends.IsBusy && inviteScope is { } scope)
            await LoadInviteChoicesAsync(scope, preserveSelection: true);
    }

    private async Task LoadInviteChoicesAsync(DialogScope scope, bool preserveSelection, bool allowWhileBusy = false)
    {
        var key = InviteFriends.Key;
        try
        {
            RequireDialogScope(scope);
            if (scope.Group is not { } group || scope.TeamId is not { } teamId) return;
            var connectors = await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(teamId));
            var friends = await GetDialogFriendsAsync(scope, teamId, connectors.Connectors, forceRefresh: preserveSelection);
            if (!IsDialogScopeCurrent(scope) || key != InviteFriends.Key || preserveSelection && (!IsInviteOpen || !allowWhileBusy && InviteFriends.IsBusy))
                return;
            var inGroup = group.AvatarMembers.Concat(group.DetailMembers).Select(member => member.AgentId).ToHashSet();
            InviteFriends.Offer(friends.Where(friend => !inGroup.Contains(friend.AgentId)), connectors.Connectors,
                group.Repository, preserveSelection: preserveSelection,
                supportsAbsoluteDirectoryBrowse: gateway.SupportsAbsoluteDirectoryBrowse);
            InviteFriends.SetError(null);
        }
        catch (Exception exception)
        {
            if (IsDialogScopeCurrent(scope) && key == InviteFriends.Key)
            {
                InviteFriends.SetError(UiError.From(exception).Message);
                if (!preserveSelection) InviteFriends.Offer([], []);
            }
        }
    }

    private async Task<string?> SubmitInviteAsync()
    {
        var scope = inviteScope ??= CaptureDialogScope(SelectedGroup);
        if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
        if (scope.Group is not { ProjectId: { } projectId, TeamId: not null } group)
        {
            return Loc.T("Shell.0094");
        }

        var form = InviteFriends;
        if (form.Selections.Count == 0)
        {
            return Loc.T("Shell.0095");
        }

        var check = await VerifyOutsideRootsBeforeSubmitAsync(
            form.Choices,
            form.PendingOutsideRootConfirmation,
            form.SetOutsideRootConfirmation,
            () => LoadInviteChoicesAsync(scope, preserveSelection: true, allowWhileBusy: true),
            () => IsDialogScopeCurrent(scope));
        if (!check.Proceed)
        {
            return check.Error;
        }

        try
        {
            RequireDialogScope(scope);
            await gateway.AdminAsync(admin => admin.InviteProjectMembersAsync(
                projectId,
                new InviteProjectMembersCommand { Members = form.BuildSelections(check.Confirmed, check.VerifiedPaths) },
                new CommandOptions { IdempotencyKey = $"invite-{form.Key}" }));
            if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
            form.ClearOutsideRootConfirmation();
            IsInviteOpen = false;
            if (live.TryGetValue(group, out var entry))
            {
                await entry.Connection.RefreshAsync();
            }

            if (scope.Generation != gateway.Generation) return DialogScopeChanged;
            await RefreshGroupAvatarsAsync(group.BranchViewSource ?? group);
            return null;
        }
        catch (Exception exception)
        {
            return UiError.From(exception).Message;
        }
    }

    /// <summary>
    /// The window was minimized or hidden to the tray (true) or is visible again (false). The open group
    /// stops querying meanwhile and resyncs on return; other groups' unread watchers keep running.
    /// </summary>
    public void SetBackground(bool background)
    {
        isInBackground = background;
        foreach (var (group, entry) in live)
        {
            entry.Connection.SetBackground(IsBackgroundFor(group, entry));
        }

        ScheduleForegroundReport();
    }

    /// <summary>Any visible window showing this view keeps its live connection in the foreground.</summary>
    private bool IsBackgroundFor(GroupViewModel group, LiveConnection entry) =>
        (!entry.HasMain || isInBackground) && !HasVisiblePopOut(group);

    /// <summary>Stops following the open group; called when the window closes.</summary>
    public void Shutdown()
    {
        SaveChatWindows();
        isShuttingDown = true;
        mentionReader?.Dispose();
        if (UiState is { } uiState)
        {
            // The last typed text must survive closing the client (the debounced save may not have run yet).
            foreach (var group in serviceGroups)
            {
                if (group.ProjectId is { } projectId) uiState.FlushDraft(projectId, group.Draft);
            }
            foreach (var pair in branchDrafts)
                uiState.FlushBranchDraft(pair.Key.Project, pair.Key.Branch, pair.Value);
        }

        if (server is not null)
        {
            server.PropertyChanged -= OnServerPropertyChanged;
            server.Switching -= OnServerSwitching;
            server.Connected -= OnServerConnected;
        }

        Search.Dispose();
        Update.Dispose();
        EditFriend.ConversationReceiver = null;
        FriendModelSettings.Close();
        CancelRailBranchTip();
        watchRequests.Clear();
        dayClock?.Stop();
        friendsClock?.Stop();
        foreach (var entry in live.Values)
        {
            entry.Connection.Dispose();
        }

        live.Clear();
        foreach (var cached in dormant.Values)
        {
            cached.Dispose();
        }
        dormant.Clear();
        dormantOrder.Clear();
        connection = null;
        connectedGroup = null;
        foreach (var watcher in watchers.Values)
        {
            watcher.Dispose();
        }

        watchers.Clear();
        // Wait for the last queued floating-tile layout write so a drag immediately before exit is not lost.
        tileLayoutStore.Flush();
    }

    private async Task ReloadAsync()
    {
        ServiceError = null;
        if (serviceGroups.Count == 0 || SelectedGroup is null)
        {
            await LoadProjectsAsync(select: null);
        }
        else if (connection is { IsLoaded: true })
        {
            // Keep paged history and the reading position; just catch up.
            await connection.ResyncAsync();
        }
        else
        {
            Connect(SelectedGroup);
        }
    }

    private async Task LoadProjectsAsync(Guid? select)
    {
        IsLoading = true;
        try
        {
            var generation = gateway.Generation;
            var result = await gateway.QueryAsync((queries, token) => queries.GetProjectsAsync(token), CancellationToken.None);
            // Shutting down, or the connection switched meanwhile: this list belongs to another generation.
            if (isShuttingDown || generation != gateway.Generation) return;
            foreach (var project in result.Projects.OrderBy(project => project.CreatedAt))
            {
                if (serviceGroups.FirstOrDefault(group => group.ProjectId == project.ProjectId) is { } known)
                {
                    known.ApplyDetails(project.Name, project.Repository, project.DefaultBranch, project.Version, project.ExecutionApproval, project.ReviewPolicy, project.NotifyUnmentionedMembers, project.AllowHarnessAcceptanceRequests, project.AvatarRef);
                    known.SetReceiversLocked(project.ReceiversLocked);
                    known.SetServiceMessageCount(project.MessageCount);
                    known.SetIdleCloseMinutes(project.IdleCloseMinutes);
                    known.SetUserCallName(project.UserCallName);
                    known.PinnedAt = project.PinnedAt;
                    known.HiddenAt = project.HiddenAt;
                }
                else
                {
                    serviceGroups.Add(CreateServiceGroup(project));
                }
            }

            // The call name is team-wide: the settings page follows what the Hub has unless the user is editing it.
            if (result.Projects.FirstOrDefault() is { } anyProject) AllSettings.Profile.Observe(anyProject.UserCallName);

            // Deleted elsewhere (or a deleted friend's direct chat): it leaves the lists here too.
            var listed = result.Projects.Select(project => project.ProjectId).ToHashSet();
            foreach (var gone in serviceGroups.Where(group => group.ProjectId is { } id && !listed.Contains(id)).ToList())
            {
                RemoveConversation(gone);
            }

            ServiceError = null;
            LinkDirectPeers();
            var saved = startupWindows;
            startupWindows = null;
            // Older clients stored only the last window. Use its conversation as the main fallback.
            var main = saved?.MainWindow ?? saved?.LastWindow;
            var selected = serviceGroups.FirstOrDefault(group => group.ProjectId == (select ?? main?.ProjectId));
            var restore = main is not null && (select is null || select == main.ProjectId);
            if (restore && selected is not null && main is { Kind: not UiStateStore.ChatWindowKind.Branch, BranchId: { } branchId })
                selected.PreferredBranchId = branchId;
            SelectedGroup = selected
                ?? (SelectedGroup is { } current && serviceGroups.Contains(current) ? current : serviceGroups.FirstOrDefault());
            if (saved is not null && (select is null || restore))
                await RestorePopOutsAsync(saved.PopOuts, generation);
        }
        catch (Exception exception)
        {
            ServiceError = UiError.From(exception);
        }
        finally
        {
            IsLoading = false;
            CommandManager.InvalidateRequerySuggested();
        }

        foreach (var group in serviceGroups.Where(group => !live.ContainsKey(group)))
        {
            Watch(group, after: null);
        }
        _ = RefreshRailBranchesAsync();
    }

    /// <summary>Follows a group that is not open (unread count, latest line, renames).</summary>
    private void Watch(GroupViewModel group, long? after, IReadOnlySet<Guid>? alreadyRead = null)
    {
        // Never count unread for the conversation that is open / being connected: it is being read right now. This also
        // closes the race after a project-list refresh starts watchers before the live connection appears.
        if (isShuttingDown || dispatcher is null || group.ProjectId is null || watchers.ContainsKey(group) || watchRequests.ContainsKey(group)
            || ReferenceEquals(group, SelectedGroup) || ReferenceEquals(group, connectedGroup))
        {
            return;
        }

        var watcher = new GroupWatcher(gateway, group, dispatcher, alreadyRead, avatars, OnIncomingMentionEvent);
        watchers[group] = watcher;
        watcher.Start(after);
    }

    /// <summary>
    /// A friend's new message mentions the user (“@称呼”) in a conversation shown here; the host notifies when no window of the
    /// app is active (2026-11-07 user: “让好友@我”).
    /// </summary>
    public event Action<GroupViewModel, MessageItemViewModel>? UserMentioned;

    private void OnIncomingMentionEvent(GroupViewModel group, ProjectEventView projectEvent, long generation) =>
        mentionReader?.Enqueue(group, projectEvent, generation);

    internal void RaiseUserMentionedForTest(GroupViewModel group, MessageItemViewModel message) =>
        UserMentioned?.Invoke(group, message);

    /// <summary>The Hub accepted a new call name: every conversation highlights and resolves “@称呼” with it at once.</summary>
    private void ApplyUserCallName(string? value)
    {
        foreach (var group in AllTrackedGroups()) group.SetUserCallName(value);
    }

    private GroupViewModel CreateServiceGroup(ProjectView project)
    {
        var group = new GroupViewModel(project.Name, GroupViewModel.FolderTopic(project.Repository), ContractMapping.GroupPalette(project.ProjectId), [],
            new ProjectMessageChannel(gateway, project.ProjectId))
        {
            ProjectId = project.ProjectId,
            TeamId = project.TeamId,
            IsDirect = project.ConversationKind == ConversationKinds.Direct,
            IsTaskConversation = project.ConversationKind == ConversationKinds.Task,
            DirectAgentId = project.DirectAgentId,
            Avatars = avatars,
            OpenMember = member => DetailMember = member,
            PinnedAt = project.PinnedAt,
            HiddenAt = project.HiddenAt
        };
        group.ApplyDetails(project.Name, project.Repository, project.DefaultBranch, project.Version, project.ExecutionApproval, project.ReviewPolicy, project.NotifyUnmentionedMembers, project.AllowHarnessAcceptanceRequests, project.AvatarRef);
        group.SetReceiversLocked(project.ReceiversLocked);
        group.SetServiceMessageCount(project.MessageCount);
        group.SetIdleCloseMinutes(project.IdleCloseMinutes);
        group.SetUserCallName(project.UserCallName);
        group.SupportsUnifiedExtensions = gateway.SupportsUnifiedExtensions;
        group.SupportsLocalExtensionMentions = gateway.SupportsLocalExtensionMentions;
        group.SupportsBuiltinExtensionMentions = gateway.SupportsBuiltinExtensionMentions;
        group.LoadAvailableExtensions = () => FetchInstalledExtensionsAsync(group);
        group.Composer.ApplyLimit(gateway.AttachmentsPerMessageLimit);
        group.UserMentioned += message => UserMentioned?.Invoke(group, message);
        FollowUiState(group, project.ProjectId);
        return group;
    }

    private IEnumerable<GroupViewModel> AllTrackedGroups()
    {
        var seen = new HashSet<GroupViewModel>(ReferenceEqualityComparer.Instance);
        foreach (var group in serviceGroups)
            if (seen.Add(group)) yield return group;
        foreach (var view in live.Keys)
            if (seen.Add(view)) yield return view;
        foreach (var view in branchViews.Values)
            if (seen.Add(view)) yield return view;
    }

    private void ApplyUnifiedExtensionsCapability()
    {
        var unified = gateway.SupportsUnifiedExtensions;
        var local = gateway.SupportsLocalExtensionMentions;
        var builtin = gateway.SupportsBuiltinExtensionMentions;
        foreach (var group in AllTrackedGroups())
        {
            group.SupportsUnifiedExtensions = unified;
            group.SupportsLocalExtensionMentions = local;
            group.SupportsBuiltinExtensionMentions = builtin;
            group.InvalidateAvailableExtensions(clearItems: !local);
        }
    }

    private void RefreshGroupExtensionsFromSettings()
    {
        if (!gateway.SupportsLocalExtensionMentions)
        {
            ApplyUnifiedExtensionsCapability();
            return;
        }
        foreach (var group in AllTrackedGroups())
        {
            group.InvalidateAvailableExtensions(clearItems: false);
            if (ReferenceEquals(group, SelectedGroup) || live.ContainsKey(group))
                _ = group.EnsureExtensionsLoadedAsync(forceRefresh: true);
        }
    }

    /// <summary>
    /// Builds @mention candidates strictly from Receiver-reported installed inventories of active
    /// members participating in <paramref name="group"/> (and its currently viewed branch).
    /// When two Receivers install the same (kind, extension_id) with different definition_version digests,
    /// each digest stays a distinct disambiguated candidate rather than picking one arbitrarily.
    /// </summary>
    internal async Task<IReadOnlyList<ExtensionReferenceViewModel>> FetchInstalledExtensionsAsync(GroupViewModel group)
    {
        if (!gateway.SupportsLocalExtensionMentions || group.ProjectId is not { } projectId) return [];

        IReadOnlyList<MemberView> members;
        try
        {
            members = (await gateway.QueryAsync((query, token) => query.GetMembersAsync(projectId, token), CancellationToken.None)).Members;
        }
        catch
        {
            return [];
        }

        var viewedBranchId = group.PinnedBranchId ?? group.Branches?.ViewedBranchId;
        var connectors = new List<(Guid ConnectorId, string Label)>();
        var seenConnectors = new HashSet<Guid>();
        foreach (var member in members
            .Where(member => !member.Archived
                && member.ParticipationConnectorId is not null
                && MemberVisibility.InBranch(member, viewedBranchId))
            .OrderBy(member => member.ParticipationConnectorId!.Value))
        {
            var connectorId = member.ParticipationConnectorId!.Value;
            if (seenConnectors.Add(connectorId))
            {
                connectors.Add((connectorId, member.Name));
            }
        }

        if (connectors.Count == 0) return [];

        var byVersion = new Dictionary<(string Kind, string ExtensionId, string Digest), (ReceiverExtensionOption Option, List<string> Receivers)>();
        var digestsByIdentity = new Dictionary<(string Kind, string ExtensionId), HashSet<string>>();

        foreach (var (connectorId, label) in connectors)
        {
            ReceiverExtensionsView view;
            try
            {
                view = await gateway.AdminAsync(admin => admin.GetReceiverExtensionsAsync(connectorId));
            }
            catch
            {
                continue;
            }

            if (view.Catalog?.Entries is not { Count: > 0 } entries) continue;
            foreach (var entry in entries.OrderBy(item => item.ExtensionId, StringComparer.Ordinal))
            {
                if (entry.Kind is not ("mcp" or "skill") || LocalExtensionIds.IsLegacySharedId(entry.ExtensionId))
                    continue;

                var identity = (entry.Kind, entry.ExtensionId);
                if (!digestsByIdentity.TryGetValue(identity, out var digests))
                {
                    digests = new HashSet<string>(StringComparer.Ordinal);
                    digestsByIdentity[identity] = digests;
                }
                digests.Add(entry.DefinitionVersion);

                var key = (entry.Kind, entry.ExtensionId, entry.DefinitionVersion);
                if (!byVersion.TryGetValue(key, out var bucket))
                {
                    bucket = (entry, []);
                    byVersion[key] = bucket;
                }
                if (!bucket.Receivers.Contains(label, StringComparer.Ordinal))
                {
                    bucket.Receivers.Add(label);
                }
            }
        }

        var list = new List<ExtensionReferenceViewModel>(byVersion.Count);
        foreach (var ((kind, extensionId, digest), (option, receivers)) in byVersion
            .OrderBy(item => item.Key.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.Value.Option.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Key.ExtensionId, StringComparer.Ordinal)
            .ThenBy(item => item.Key.Digest, StringComparer.Ordinal))
        {
            var multipleDigests = digestsByIdentity[(kind, extensionId)].Count > 1;
            var receiverSummary = string.Join(" / ", receivers);
            var shortDigest = digest.Length >= 8 ? digest[..8] : digest;
            var sourceLabel = multipleDigests ? $"{receiverSummary} · #{shortDigest}" : receiverSummary;
            list.Add(ExtensionReferenceViewModel.FromInstalled(option, sourceLabel));
        }

        return list;
    }

    /// <summary>
    /// Re-applies <c>Meta.Limits.AttachmentsPerMessage</c> to every open conversation and branch window after
    /// a (re)connect. Existing chips are kept; a lower published limit blocks sending and explains why.
    /// </summary>
    private void ApplyAttachmentLimits()
    {
        var limit = gateway.AttachmentsPerMessageLimit;
        foreach (var group in serviceGroups) group.Composer.ApplyLimit(limit);
        foreach (var view in branchViews.Values) view.Composer.ApplyLimit(limit);
    }

    /// <summary>
    /// Local UI state kept on this computer (draft, read position, chosen branch); null in in-memory checks.
    /// Set by the host before the window initializes.
    /// </summary>
    public UiStateStore? UiState { get; init; }

    private UiStateStore.Snapshot uiSnapshot = UiStateStore.Snapshot.Empty;

    /// <summary>Restores what this computer saved for the conversation and saves later changes.</summary>
    private void FollowUiState(GroupViewModel group, Guid projectId)
    {
        if (UiState is not { } store) return;
        if (uiSnapshot.Drafts.TryGetValue(projectId, out var draft) && string.IsNullOrEmpty(group.Draft)) group.Draft = draft;
        if (uiSnapshot.ReadThrough.TryGetValue(projectId, out var read)) group.RestoreReadThrough(read);
        group.RestoreBranchReadThrough(uiSnapshot.BranchReadThrough.Where(pair => pair.Key.ProjectId == projectId)
            .ToDictionary(pair => pair.Key.BranchId, pair => pair.Value));
        group.BranchReadChanged += (branchId, seq) => store.SetBranchReadThrough(projectId, branchId, seq);
        group.BranchReadRemoved += branchId => store.ForgetBranchReadThrough(projectId, branchId);
        if (uiSnapshot.ViewedBranches.TryGetValue(projectId, out var branch)) group.PreferredBranchId = branch;
        group.PropertyChanged += (_, changed) =>
        {
            switch (changed.PropertyName)
            {
                case nameof(GroupViewModel.Draft):
                    store.SetDraft(projectId, group.Draft);
                    break;
                case nameof(GroupViewModel.ReadThroughSeq):
                    store.SetReadThrough(projectId, group.ReadThroughSeq);
                    break;
                case nameof(GroupViewModel.PreferredBranchId):
                    store.SetViewedBranch(projectId, group.PreferredBranchId);
                    break;
            }
        };
    }

    public ICommand OpenDirectChatCommand { get; }

    /// <summary>
    /// Opens a conversation in its own window (double-click / 在新窗口打开): a group or direct chat
    /// as is, a friend as their most recently active private branch.
    /// </summary>
    public ICommand PopOutCommand { get; }

    /// <summary>The view opens (or brings forward) a window for this conversation.</summary>
    public event Action<GroupViewModel>? PopOutRequested;

    /// <summary>The view brings the main window to the front.</summary>
    public event Action? ActivateRequested;

    private async Task PopOutAsync(object? parameter)
    {
        // The first click of the double-click opened the member card; the window replaces it.
        DetailMember = null;
        var group = parameter as GroupViewModel;
        if (parameter is MemberViewModel member)
        {
            if (member.IsClone || member.AgentId is not { } agentId)
            {
                return;
            }
            group = serviceGroups.FirstOrDefault(item => item.IsDirect && item.DirectAgentId == agentId);
            if (group is null)
            {
                ActivateRequested?.Invoke();
                await OpenCreateGroupAsync(agentId, member);
                return;
            }
            if (isShuttingDown) return;
            Guid? latestBranch = null;
            if (group.ProjectId is { } projectId)
            {
                try
                {
                    // A member avatar opens their newest private session. Read a fresh snapshot without applying it to
                    // the shared direct-chat view: its existing window may be reading an older branch on purpose.
                    var snapshot = await gateway.QueryAsync((queries, token) => queries.GetConversationBranchesAsync(projectId, token), CancellationToken.None);
                    latestBranch = snapshot.Branches.Where(branch => branch.ProjectId == projectId
                        && !ConversationBranchItemViewModel.IsSide(branch))
                        .OrderByDescending(branch => branch.LastActiveAt).ThenByDescending(branch => branch.Ordinal)
                        .Select(branch => (Guid?)branch.BranchId).FirstOrDefault();
                    ServiceError = null;
                }
                catch (Exception exception)
                {
                    ServiceError = UiError.From(exception);
                    latestBranch = group.Branches?.OrdinaryBranches.OrderByDescending(branch => branch.LastActiveAt)
                        .ThenByDescending(branch => branch.Ordinal).Select(branch => (Guid?)branch.BranchId).FirstOrDefault();
                }
            }
            if (isShuttingDown) return;
            if (latestBranch is { } branchId) OpenBranchWindow(group, branchId);
            else PopOutRequested?.Invoke(group);
            return;
        }

        if (group is not null)
        {
            PopOutRequested?.Invoke(group);
        }
    }

    /// <summary>A pop-out window starts showing this conversation: it stays live while the window is open.</summary>
    public ChatWindowViewModel AttachPopOut(GroupViewModel group)
    {
        if (group.ProjectId is not null && dispatcher is not null)
        {
            Acquire(group, popOut: true);
        }

        var window = new ChatWindowViewModel(this, group);
        if (group.IsBranchView)
        {
            group.OpenMember = member => window.OpenMemberCommand.Execute(member);
        }
        TrackPopOut(window);
        return window;
    }

    public void DetachPopOut(ChatWindowViewModel window)
    {
        if (window.SelectedGroup.IsBranchView)
        {
            window.SelectedGroup.OpenMember = null;
        }
        window.Detach();
        UntrackPopOut(window);
        Release(window.SelectedGroup, popOut: true);
    }

    /// <summary>A pop-out window's 重试: catch the shared live connection up.</summary>
    public void RetryLive(GroupViewModel group)
    {
        if (live.TryGetValue(group, out var entry))
        {
            _ = entry.Connection.ResyncAsync();
        }
    }

    /// <summary>Runs a main-window action for a conversation shown in a pop-out window.</summary>
    public void RunForConversation(GroupViewModel group, ICommand? command, object? parameter)
    {
        IsFriendsSection = false;
        SelectedGroup = group;
        ActivateRequested?.Invoke();
        if (command?.CanExecute(parameter) == true)
        {
            command.Execute(parameter);
        }
    }

    public ICommand ChooseDirectConnectorCommand { get; }

    public ICommand SetUpDirectAccessCommand { get; }

    /// <summary>Group-only header actions (settings, invite) are hidden in a direct chat and task conversations.</summary>
    public bool ShowsGroupTools => SelectedGroup is { IsDirect: false, IsTaskConversation: false };

    public bool IsDirectChat => SelectedGroup?.IsDirect == true;

    /// <summary>The friend's connectors offered for a direct chat; granting happens only on an explicit pick.</summary>
    public ObservableCollection<ConnectorOption> DirectConnectors { get; } = [];

    public bool ShowsDirectSetup
    {
        get => showsDirectSetup;
        private set => SetProperty(ref showsDirectSetup, value);
    }

    public string? DirectSetupText
    {
        get => directSetupText;
        private set => SetProperty(ref directSetupText, value);
    }

    /// <summary>The friend has no usable connector: offer access setup instead of a choice.</summary>
    public bool DirectNeedsAccess
    {
        get => directNeedsAccess;
        private set => SetProperty(ref directNeedsAccess, value);
    }

    public string? DirectError
    {
        get => directError;
        private set => SetProperty(ref directError, value);
    }

    public bool IsDirectBusy
    {
        get => isDirectBusy;
        private set
        {
            if (SetProperty(ref isDirectBusy, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    /// <summary>
    /// Friend profile "发消息" uniformly opens Create Group preselected for that friend;
    /// existing direct conversations remain accessible as historical entries in the left rail.
    /// </summary>
    private async Task OpenDirectChatAsync(MemberViewModel? friend)
    {
        if (friend is not { AgentId: { } agentId, IsClone: false } || CreateGroup.IsBusy)
        {
            return;
        }

        await OpenCreateGroupAsync(agentId, friend);
    }

    private void OnDirectChanged(GroupViewModel? group)
    {
        if (directObserved is not null)
        {
            directObserved.PropertyChanged -= OnDirectGroupChanged;
            directObserved = null;
        }

        OnPropertyChanged(nameof(ShowsGroupTools));
        OnPropertyChanged(nameof(ShowsDecisionGroupTool));
        OnPropertyChanged(nameof(IsDirectChat));
        OnPropertyChanged(nameof(ShowsOverviewButton));
        OnPropertyChanged(nameof(RightPanelTitle));

        DirectError = null;
        if (group is not { IsDirect: true })
        {
            ShowsDirectSetup = false;
            DirectConnectors.Clear();
            return;
        }

        // The right panel opens on 全景 for every conversation (2026-11-07 user: “右侧这个默认显示全景”); opening a private
        // chat no longer jumps to its files, and a tab the user picked stays picked.
        directObserved = group;
        group.PropertyChanged += OnDirectGroupChanged;
        _ = RefreshDirectSetupAsync(group);
    }

    private void OnDirectGroupChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        // The friend's membership (and selected connector) arrives with the snapshot and its refreshes.
        if (eventArgs.PropertyName is nameof(GroupViewModel.Members) && sender is GroupViewModel group && group == SelectedGroup)
        {
            _ = RefreshDirectSetupAsync(group);
        }
    }

    /// <summary>
    /// Says plainly whether the friend can receive this chat: a selected, live connector needs no
    /// banner; otherwise offer the friend's connectors (or access setup) and grant only what is picked.
    /// </summary>
    private async Task RefreshDirectSetupAsync(GroupViewModel group)
    {
        if (group.TeamId is not { } team || group.DirectAgentId is not { } agentId)
        {
            return;
        }

        try
        {
            var result = await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(team));
            if (SelectedGroup != group)
            {
                return;
            }

            var live = result.Connectors.Where(connector => connector.AgentId == agentId && connector.RevokedAt is null).ToList();
            var selected = group.DirectFriend?.ParticipationConnectorId;
            if (selected is { } id && live.Any(connector => connector.ConnectorId == id))
            {
                ShowsDirectSetup = false;
                DirectConnectors.Clear();
                return;
            }

            if (gateway.SupportsConversationReceiverRouting && group.ProjectId is { } projectId &&
                group.DirectFriend is { MembershipId: { } membershipId } && membershipId != Guid.Empty)
            {
                var routing = await gateway.AdminAsync(admin => admin.GetConversationReceiverAsync(projectId, membershipId));
                if (SelectedGroup != group) return;
                if (routing.Automatic)
                {
                    ShowsDirectSetup = false;
                    DirectConnectors.Clear();
                    return;
                }
            }

            DirectConnectors.Clear();
            var defaultConnectorId = group.DirectPeer?.DefaultConnectorId
                ?? teamFriends.FirstOrDefault(friend => friend.AgentId == agentId)?.DefaultConnectorId;
            foreach (var connector in live.OrderByDescending(item => item.ConnectorId == defaultConnectorId))
            {
                DirectConnectors.Add(new ConnectorOption(connector));
            }

            DirectNeedsAccess = live.Count == 0;
            DirectSetupText = live.Count == 0
                ? Loc.F("Shell.0096", group.Name)
                : selected is not null
                    ? Loc.F("Shell.0097", group.Name)
                    : Loc.F("Shell.0098", group.Name);
            ShowsDirectSetup = true;
        }
        catch (Exception exception)
        {
            DirectError = UiError.From(exception).Message;
        }
    }

    internal Func<ConnectorOption, string?, Task<string?>>? PromptDirectWorkspaceDirectoryAsync { get; set; }

    private async Task ChooseDirectConnectorAsync(ConnectorOption? option)
    {
        if (option is null || SelectedGroup is not { IsDirect: true, DirectAgentId: { } agentId } group)
        {
            return;
        }

        IsDirectBusy = true;
        DirectError = null;
        try
        {
            string? resolvedWorkspace = null;
            var usedDefault = false;
            var supportsWorkspaces = gateway.SupportsConversationReceiverWorkspaces;
            if (supportsWorkspaces)
            {
                var hasEndpointProfile = !string.IsNullOrWhiteSpace(option.PathKind)
                    || !string.IsNullOrWhiteSpace(option.DefaultWorkspace)
                    || option.BrowseRoots.Count > 0;

                if (gateway.SupportsConversationReceiverRouting && group.ProjectId is { } projectId
                    && group.DirectFriend is { MembershipId: { } membershipId } && membershipId != Guid.Empty)
                {
                    try
                    {
                        var routing = await gateway.AdminAsync(admin => admin.GetConversationReceiverAsync(projectId, membershipId));
                        if (SelectedGroup != group) return;
                        if (routing.ConnectorWorkspaces?.TryGetValue(option.ConnectorId, out var mapped) == true
                            && !string.IsNullOrWhiteSpace(mapped))
                        {
                            resolvedWorkspace = mapped;
                        }
                    }
                    catch (Exception exception) when (IsLegacyDirectCapabilityError(exception)) { }
                }

                if (resolvedWorkspace is null && !string.IsNullOrWhiteSpace(option.DefaultWorkspace))
                {
                    resolvedWorkspace = option.DefaultWorkspace;
                    usedDefault = true;
                }

                if (resolvedWorkspace is null && hasEndpointProfile)
                {
                    DirectError = Loc.T("Shell.0241");
                    if (PromptDirectWorkspaceDirectoryAsync is null) return;
                    resolvedWorkspace = await PromptDirectWorkspaceDirectoryAsync(option, null);
                    if (SelectedGroup != group) return;
                    if (string.IsNullOrWhiteSpace(resolvedWorkspace))
                    {
                        DirectError = Loc.T("Shell.0243");
                        return;
                    }
                    DirectError = null;
                    usedDefault = false;
                }

                if (resolvedWorkspace is not null && option.Connector.IsReceiverOnline == true)
                {
                    var verify = await VerifyDirectConnectorDirectoryAsync(option, resolvedWorkspace);
                    if (SelectedGroup != group) return;
                    if (verify.Failed)
                    {
                        DirectError = Loc.F("Shell.0242", option.Label, verify.Error ?? string.Empty);
                        if (PromptDirectWorkspaceDirectoryAsync is null) return;
                        var picked = await PromptDirectWorkspaceDirectoryAsync(option, resolvedWorkspace);
                        if (SelectedGroup != group) return;
                        if (string.IsNullOrWhiteSpace(picked))
                        {
                            DirectError = Loc.T("Shell.0243");
                            return;
                        }
                        var reverify = await VerifyDirectConnectorDirectoryAsync(option, picked);
                        if (SelectedGroup != group) return;
                        if (reverify.Failed)
                        {
                            DirectError = Loc.F("Shell.0242", option.Label, reverify.Error ?? string.Empty);
                            return;
                        }
                        resolvedWorkspace = reverify.CanonicalPath ?? picked;
                        usedDefault = false;
                        DirectError = null;
                    }
                    else if (!string.IsNullOrWhiteSpace(verify.CanonicalPath))
                    {
                        resolvedWorkspace = verify.CanonicalPath;
                    }
                }
            }

            await gateway.AdminAsync(admin => admin.OpenDirectConversationAsync(
                agentId,
                new OpenDirectConversationCommand
                {
                    ConnectorId = option.ConnectorId,
                    WorkspacePath = supportsWorkspaces ? resolvedWorkspace : null,
                    UseDefaultWorkspace = supportsWorkspaces && usedDefault && resolvedWorkspace is not null ? true : null
                },
                new CommandOptions { IdempotencyKey = $"direct-end-{Guid.NewGuid():N}" }));
            if (connection is not null)
            {
                await connection.RefreshAsync();
            }

            await RefreshDirectSetupAsync(group);
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.ParticipationConflict)
        {
            // Never switch ends silently: the service keeps the existing one; show what is true now.
            DirectError = UiError.From(exception).Message;
            if (connection is not null)
            {
                await connection.RefreshAsync();
            }

            await RefreshDirectSetupAsync(group);
        }
        catch (Exception exception)
        {
            DirectError = UiError.From(exception).Message;
        }
        finally
        {
            IsDirectBusy = false;
        }
    }

    private async Task<(bool Failed, string? CanonicalPath, string? Error)> VerifyDirectConnectorDirectoryAsync(
        ConnectorOption option, string path)
    {
        try
        {
            var verified = await gateway.AdminAsync(admin => admin.VerifyReceiverDirectoryAsync(
                option.ConnectorId,
                new ReceiverDirectoryVerifyQuery { Path = path, ExpectedBrowseRoots = option.BrowseRoots }));
            if (string.Equals(verified.State, "ready", StringComparison.OrdinalIgnoreCase))
            {
                return (false, string.IsNullOrWhiteSpace(verified.CanonicalPath) ? path : verified.CanonicalPath, null);
            }
            if (string.Equals(verified.ErrorCode, "unsupported", StringComparison.OrdinalIgnoreCase))
            {
                return (false, path, null);
            }
            return (true, null, RemoteDirectoryPickerViewModel.DescribeVerifyError(verified.ErrorCode));
        }
        catch (Exception exception) when (IsLegacyDirectCapabilityError(exception))
        {
            return (false, path, null);
        }
    }

    private static bool IsLegacyDirectCapabilityError(Exception exception) => exception is NotSupportedException
        || exception is HarnessHubBusinessException { Code: BusinessErrorCodes.UnsupportedCapability };

    /// <summary>
    /// The main window follows one conversation live; switching releases the old one (it goes back to
    /// an unread watcher unless a pop-out window still shows it) before any late result lands.
    /// </summary>
    private void Connect(GroupViewModel? group)
    {
        if (isShuttingDown) return;
        // Clear the ownership first: Release may synchronously hand a not-yet-loaded conversation back to a GroupWatcher,
        // and Watch must not mistake the outgoing group for the one still being connected (2026-11-08 review).
        var previous = connectedGroup;
        connection = null;
        connectedGroup = null;
        if (previous is not null)
        {
            Release(previous, popOut: false);
        }

        // The conversation the main window leaves is no longer on screen there (§6.1); coalesced with the report below.
        ScheduleForegroundReport();
        if (group?.ProjectId is null || dispatcher is null)
        {
            return;
        }

        connectedGroup = group;
        var (acquired, isNew) = Acquire(group, popOut: false);
        connection = acquired;
        if (!isNew)
        {
            LoadRightTab();
        }

        ScheduleForegroundReport();
        if (live.TryGetValue(group, out var entry)) _ = EnterEmptyGroupDraftAsync(group, entry);
    }

    private async Task EnterEmptyGroupDraftAsync(GroupViewModel group, LiveConnection entry)
    {
        if (group.IsDirect || group.IsTaskConversation || !gateway.SupportsNewBranchStart) return;
        var navigation = railBranchNavigationSerial;
        var generation = gateway.Generation;
        await entry.Ready;
        if (live.GetValueOrDefault(group) == entry && entry.Connection.IsLoaded
            && group.Branches is { HasNoBranches: true, CanCreate: true } branches
            && IsRailBranchActionCurrent(group, branches, navigation, generation, expectedActionSerial: null))
        {
            group.BeginNewConversation(branches);
        }
    }

    /// <summary>
    /// One live connection per conversation, shared by the main window and pop-out windows, so the
    /// same timeline is never filled twice. The first user starts it; the watcher stops meanwhile.
    /// </summary>
    private (ProjectConnection Connection, bool IsNew) Acquire(GroupViewModel group, bool popOut)
    {
        watchRequests.Remove(group);
        if (live.TryGetValue(group, out var entry))
        {
            entry.Add(popOut);
            entry.Connection.SetBackground(IsBackgroundFor(group, entry));
            return (entry.Connection, false);
        }

        long? attentionAfter = null;
        if (watchers.Remove(group, out var watcher))
        {
            attentionAfter = watcher.AttentionCursor;
            watcher.Dispose();
        }

        if (dormant.Remove(group, out var cached))
        {
            dormantOrder.Remove(group);
            entry = new LiveConnection(cached);
            entry.Add(popOut);
            live[group] = entry;
            entry.Ready = cached.ResumeAsync(IsBackgroundFor(group, entry));
            return (cached, false);
        }

        ProjectConnection? created = null;
        created = new ProjectConnection(gateway, group, dispatcher!, error =>
        {
            if (live.TryGetValue(group, out var current) && ReferenceEquals(current.Connection, created))
            {
                OnConnectionError(group, error);
            }
        }, avatars, attachments, OnIncomingMentionEvent, attentionAfter);
        Observe(created, group);
        entry = new LiveConnection(created);
        entry.Add(popOut);
        live[group] = entry;
        created.SetBackground(IsBackgroundFor(group, entry));
        entry.Ready = StartConnectionAsync(created);
        return (created, true);
    }

    /// <summary>The last user to let go hands the conversation back to an unread watcher from where reading stopped.</summary>
    private void Release(GroupViewModel group, bool popOut)
    {
        if (!live.TryGetValue(group, out var entry))
        {
            return;
        }

        entry.Remove(popOut);
        if (entry.Users > 0)
        {
            entry.Connection.SetBackground(IsBackgroundFor(group, entry));
            return;
        }

        live.Remove(group);
        var seen = entry.Connection.SeenCursor;
        if (entry.Connection.IsLoaded && serviceGroups.Contains(group))
        {
            var alreadyRead = group.Items.Select(item => item switch
            {
                MessageItemViewModel message => message.MessageId,
                InteractionCardViewModel card => (Guid?)card.MessageId,
                DecisionCardViewModel card => card.MessageId,
                _ => null
            }).OfType<Guid>().ToHashSet();
            // Only fully initialized connections can resume. An interrupted first load keeps
            // the old cancel/retry path, never a half-built cache with stale callbacks.
            var stopped = entry.Connection.SuspendAsync();
            dormant[group] = entry.Connection;
            dormantOrder.AddLast(group);
            while (dormantOrder.Count > DormantConnectionLimit)
            {
                var oldest = dormantOrder.First!.Value;
                dormantOrder.RemoveFirst();
                if (dormant.Remove(oldest, out var evicted)) evicted.Dispose();
            }
            var request = ++watchRequestSequence;
            watchRequests[group] = request;
            _ = WatchAfterSuspendAsync(group, seen, stopped, request, alreadyRead);
            return;
        }
        entry.Connection.Dispose();
        if (serviceGroups.Contains(group))
        {
            Watch(group, seen);
        }
    }

    private async Task WatchAfterSuspendAsync(GroupViewModel group, long? seen, Task stopped, long request, IReadOnlySet<Guid> alreadyRead)
    {
        await stopped;
        // The user may already have returned while cancellation of the old stream completed.
        if (!isShuttingDown && watchRequests.TryGetValue(group, out var current) && current == request
            && serviceGroups.Contains(group) && !live.ContainsKey(group))
        {
            watchRequests.Remove(group);
            Watch(group, seen, alreadyRead);
        }
    }

    private void OnConnectionError(GroupViewModel group, UiError? error)
    {
        if (group == SelectedGroup)
        {
            ServiceError = error;
        }

        ConnectionErrorChanged?.Invoke(group, error);
    }

    /// <summary>Raised for every live conversation's connection error (pop-out windows show their own).</summary>
    public event Action<GroupViewModel, UiError?>? ConnectionErrorChanged;

    /// <summary>Who currently needs a conversation live: the main window and any pop-out windows.</summary>
    private sealed class LiveConnection(ProjectConnection connection)
    {
        private bool main;

        public ProjectConnection Connection { get; } = connection;
        public Task Ready { get; set; } = Task.CompletedTask;

        public bool HasMain => main;

        public int PopOuts { get; private set; }

        public int Users => (main ? 1 : 0) + PopOuts;

        public void Add(bool popOut)
        {
            if (popOut)
            {
                PopOuts++;
            }
            else
            {
                main = true;
            }
        }

        public void Remove(bool popOut)
        {
            if (popOut)
            {
                PopOuts = Math.Max(0, PopOuts - 1);
            }
            else
            {
                main = false;
            }
        }
    }

    private async Task StartConnectionAsync(ProjectConnection started)
    {
        await started.StartAsync();
        if (started == connection)
        {
            LoadRightTab();
        }

        // Pop-outs showing this conversation read their 群资源 page once the connection has loaded (it skips reads before).
        foreach (var window in popOutWindows.Where(window => live.TryGetValue(window.SelectedGroup, out var entry) && ReferenceEquals(entry.Connection, started)).ToList())
        {
            MarkVisiblePopOutRead(window, started);
            window.LoadRightTab();
        }
    }

    /// <summary>A pop-out's 群资源 page: artifacts and folder tree of its own group through its live connection.</summary>
    internal void LoadResourcesFor(GroupViewModel group)
    {
        if (!live.TryGetValue(group, out var entry)) return;
        _ = entry.Connection.LoadResourcesAsync();
        _ = group.Resources.LoadTreeAsync();
    }

    private async Task OpenCreateGroupAsync(Guid? preselectedAgentId = null, MemberViewModel? preselectedFriend = null,
        Guid? teamId = null, IReadOnlyList<MemberViewModel>? offeredFriends = null)
    {
        if (preselectedFriend?.IsClone == true)
        {
            preselectedAgentId = null;
            preselectedFriend = null;
        }

        if (IsCreateGroupOpen)
        {
            OnPropertyChanged(nameof(IsCreateGroupOpen));
            return;
        }
        if (CreateGroup.IsBusy || createGroupScope is not null)
        {
            return;
        }

        var scope = createGroupScope = CaptureDialogScope(team: teamId, friends: offeredFriends);
        CreateGroup.Reset();
        await LoadCreateGroupChoicesAsync(scope, preselectedAgentId, preselectedFriend);
        if (IsDialogScopeCurrent(scope)) IsCreateGroupOpen = true;
    }

    private async Task LoadCreateGroupChoicesAsync(DialogScope scope, Guid? preselectedAgentId, MemberViewModel? preselectedFriend, bool preserveSelection = false, bool allowWhileBusy = false)
    {
        var key = CreateGroup.Key;
        var friends = scope.Friends;
        try
        {
            var teamId = await ResolveDialogTeamAsync(scope);
            var connectors = teamId is { } team
                ? (await gateway.AdminAsync(admin => admin.GetTeamConnectorsAsync(team))).Connectors
                : Array.Empty<ConnectorView>();
            if (teamId is { } resolved) friends = await GetDialogFriendsAsync(scope, resolved, connectors);
            if (preselectedFriend is { AgentId: { } targetId, IsClone: false } && friends.All(item => item.AgentId != targetId))
                friends = [.. friends, preselectedFriend];
            scope.Friends = friends;
            if (!IsDialogScopeCurrent(scope) || key != CreateGroup.Key || preserveSelection && (!IsCreateGroupOpen || !allowWhileBusy && CreateGroup.IsBusy))
                return;
            CreateGroup.Offer(friends, connectors, preselectedAgentId, preserveSelection: preserveSelection,
                supportsAbsoluteDirectoryBrowse: gateway.SupportsAbsoluteDirectoryBrowse);
            CreateGroup.SetError(null);
        }
        catch (Exception exception)
        {
            if (IsDialogScopeCurrent(scope) && key == CreateGroup.Key)
            {
                CreateGroup.SetError(UiError.From(exception).Message);
                if (!preserveSelection) CreateGroup.Offer(friends, [], preselectedAgentId);
            }
        }
    }

    private async Task<string?> SubmitCreateGroupAsync()
    {
        var scope = createGroupScope ??= CaptureDialogScope();
        if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
        if (CreateGroup.HasInvalidSelection)
        {
            return Loc.T("Shell.0100");
        }

        var check = await VerifyOutsideRootsBeforeSubmitAsync(
            CreateGroup.Choices,
            CreateGroup.PendingOutsideRootConfirmation,
            CreateGroup.SetOutsideRootConfirmation,
            () => LoadCreateGroupChoicesAsync(scope, preselectedAgentId: null, preselectedFriend: null, preserveSelection: true, allowWhileBusy: true),
            () => IsDialogScopeCurrent(scope));
        if (!check.Proceed)
        {
            return check.Error;
        }

        var name = CreateGroup.EffectiveName;
        var folder = CreateGroup.Folder.Trim();
        var selections = CreateGroup.BuildSelections(check.Confirmed, check.VerifiedPaths);
        var key = CreateGroup.Key;
        try
        {
            var teamForProject = await EnsureDialogTeamAsync(scope);
            RequireDialogScope(scope);
            var project = await gateway.AdminAsync(admin => admin.CreateProjectWithInvitesAsync(
                teamForProject,
                new CreateProjectWithInvitesCommand
                {
                    Name = name,
                    Repository = string.IsNullOrWhiteSpace(folder) ? null : folder,
                    Members = selections,
                    LockReceivers = true,
                    DeferInitialBranch = gateway.SupportsDeferredGroupBranch
                },
                new CommandOptions { IdempotencyKey = $"group-{key}" }));
            if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
            CreateGroup.ClearOutsideRootConfirmation();
            IsCreateGroupOpen = false;
            IsFriendsSection = false;
            await LoadProjectsAsync(project.Data.ProjectId);
            await LoadFriendsAsync();
            return null;
        }
        catch (Exception exception)
        {
            return UiError.From(exception).Message;
        }
    }

    private sealed record OutsideRootSubmitCheck(
        bool Proceed,
        OutsideRootConfirmation? Confirmed,
        string? Error,
        IReadOnlyDictionary<(Guid AgentId, Guid ConnectorId), string>? VerifiedPaths = null);

    private async Task<OutsideRootSubmitCheck> VerifyOutsideRootsBeforeSubmitAsync(
        IEnumerable<FriendChoice> choices,
        OutsideRootConfirmation? existingConfirmation,
        Action<OutsideRootConfirmation?> setConfirmation,
        Func<Task> refreshConnectorsAsync,
        Func<bool> scopeIsCurrent)
    {
        var stale = new OutsideRootSubmitCheck(false, null, DialogScopeChanged);
        if (!scopeIsCurrent()) return stale;
        var selected = choices
            .Where(choice => choice.IsSelected && choice.SelectedConnector is not null && choice.Friend.AgentId is not null)
            .ToList();
        // Only paths picked directly from RemoteDirectoryPickerWindow skip verification;
        // every manually typed remote/WSL path is resolved canonically by the receiver first
        // so traversal like /work/../other or symlinks pointing outside roots cannot bypass confirmation.
        var candidates = selected
            .Where(choice => choice.RequiresRemoteDirectoryVerification)
            .ToList();
        if (candidates.Count == 0)
        {
            setConfirmation(null);
            return new OutsideRootSubmitCheck(true, null, null);
        }

        var fingerprint = OutsideRootConfirmation.ComputeFingerprint(selected);
        var isConfirming = existingConfirmation is { } armed
            && string.Equals(armed.Fingerprint, fingerprint, StringComparison.Ordinal)
            && armed.ExpiresAt > DateTimeOffset.UtcNow;

        if (isConfirming && existingConfirmation is { } confirmed)
        {
            var verifiedPaths = new Dictionary<(Guid AgentId, Guid ConnectorId), string>();
            var confirmedByMember = confirmed.Items.ToDictionary(item => (item.AgentId, item.ConnectorId));

            foreach (var choice in candidates)
            {
                if (!scopeIsCurrent()) return stale;
                var agentId = choice.Friend.AgentId!.Value;
                var connector = choice.SelectedConnector!;
                var requestedPath = choice.EffectiveWorkspacePath!;
                var key = (agentId, connector.ConnectorId);
                confirmedByMember.TryGetValue(key, out var confirmedItem);

                if (confirmedItem is { VerifiedByReceiver: false })
                {
                    continue;
                }

                try
                {
                    var recheck = await gateway.AdminAsync(admin => admin.VerifyReceiverDirectoryAsync(
                        connector.ConnectorId,
                        new ReceiverDirectoryVerifyQuery
                        {
                            Path = requestedPath,
                            ExpectedBrowseRoots = confirmedItem?.BrowseRootsSnapshot ?? connector.BrowseRoots,
                            ExpectedReceiverInstanceId = confirmedItem?.ReceiverInstanceId
                        }));
                    if (!scopeIsCurrent()) return stale;
                    if (string.Equals(recheck.ErrorCode, "root_changed", StringComparison.OrdinalIgnoreCase))
                    {
                        setConfirmation(null);
                        await refreshConnectorsAsync();
                        return new OutsideRootSubmitCheck(false, null, Loc.T("Shell.0101"));
                    }

                    if (string.Equals(recheck.ErrorCode, "instance_changed", StringComparison.OrdinalIgnoreCase)
                        || (confirmedItem?.ReceiverInstanceId is { } expectedInstance
                            && recheck.ReceiverInstanceId is { } actualInstance
                            && actualInstance != expectedInstance))
                    {
                        setConfirmation(null);
                        await refreshConnectorsAsync();
                        return new OutsideRootSubmitCheck(false, null, Loc.T("Shell.0102"));
                    }

                    if (string.Equals(recheck.State, "ready", StringComparison.OrdinalIgnoreCase))
                    {
                        var canonical = string.IsNullOrWhiteSpace(recheck.CanonicalPath) ? requestedPath : recheck.CanonicalPath;
                        if (confirmedItem is not null && !string.Equals(canonical, confirmedItem.CanonicalPath, StringComparison.Ordinal))
                        {
                            setConfirmation(null);
                            await refreshConnectorsAsync();
                            return new OutsideRootSubmitCheck(false, null, Loc.T("Shell.0103"));
                        }

                        if (confirmedItem is null && !recheck.InBrowseRoots)
                        {
                            setConfirmation(null);
                            await refreshConnectorsAsync();
                            return new OutsideRootSubmitCheck(false, null, Loc.T("Shell.0104"));
                        }

                        verifiedPaths[key] = canonical;
                        continue;
                    }

                    if (!string.Equals(recheck.ErrorCode, "unsupported", StringComparison.OrdinalIgnoreCase))
                    {
                        setConfirmation(null);
                        return new OutsideRootSubmitCheck(false, null, $"{choice.Friend.Name}（{connector.Label}）：{RemoteDirectoryPickerViewModel.DescribeVerifyError(recheck.ErrorCode)}");
                    }
                }
                catch (Exception exception) when (IsLegacyDesktopCapabilityUnsupported(exception))
                {
                    // Legacy Hub without directory verification falls back to the original workspace flow.
                }
                catch (Exception exception)
                {
                    if (!scopeIsCurrent()) return stale;
                    setConfirmation(null);
                    return new OutsideRootSubmitCheck(false, null, UiError.From(exception).Message);
                }
            }

            return scopeIsCurrent() ? new OutsideRootSubmitCheck(true, confirmed, null, verifiedPaths) : stale;
        }

        var pendingItems = new List<OutsideRootConfirmationItem>();
        var verifiedInRootPaths = new Dictionary<(Guid AgentId, Guid ConnectorId), string>();
        foreach (var choice in candidates)
        {
            if (!scopeIsCurrent()) return stale;
            var connector = choice.SelectedConnector!;
            var requestedPath = choice.EffectiveWorkspacePath!;
            var agentId = choice.Friend.AgentId!.Value;
            try
            {
                var view = await gateway.AdminAsync(admin => admin.VerifyReceiverDirectoryAsync(
                    connector.ConnectorId,
                    new ReceiverDirectoryVerifyQuery
                    {
                        Path = requestedPath,
                        ExpectedBrowseRoots = connector.BrowseRoots
                    }));
                if (!scopeIsCurrent()) return stale;

                if (string.Equals(view.ErrorCode, "root_changed", StringComparison.OrdinalIgnoreCase))
                {
                    setConfirmation(null);
                    await refreshConnectorsAsync();
                    return new OutsideRootSubmitCheck(false, null, Loc.T("Shell.0105"));
                }

                if (string.Equals(view.State, "ready", StringComparison.OrdinalIgnoreCase))
                {
                    var canonical = string.IsNullOrWhiteSpace(view.CanonicalPath) ? requestedPath : view.CanonicalPath;
                    if (view.InBrowseRoots)
                    {
                        verifiedInRootPaths[(agentId, connector.ConnectorId)] = canonical;
                        continue;
                    }

                    pendingItems.Add(new OutsideRootConfirmationItem(
                        agentId,
                        connector.ConnectorId,
                        choice.Friend.Name,
                        connector.Label,
                        requestedPath,
                        canonical,
                        VerifiedByReceiver: true,
                        BrowseRootsSnapshot: view.BrowseRoots.Count > 0 ? view.BrowseRoots : connector.BrowseRoots,
                        ReceiverInstanceId: view.ReceiverInstanceId));
                    continue;
                }

                if (string.Equals(view.ErrorCode, "unsupported", StringComparison.OrdinalIgnoreCase))
                {
                    pendingItems.Add(new OutsideRootConfirmationItem(
                        agentId,
                        connector.ConnectorId,
                        choice.Friend.Name,
                        connector.Label,
                        requestedPath,
                        requestedPath,
                        VerifiedByReceiver: false,
                        BrowseRootsSnapshot: connector.BrowseRoots));
                    continue;
                }

                setConfirmation(null);
                return new OutsideRootSubmitCheck(false, null, $"{choice.Friend.Name}（{connector.Label}）：{RemoteDirectoryPickerViewModel.DescribeVerifyError(view.ErrorCode)}");
            }
            catch (Exception exception) when (IsLegacyDesktopCapabilityUnsupported(exception))
            {
                pendingItems.Add(new OutsideRootConfirmationItem(
                    agentId,
                    connector.ConnectorId,
                    choice.Friend.Name,
                    connector.Label,
                    requestedPath,
                    requestedPath,
                    VerifiedByReceiver: false,
                    BrowseRootsSnapshot: connector.BrowseRoots));
            }
            catch (Exception exception)
            {
                if (!scopeIsCurrent()) return stale;
                setConfirmation(null);
                return new OutsideRootSubmitCheck(false, null, UiError.From(exception).Message);
            }
        }

        if (!scopeIsCurrent()) return stale;
        if (pendingItems.Count == 0)
        {
            setConfirmation(null);
            return new OutsideRootSubmitCheck(true, null, null, verifiedInRootPaths);
        }

        setConfirmation(new OutsideRootConfirmation
        {
            Items = pendingItems,
            Fingerprint = fingerprint,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2)
        });
        return new OutsideRootSubmitCheck(false, null, null);
    }

    private static bool IsLegacyDesktopCapabilityUnsupported(Exception exception) =>
        exception is NotSupportedException
        || (exception is HarnessHubBusinessException business
            && string.Equals(business.Code, BusinessErrorCodes.UnsupportedCapability, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Sends only what changed. A version conflict means the group changed elsewhere: the form is
    /// refilled from the fresh values so the user decides again instead of overwriting blindly.
    /// </summary>
    private async Task<string?> SubmitGroupSettingsAsync()
    {
        var scope = groupSettingsScope ??= CaptureDialogScope(GroupSettings.Group ?? SelectedGroup);
        if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
        if (scope.Group is not { ProjectId: { } projectId } group)
        {
            return Loc.T("Shell.0094");
        }

        var form = GroupSettings;
        var folder = form.Folder.Trim();
        var folderChanged = folder != (group.Repository ?? string.Empty);
        // 2026-11-08 用户：有了聊天记录就锁定文件夹。The lock is re-checked here: a message may have arrived while the dialog was open.
        if (folderChanged && group.FolderLockReason is { } locked)
        {
            form.Folder = group.Repository ?? string.Empty;
            form.RefreshFolderLock(group);
            return locked + Loc.T("Shell.0106");
        }
        // A picked picture must be on the service before its reference is sent; once sent it is never cleaned up here.
        var avatarChange = form.AvatarChange;
        if (avatarChange is { Length: > 0 })
        {
            form.MarkAvatarSubmitted();
        }

        // Built from the draft's baseline version, not the live one: a background save while the dialog is
        // open must surface as a version conflict instead of overwriting the newer group (2026-11-09 review).
        var command = form.BuildUpdateCommand(group);
        if (command is { Name: null, Repository: null, IdleCloseMinutes: null, AvatarRef: null })
        {
            IsGroupSettingsOpen = false;
            return null;
        }

        try
        {
            var result = await gateway.AdminAsync(admin => admin.UpdateProjectAsync(projectId, command,
                new CommandOptions { IdempotencyKey = $"group-edit-{form.Key}" }));
            if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
            var project = result.Data;
            group.ApplyDetails(project.Name, project.Repository, project.DefaultBranch, project.Version, project.ExecutionApproval, project.ReviewPolicy, project.NotifyUnmentionedMembers, project.AllowHarnessAcceptanceRequests, project.AvatarRef);
        group.SetReceiversLocked(project.ReceiversLocked);
            group.SetServiceMessageCount(project.MessageCount);
            group.SetIdleCloseMinutes(project.IdleCloseMinutes);
            group.SetUserCallName(project.UserCallName);
            IsGroupSettingsOpen = false;
            return null;
        }
        catch (Exception exception)
        {
            var error = UiError.From(exception);
            if (error.IsVersionConflict)
            {
                // Keep the chat where it is: the form may be editing a group opened from the rail's context menu.
                if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
                await LoadProjectsAsync(select: SelectedGroup?.ProjectId ?? projectId);
                if (IsDialogScopeCurrent(scope) && ReferenceEquals(scope.Group, group))
                {
                    form.Load(form.Conversation ?? group);
                }
            }

            return error.Message;
        }
    }

    private async Task<string?> SubmitAddFriendAsync()
    {
        var scope = friendsScope ??= CaptureDialogScope(SelectedGroup);
        if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
        var form = AddFriend;
        try
        {
            var teamId = await EnsureDialogTeamAsync(scope);
            RequireDialogScope(scope);
            var created = await gateway.AdminAsync(admin => admin.CreateAgentAsync(
                teamId,
                new CreateAgentCommand
                {
                    Name = form.Name.Trim(),
                    Role = form.Role!,

                    // No permissions: the service applies the role defaults.
                    Responsibilities = string.Empty
                },
                new CommandOptions { IdempotencyKey = $"member-{form.Key}" }));
            if (!IsDialogScopeCurrent(scope)) return DialogScopeChanged;
            IsFriendsOpen = false;
            await LoadFriendsAsync();
            if (scope.Generation != gateway.Generation) return DialogScopeChanged;

            // Adding a friend emits no project event, so refresh explicitly.
            if (connection is not null)
            {
                await connection.RefreshAsync();
            }

            // Next step is connecting their Harness: open access setup for the new friend right away.
            var added = Friends.FirstOrDefault(friend => friend.AgentId == created.Data.AgentId)
                ?? ContractMapping.ToFriend(created.Data, null, avatars);
            if (teamFriendsTeamId == teamId) SelectedFriend = added;
            if (scope.Generation == gateway.Generation) await OpenAccessAsync(added, teamId);

            return null;
        }
        catch (Exception exception)
        {
            return UiError.From(exception).Message;
        }
    }
}

/// <summary>The left bar's tabs.</summary>
public enum RailSection
{
    Conversations,
    Groups,
    Friends
}
