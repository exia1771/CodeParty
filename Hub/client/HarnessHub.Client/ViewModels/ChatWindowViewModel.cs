using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// One conversation in its own window. A conversation window shares the main window's <see cref="GroupViewModel"/>
/// and live connection, so the timeline is filled once. A branch window (branch-sessions.md §11) has its own
/// branch-pinned <see cref="GroupViewModel"/> and connection instead. Actions that need the main window's dialogs
/// (群设置, choosing a connector) switch the main window to the listed conversation and run there.
/// </summary>
public sealed class ChatWindowViewModel : ObservableObject, IChatHost
{
    private readonly MainWindowViewModel main;
    private UiError? error;
    private bool detached;
    private int rightTab;
    private bool isOnScreen;
    private Members.MemberViewModel? detailMember;
    private Branches.ConversationBranchesViewModel? observedBranches;

    public ChatWindowViewModel(MainWindowViewModel main, GroupViewModel group)
    {
        this.main = main;
        SelectedGroup = group;
        Search = main.CreateConversationSearch(group);
        RetryCommand = new RelayCommand(() =>
        {
            Error = null;
            main.RetryLive(group);
        });
        // Group settings open owned by this pop-out/branch window instead of activating MainWindow over it.
        OpenGroupSettingsCommand = new RelayCommand(() =>
        {
            if (!ShowsGroupTools || !main.OpenGroupSettingsCommand.CanExecute(Listed)) return;
            GroupSettingsRequested?.Invoke();
            main.OpenGroupSettingsCommand.Execute(SelectedGroup);
        }, () => ShowsGroupTools && main.OpenGroupSettingsCommand.CanExecute(Listed));
        OpenCreateGroupCommand = new RelayCommand(() => InMain(main.OpenCreateGroupCommand, null));
        OpenInMainCommand = new RelayCommand(() => InMain(null, null));
        OpenWorkspaceCommand = new RelayCommand(() => InMain(main.OpenWorkspaceCommand, null));
        // Friend cards open in this window (2026-11-08): opening them in the main window activated it and buried this one.
        OpenMemberCommand = new RelayCommand(value =>
        {
            if (value is not Members.MemberViewModel member) return;
            var resolved = SelectedGroup.ResolveCurrentMember(member);
            if (ReferenceEquals(detailMember, resolved))
                OnPropertyChanged(nameof(IsMemberDetailOpen));
            else
                DetailMember = resolved;
        });
        CloseMemberCommand = new RelayCommand(() => DetailMember = null);
        PopOutCommand = new RelayCommand(value =>
        {
            DetailMember = null;
            if (main.PopOutCommand.CanExecute(value)) main.PopOutCommand.Execute(value);
        }, value => main.PopOutCommand.CanExecute(value));
        // Removing a friend from the group runs in the main window, like the other group-management actions.
        RemoveFromGroupCommand = new RelayCommand(value =>
        {
            if (value is not Members.MemberViewModel member || !CanRemove(member)) return;
            DetailMember = null;
            InMain(main.RemoveFromGroupCommand, member);
        }, value => CanRemove(value as Members.MemberViewModel));
        // The friend editor opens in this window (2026-12-27): running it in the main window switched that
        // window to this conversation and buried this one.
        OpenContextFriendEditorCommand = new RelayCommand(
            value => { if (value is Members.MemberViewModel member) RequestEditFriend(member); },
            value => CanEditFriend(value as Members.MemberViewModel));
        OpenInviteCommand = new RelayCommand(() => _ = main.OpenInviteAsync(Listed, this),
            () => ShowsGroupTools && main.OpenInviteCommand.CanExecute(Listed));
        CloseOverviewCommand = new RelayCommand(HideMembersTile);
        // The side panel opens on 全景, like the main window (2026-11-07 user: “右侧这个默认显示全景”).
        rightTab = 0;
        main.ConnectionErrorChanged += OnConnectionError;
        main.PropertyChanged += OnMainPropertyChanged;
        group.PropertyChanged += OnGroupChanged;
        ObserveBranches();
    }

    private void OnGroupChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName == nameof(GroupViewModel.Name)) OnPropertyChanged(nameof(Title));
        if (eventArgs.PropertyName == nameof(GroupViewModel.Branches)) ObserveBranches();
    }

    /// <summary>A branch window's title names its branch, so the taskbar tells the windows apart.</summary>
    private void ObserveBranches()
    {
        var next = SelectedGroup.IsBranchView ? SelectedGroup.Branches : null;
        if (ReferenceEquals(observedBranches, next)) return;
        if (observedBranches is not null) observedBranches.PropertyChanged -= OnBranchesChanged;
        observedBranches = next;
        if (next is not null) next.PropertyChanged += OnBranchesChanged;
        OnPropertyChanged(nameof(Title));
    }

    private void OnBranchesChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName == nameof(Branches.ConversationBranchesViewModel.ActiveTitle)) OnPropertyChanged(nameof(Title));
    }

    /// <summary>The window is shown and not minimized: its branch counts as foreground (branch-sessions.md §6.1).</summary>
    public bool IsOnScreen => isOnScreen && !detached;

    public void SetOnScreen(bool value)
    {
        if (detached || isOnScreen == value) return;
        isOnScreen = value;
        main.PopOutVisibilityChanged(this);
    }

    /// <summary>The listed conversation this window belongs to (a branch window's source).</summary>
    private GroupViewModel Listed => SelectedGroup.BranchViewSource ?? SelectedGroup;

    public GroupViewModel SelectedGroup { get; }

    public ConversationSearchViewModel Search { get; }

    internal OverviewTileLayoutStore TileLayoutStore => main.TileLayoutStore;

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

    // ---- Side panel (全景 / 群资源), per window -----------------------------------------------------------

    public bool IsOverviewTab
    {
        get => rightTab == 0;
        set { if (value) SetRightTab(0); }
    }

    public bool IsResourcesTab
    {
        get => rightTab == 1;
        set { if (value) SetRightTab(1); }
    }

    public ICommand OpenMemberCommand { get; }

    // ---- Friend detail overlay, per window (same bindings as the main window's MemberDetailView) -----------

    public Members.MemberViewModel? DetailMember
    {
        get => detailMember;
        set
        {
            if (SetProperty(ref detailMember, value))
            {
                OnPropertyChanged(nameof(IsMemberDetailOpen));
                OnPropertyChanged(nameof(CanRemoveDetailMember));
            }
        }
    }

    public bool IsMemberDetailOpen => DetailMember is not null;

    public ICommand CloseMemberCommand { get; }

    public ICommand RemoveFromGroupCommand { get; }

    public ICommand OpenContextFriendEditorCommand { get; }

    public bool CanRemoveDetailMember => CanRemove(DetailMember);

    /// <summary>Removal reports its errors in the main window, where it runs.</summary>
    public string? DetailError => null;

    private bool CanRemove(Members.MemberViewModel? member) =>
        member?.AgentId is not null && !SelectedGroup.IsBranchView && SelectedGroup is { ProjectId: not null, IsDirect: false }
        && SelectedGroup.Members.Contains(member);

    public ICommand OpenInviteCommand { get; }

    public bool ShowsDecisionGroupTool => ShowsGroupTools && main.SupportsDecisionApi && main.AllSettings.IsDecisionApiEnabled && SelectedGroup is { ProjectId: not null };

    public bool IsBrowserUseEnabled => main.IsBrowserUseEnabled;

    public bool CanOpenWebsiteSettings => main.CanOpenWebsiteSettings;

    public void OpenWebsiteSettings(string? siteOrigin = null, string? accountLabel = null) =>
        main.OpenWebsiteSettings(siteOrigin, accountLabel);

    public bool CanDeleteFriend(Members.MemberViewModel? member) => main.CanDeleteFriend(member);

    public void RequestDeleteFriend(Members.MemberViewModel member)
    {
        if (!CanDeleteFriend(member)) return;
        DetailMember = null;
        InMain(main.DeleteFriendCommand, member);
    }

    public bool CanEditFriend(Members.MemberViewModel? member) =>
        !detached && member is not null && main.CanOpenFriendEditorFor(member);

    /// <summary>The editor state lives on the main window's view model; this window presents the dialog.</summary>
    public void RequestEditFriend(Members.MemberViewModel member)
    {
        if (!CanEditFriend(member)) return;
        DetailMember = null;
        // An open editor keeps its own window and its unsaved input; only a fresh editor is presented here.
        if (!main.IsEditFriendOpen) FriendEditorRequested?.Invoke();
        main.OpenFriendEditorFor(member, SelectedGroup.TeamId);
    }

    /// <summary>The pop-out docks its panel; there is no floating panel to close.</summary>
    public ICommand CloseOverviewCommand { get; }

    private void SetRightTab(int value)
    {
        if (rightTab == value) return;
        rightTab = value;
        OnPropertyChanged(nameof(IsOverviewTab));
        OnPropertyChanged(nameof(IsResourcesTab));
        LoadRightTab();
    }

    /// <summary>The 群资源 page reads the folder tree and artifacts through this window's own live connection.</summary>
    public void LoadRightTab()
    {
        if (rightTab == 1 && !detached) main.LoadResourcesFor(SelectedGroup);
    }

    GroupViewModel? IChatHost.SelectedGroup => SelectedGroup;
    UsageDashboardViewModel IChatHost.UsageDashboard => main.UsageDashboard;

    public string Title => SelectedGroup.IsBranchView
        ? $"{SelectedGroup.Name} · {SelectedGroup.Branches?.ActiveTitle ?? Loc.T("Chat.0066")} · {ContractInfo.ProductName}"
        : $"{SelectedGroup.Name} · {ContractInfo.ProductName}";

    public SettingsViewModel Settings => main.Settings;

    public bool HasGroup => true;

    public bool ShowFirstRun => false;

    public bool IsLoading => false;

    public bool ShowsGroupTools => !SelectedGroup.IsDirect && !SelectedGroup.IsTaskConversation;

    public string? ServiceErrorText => Error?.Message;

    public ICommand RetryCommand { get; }

    public ICommand OpenGroupSettingsCommand { get; }

    /// <summary>Raised right before opening group settings so the dialog is owned by this conversation window.</summary>
    public event Action? GroupSettingsRequested;

    /// <summary>Raised right before opening the friend editor so the dialog is owned by this conversation window.</summary>
    public event Action? FriendEditorRequested;

    public ICommand OpenCreateGroupCommand { get; }

    /// <summary>This window already is the pop-out; the header button stays in the main window.</summary>
    public bool CanPopOut => false;

    /// <summary>Double-clicking a friend's avatar here opens their direct chat in another window.</summary>
    /// The first click of the double-click opened the friend card here; the new window replaces it.
    public ICommand PopOutCommand { get; }

    /// <summary>Brings the main window to this conversation (e.g. to pick the friend's connector).</summary>
    public ICommand OpenInMainCommand { get; }

    public ICommand OpenWorkspaceCommand { get; }

    // Choosing a direct chat's connector stays in the main window; the chat view's banner is hidden here.
    public bool ShowsDirectSetup => false;

    public bool DirectNeedsAccess => false;

    public string? DirectSetupText => null;

    public string? DirectError => null;

    public ObservableCollection<ConnectorOption> DirectConnectors { get; } = [];

    public ICommand ChooseDirectConnectorCommand => OpenInMainCommand;

    public ICommand SetUpDirectAccessCommand => OpenInMainCommand;

    private UiError? Error
    {
        get => error;
        set
        {
            if (SetProperty(ref error, value))
            {
                OnPropertyChanged(nameof(ServiceErrorText));
            }
        }
    }

    public async Task<MessageNavigationTarget> NavigateToMessageAsync(Guid messageId, CancellationToken cancellationToken)
    {
        if (detached) throw new OperationCanceledException(cancellationToken);
        var result = await main.NavigateToMessageAsync(SelectedGroup, messageId, cancellationToken);
        if (detached) throw new OperationCanceledException(cancellationToken);
        return result;
    }

    public void Detach()
    {
        detached = true;
        Search.Dispose();
        main.ConnectionErrorChanged -= OnConnectionError;
        main.PropertyChanged -= OnMainPropertyChanged;
        SelectedGroup.PropertyChanged -= OnGroupChanged;
        if (observedBranches is not null) observedBranches.PropertyChanged -= OnBranchesChanged;
        observedBranches = null;
    }

    private void OnMainPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is nameof(MainWindowViewModel.SupportsDecisionApi) or nameof(MainWindowViewModel.ShowsDecisionGroupTool) or null or "")
        {
            OnPropertyChanged(nameof(ShowsDecisionGroupTool));
            CommandManager.InvalidateRequerySuggested();
        }
        if (eventArgs.PropertyName is nameof(MainWindowViewModel.IsBrowserUseEnabled) or null or "")
        {
            OnPropertyChanged(nameof(IsBrowserUseEnabled));
        }
    }

    private void OnConnectionError(GroupViewModel group, UiError? reported)
    {
        if (group == SelectedGroup)
        {
            Error = reported;
        }
    }

    private void InMain(ICommand? command, object? parameter) => main.RunForConversation(Listed, command, parameter);
}
