using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Branches;

/// <summary>
/// Conversation branches of one conversation as one window sees them (branch-sessions.md CB-C2 §11). Every branch is
/// its own session: viewing a branch is local and never moves a harness, any branch can send, and the first message
/// starts that branch's sessions on the service. A branch window pins one branch for its whole life; the main window
/// can look at any branch. Status per branch and per friend comes only from the service's session list
/// (<c>GetBranchSessionsAsync</c>): nothing here claims a session started, resumed or closed before the service said so.
/// The primary branch (<c>projects.active_branch_id</c>) only matters for friends whose receiver cannot run several
/// branches; "设为主分支" is offered only while such a friend exists. Demo conversations have no instance.
/// </summary>
public sealed class ConversationBranchesViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan ClockInterval = TimeSpan.FromSeconds(30);

    private readonly ServiceGateway gateway;
    internal ServiceGateway BrowserPreviewGateway => gateway;
    internal GroupViewModel Group => group;
    internal MemberViewModel? FindMember(Guid membershipId) =>
        group.Members.FirstOrDefault(item => item.MembershipId == membershipId);
    public bool SupportsBrowserPreviews => gateway.SupportsBrowserPreviews;
    public bool SupportsBrowserInteractive => gateway.SupportsBrowserInteractive;
    private readonly Guid projectId;
    private readonly GroupViewModel group;
    private readonly Guid? pinnedBranchId;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer? clock;
    private Guid? activeBranchId;
    private Guid? viewedBranchId;
    private ConversationBranchItemViewModel? previewBranch;
    private long previewSerial;
    private readonly ObservableCollection<BranchMemberStatusViewModel> previewRows = [];
    private long branchRevision;
    private bool isLoading;
    private bool isBusy;
    private bool listLoaded;

    /// <summary>
    /// How many branches the ⌄ quick list shows (most recently active first; the shown branch always stays), the rest behind
    /// “更多会话分支…” (2026-11-07 user: “加个最多显示的限制，默认10个”). One app-wide preference, set from 设置 · 聊天输入.
    /// </summary>
    public static int QuickListLimit { get; set; } = 10;
    public static IReadOnlyList<int> QuickListLimitChoices { get; } = [5, 10, 15, 20, 30];

    /// <summary>The ⌄ quick list: the <see cref="QuickListLimit"/> most recently active branches, plus the shown one if it is older.</summary>
    public IReadOnlyList<ConversationBranchItemViewModel> QuickListBranches
    {
        get
        {
            var limit = Math.Max(1, QuickListLimit);
            var shown = OrdinaryBranches.Take(limit).ToList();
            if (ViewedBranch is { IsSideQuestion: false } viewed && !shown.Contains(viewed)) shown.Add(viewed);
            return shown;
        }
    }
    /// <summary>The user picked the shown branch themselves (list, search hit, switch); the first list no longer moves the view.</summary>
    private bool viewChosen;
    /// <summary>The opening view (most recently active branch) was applied once; later lists keep whatever is shown.</summary>
    private bool initialViewApplied;
    private string? error;
    private string? notice;
    private bool windowOpen;
    private bool paused;
    private bool isSelecting;
    private readonly HashSet<Guid> deletedBranches = [];
    private long listSerial;
    private long viewSelectionSerial;
    private bool refreshAgain;
    private bool refreshing;
    private TaskCompletionSource? refreshCompletion;
    private long sessionSerial;
    private bool sessionsRefreshing;
    private bool sessionsAgain;
    private BranchSessionListView? sessions;
    private ILookup<Guid, BranchSessionView>? sessionsByMember;
    private HashSet<Guid> unsupportedMembers = [];

    private BranchSessionView? FindSession(Guid membershipId, Guid? branchId) =>
        sessionsByMember?[membershipId].FirstOrDefault(item => item.BranchId == branchId);

    private (string Intent, string Key)? attempt;
    private IReadOnlyList<MemberView> lastMembers = [];
    private IReadOnlyList<MemberView> branchRoster = [];

    public ConversationBranchesViewModel(ServiceGateway gateway, Guid projectId, GroupViewModel group, Guid? pinnedBranchId = null)
    {
        this.gateway = gateway;
        this.projectId = projectId;
        this.group = group;
        this.pinnedBranchId = pinnedBranchId;
        viewedBranchId = pinnedBranchId;
        PermissionSettings = new BranchPermissionSettingsViewModel(gateway, projectId, group, this);
        RefreshCommand = new RelayCommand(() => { _ = RefreshAsync(); _ = RefreshSessionsAsync(); }, () => IsSupported && !IsLoading);
        CreateCommand = new RelayCommand(() => _ = CreateAsync(), () => CanCreate);
        RequestSwitchCommand = new RelayCommand(
            value => { if (value is ConversationBranchItemViewModel item && CanView(item)) View(item); },
            value => value is ConversationBranchItemViewModel item && CanView(item));
        OpenWindowCommand = new RelayCommand(
            value => { if (value is ConversationBranchItemViewModel item && CanOpenWindow(item)) OpenWindowRequested?.Invoke(item.BranchId); },
            value => value is ConversationBranchItemViewModel item && CanOpenWindow(item));
        MakePrimaryCommand = new RelayCommand(
            value => { if (value is ConversationBranchItemViewModel item && CanMakePrimary(item)) _ = SwitchAsync(item); },
            value => value is ConversationBranchItemViewModel item && CanMakePrimary(item));
        // 2026-11-06 用户：“增加多选删除，删除确认改为弹框而不是内联”: one row's trash or the selected rows go through the
        // same popup confirmation window (Confirm, set by the view); nothing is deleted before the user confirms there.
        RequestDeleteCommand = new RelayCommand(value =>
        {
            if (value is ConversationBranchItemViewModel item && CanDelete(item)) _ = DeleteAsync([item]);
        }, value => value is ConversationBranchItemViewModel item && CanDelete(item));
        DeleteSelectedCommand = new RelayCommand(() => _ = DeleteAsync(SelectedForDelete.ToArray()),
            () => IsSelecting && SelectedCount > 0 && SelectedForDelete.All(CanDelete));
        ToggleSelectingCommand = new RelayCommand(() => IsSelecting = !IsSelecting, () => IsSelecting || CanCreate);
        SelectAllCommand = new RelayCommand(() =>
        {
            var all = Branches.Where(item => item.IsSelectable).ToList();
            var select = all.Any(item => !item.IsSelected);
            foreach (var item in all) item.IsSelected = select;
        }, () => IsSelecting && Branches.Any(item => item.IsSelectable));
        BeginRenameCommand = new RelayCommand(value => { if (value is ConversationBranchItemViewModel item) BeginRename(item); },
            value => value is ConversationBranchItemViewModel && !IsBusy);
        SaveRenameCommand = new RelayCommand(value => { if (value is ConversationBranchItemViewModel item) _ = RenameAsync(item, item.EditTitle); },
            value => value is ConversationBranchItemViewModel { IsEditing: true, IsSaving: false });
        ResetTitleCommand = new RelayCommand(value => { if (value is ConversationBranchItemViewModel item) _ = RenameAsync(item, null); },
            value => value is ConversationBranchItemViewModel { TitleIsCustom: true, IsSaving: false });
        CancelRenameCommand = new RelayCommand(value => { if (value is ConversationBranchItemViewModel item) item.EndEdit(); });
        if (Dispatcher.FromThread(Thread.CurrentThread) is { } dispatcher)
        {
            // "剩余 N 分钟" counts down without a query; open background sessions are re-read on the same beat.
            clock = new DispatcherTimer(ClockInterval, DispatcherPriority.Background, (_, _) => OnClock(), dispatcher);
        }
    }

    // ---- State -----------------------------------------------------------------------------------------

    /// <summary>An older Hub omits the branch id. A zero id means all branches were deleted.</summary>
    public bool IsSupported => activeBranchId is not null;

    public bool HasNoBranches => activeBranchId == Guid.Empty;

    internal ServiceGateway Gateway => gateway;

    internal ReceiverWorkspaceView? FindWorkspace(Guid membershipId, Guid branchId)
    {
        // The visible row may already contain a newer accepted request than the last list read.
        // For a late result on another branch, use that branch's cached session instead.
        return Members.FirstOrDefault(item => item.MembershipId == membershipId && item.BranchId == branchId)?.WorkspaceView
            ?? FindSession(membershipId, branchId)?.Workspace;
    }

    public BranchPermissionSettingsViewModel PermissionSettings { get; }

    internal bool CanConfigureReceiver(MemberViewModel member) =>
        gateway.SupportsConversationReceiverRouting && !lifetime.IsCancellationRequested && !HasNoBranches
        && group.CanManageConversation && !group.IsTaskConversation && group.Members.Contains(member)
        && member is { AgentId: not null, MembershipId: not null, ScopeBranchId: null };

    internal ConversationReceiverPickerViewModel? CreateReceiverPicker(
        MemberViewModel member,
        Guid? targetBranchId = null,
        Action? onApplied = null,
        bool requireBranchWorkspaceConfirmation = false)
    {
        if (!CanConfigureReceiver(member) || member.MembershipId is not { } membershipId) return null;
        var branchId = targetBranchId ?? ViewedBranchId;
        return new ConversationReceiverPickerViewModel(gateway, projectId, membershipId, branchId,
            $"{group.Name} · {member.Name}",
            () => (targetBranchId is not null || ViewedBranchId == branchId) && member.MembershipId == membershipId && CanConfigureReceiver(member),
            group.ReceiversLocked,
            group.IsDirect,
            () =>
            {
                _ = RefreshAsync();
                onApplied?.Invoke();
            },
            requireBranchWorkspaceConfirmation,
            member.DefaultConnectorId);
    }

    internal bool CanConfigureBrowserSites(MemberViewModel? member = null) =>
        SupportsBrowserInteractive && !lifetime.IsCancellationRequested && !HasNoBranches
        && group.CanManageConversation && !group.IsTaskConversation
        && (member is null
            ? GetBrowserSiteMembers().Count > 0
            : group.Members.Contains(member) && member is { AgentId: not null, MembershipId: not null, ScopeBranchId: null });

    internal IReadOnlyList<BrowserSiteMemberChoice> GetBrowserSiteMembers() =>
        group.Members
            .Where(item => item is { AgentId: not null, MembershipId: not null, ScopeBranchId: null })
            .Select(item => new BrowserSiteMemberChoice(item.MembershipId!.Value, item.Name, item.HarnessName, item.AgentId!.Value))
            .ToArray();

    internal BrowserSitesViewModel? CreateBrowserSites(MemberViewModel? preferredMember = null)
    {
        if (!CanConfigureBrowserSites(preferredMember)) return null;
        var choices = GetBrowserSiteMembers();
        if (choices.Count == 0) return null;
        var branchId = ViewedBranchId;
        var initialMemberId = preferredMember?.MembershipId ?? choices[0].MembershipId;
        return new BrowserSitesViewModel(
            new GatewayBrowserSitesSource(gateway),
            projectId,
            branchId,
            group.Name,
            choices,
            initialMemberId,
            () => ViewedBranchId == branchId && CanConfigureBrowserSites(preferredMember));
    }

    /// <summary>The primary branch (BS-3): where friends whose receiver cannot run several branches work.</summary>
    public Guid? ActiveBranchId => HasNoBranches ? null : activeBranchId;

    /// <summary>The branch this window shows and sends to.</summary>
    public Guid? ViewedBranchId => pinnedBranchId ?? viewedBranchId;

    /// <summary>A branch window: always shows <see cref="PinnedBranchId"/>; "查看" opens other branches in their own windows.</summary>
    public bool IsPinned => pinnedBranchId is not null;

    public Guid? PinnedBranchId => pinnedBranchId;

    public bool IsViewingPrimary => ViewedBranchId is null || ViewedBranchId == activeBranchId;

    public ConversationBranchItemViewModel? ViewedBranch => Branches.FirstOrDefault(item => item.BranchId == ViewedBranchId);

    /// <summary>The manager's selection. Only an explicit view request can move the chat or mark a branch read.</summary>
    public ConversationBranchItemViewModel? PreviewBranch => previewBranch;

    public void Preview(ConversationBranchItemViewModel item)
    {
        if (lifetime.IsCancellationRequested || IsSelecting || item.IsSideQuestion || !Branches.Contains(item)
            || deletedBranches.Contains(item.BranchId) || item == PreviewBranch) return;
        SetPreviewBranch(item);
        RebuildPreviewMembers();
    }

    private void SetPreviewBranch(ConversationBranchItemViewModel? item)
    {
        if (item?.IsSideQuestion == true) item = null;
        if (item == previewBranch) return;
        previewSerial++;
        if (previewBranch is { IsEditing: true, IsSaving: false }) previewBranch.EndEdit();
        previewBranch?.SetPreviewed(false);
        previewBranch = item;
        previewBranch?.SetPreviewed(true);
        OnPropertyChanged(nameof(PreviewBranch));
    }

    public long BranchRevision => branchRevision;

    public ObservableCollection<ConversationBranchItemViewModel> Branches { get; } = [];

    // Keep side branches addressable by their pinned windows, outside ordinary navigation.
    public IEnumerable<ConversationBranchItemViewModel> OrdinaryBranches => Branches.Where(item => !item.IsSideQuestion);

    public bool IsListLoaded => listLoaded;

    internal long ViewSelectionSerial => viewSelectionSerial;

    /// <summary>The primary branch's row.</summary>
    public ConversationBranchItemViewModel? ActiveBranch => Branches.FirstOrDefault(item => item.IsActive);

    /// <summary>Title of the branch this window shows; "当前会话" until the list was read once.</summary>
    public string ActiveTitle => ViewedBranch?.Title ?? Loc.T("Background.0001");

    public string PrimaryTitle => ActiveBranch?.Title ?? Loc.T("Branch.0069");

    public bool IsGroupConversation => !group.IsDirect && !group.IsTaskConversation;

    /// <summary>Session status of the shown branch from the service list; null until it was read.</summary>
    public BranchSessionSummary? ViewedSession => ViewedBranch?.Session;

    /// <summary>Some friend's session in the shown branch is open (the header dot is green).</summary>
    public bool IsSessionOpen => ViewedSession is { OpenCount: > 0 };

    /// <summary>"思考中 · 2 位好友" / "空闲 · 3 位好友已开启" / "后台空闲 · 剩余 12 分钟" / "未开启"; generic before the list arrived.</summary>
    public string SessionStateText => ViewedSession?.Text ?? (sessions is null ? Loc.T("Work.0019") : Loc.T("Branch.0070"));

    /// <summary>run / background / off: the header dot; the text always says the same, so state never depends on color alone.</summary>
    public string SessionTone => ViewedSession?.Tone ?? "off";

    /// <summary>Small tag in the header pill: "未开启" until the first message starts the shown branch, "后台" in a hidden window.</summary>
    public string? HeaderTag => sessions is null || HasNoParticipants ? null
        : ViewedSession is not { OpenCount: > 0 } ? Loc.T("Branch.0070")
        : ViewedSession.Tone == "background" ? Loc.T("Branch.0071") : null;

    private bool HasNoParticipants => lastMembers.All(member => member.Archived || member.ParticipationConnectorId is null);

    public string ButtonName => Loc.F("Branch.0072", ActiveTitle, SessionStateText) + (IsPinned ? Loc.T("Branch.0073") : string.Empty)
        + (OtherUnreadCount > 0 ? $"，{OtherUnreadText}" : string.Empty);

    /// <summary>
    /// Rule 7 (后台提醒): friends' new messages in branches no window shows, since this window last looked there. Counted
    /// from live events only (no auto popup); viewing the branch clears its count.
    /// </summary>
    public int OtherUnreadCount => Branches.Where(item => item.BranchId != ViewedBranchId).Sum(item => item.UnreadCount);

    public string OtherUnreadText => Loc.F("Branch.0074", OtherUnreadCount);

    public bool HasOtherUnread => OtherUnreadCount > 0;

    public string ButtonTip => Loc.F("Branch.0075", ActiveTitle, SessionStateText);

    /// <summary>One line under the branch window title: what viewing and sending do.</summary>
    public string FollowText => HasNoParticipants
        ? Loc.T("Branch.0076")
        : IsPinned
            ? Loc.T("Branch.0077")
            : Loc.T("Branch.0078");

    /// <summary>Above the composer: the shown branch has not started yet, and / or some friend will not hear it.</summary>
    public string? SendHint
    {
        get
        {
            if (sessions is null || HasNoParticipants) return null;
            var parts = new List<string>();
            if (UnsupportedHereNames is { Count: > 0 } names)
                parts.Add(Loc.F("Branch.0079", Join(names), PrimaryTitle));
            if (ViewedSession is not { OpenCount: > 0 } && Members.Any(member => member.Phase != BranchMemberPhase.Unsupported))
                parts.Insert(0, Loc.T("Branch.0080"));
            return parts.Count == 0 ? null : string.Join(" ", parts);
        }
    }

    public bool HasSendHint => SendHint is not null;

    /// <summary>Friends whose receiver cannot run several branches and who are not on the shown branch.</summary>
    private IReadOnlyList<string>? UnsupportedHereNames
    {
        get
        {
            var names = Members.Where(member => member.Phase == BranchMemberPhase.Unsupported).Select(member => member.Name).ToList();
            return names.Count == 0 ? null : names;
        }
    }

    /// <summary>Some friend's receiver cannot run several branches: the primary branch matters, "设为主分支" is offered.</summary>
    public bool HasUnsupportedMembers => unsupportedMembers.Count > 0
        && lastMembers.Any(member => !member.Archived && unsupportedMembers.Contains(member.MembershipId));

    public string UnsupportedNote => HasUnsupportedMembers
        ? Loc.F("Branch.0081", Join(UnsupportedNames()), PrimaryTitle)
        : string.Empty;

    private IReadOnlyList<string> UnsupportedNames() => lastMembers
        .Where(member => !member.Archived && unsupportedMembers.Contains(member.MembershipId))
        .Select(member => member.Name).ToList();

    public bool IsLoading
    {
        get => isLoading;
        private set { if (SetProperty(ref isLoading, value)) Changed(); }
    }

    public bool IsBusy
    {
        get => isBusy;
        private set { if (SetProperty(ref isBusy, value)) Changed(); }
    }

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    /// <summary>What the last command did; creation alone never claims a session started.</summary>
    public string? Notice
    {
        get => notice;
        private set => SetProperty(ref notice, value);
    }

    /// <summary>Why the conversation cannot be managed right now (archived, read-only); null when it can.</summary>
    public string? BlockedReason => group.CanManageConversation ? null : group.ReadOnlyReason ?? Loc.T("Branch.0082");

    public bool HasBlockedReason => BlockedReason is not null;

    /// <summary>Why "设为主分支" is not possible right now (busy friend, unanswered request); mirrors the service's switch gate.</summary>
    public string? PrimaryBlockedReason => HasUnsupportedMembers ? ComputePrimaryBlockedReason() : null;

    public bool HasPrimaryBlockedReason => PrimaryBlockedReason is not null;

    public bool CanChange => IsSupported && !IsBusy && group.CanManageConversation;

    public bool CanCreate => CanChange;

    /// <summary>Shows the popup confirmation window and runs its submit; true when confirmed and done. Set by the branch window.</summary>
    public Func<ConfirmRequest, Task<bool>>? Confirm { get; set; }

    /// <summary>Multi-select mode: rows show a check box; 主分支 and the shown branch cannot be selected.</summary>
    public bool IsSelecting
    {
        get => isSelecting;
        set
        {
            if (!SetProperty(ref isSelecting, value)) return;
            if (value) PreviewBranch?.EndEdit();
            else foreach (var item in Branches) item.IsSelected = false;
            RefreshSelectable();
        }
    }

    public IEnumerable<ConversationBranchItemViewModel> SelectedForDelete => Branches.Where(item => item.IsSelected);

    public int SelectedCount => Branches.Count(item => item.IsSelected);

    public string SelectionText => SelectedCount == 0 ? Loc.T("Branch.0083") : Loc.F("Branch.0084", SelectedCount);

    public string DeleteSelectedText => SelectedCount > 0 ? Loc.F("Branch.0085", SelectedCount) : Loc.T("Branch.0086");

    public string SelectAllText => Branches.Where(item => item.IsSelectable).All(item => item.IsSelected) && Branches.Any(item => item.IsSelectable) ? Loc.T("Branch.0087") : Loc.T("Branch.0088");

    private void RefreshSelectable()
    {
        // Not CanDelete: a batch in progress (busy) must not uncheck the rows still waiting their turn.
        foreach (var item in Branches) item.SetSelectable(IsSelecting && group.CanManageConversation && IsDeletable(item));
        RaiseSelection();
    }

    private void RaiseSelection()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(DeleteSelectedText));
        OnPropertyChanged(nameof(SelectAllText));
        CommandManager.InvalidateRequerySuggested();
    }

    private bool CanDelete(ConversationBranchItemViewModel item) => CanCreate && IsDeletable(item);

    // The sole branch can be deleted while it is on screen.
    private bool IsDeletable(ConversationBranchItemViewModel item) =>
        !item.IsSideQuestion && (!item.IsViewed || OrdinaryBranches.Count() == 1) && !item.IsSaving && Branches.Contains(item);

    private bool CanView(ConversationBranchItemViewModel item) => IsSupported && !item.IsViewed && Branches.Contains(item);

    private bool CanOpenWindow(ConversationBranchItemViewModel item) => IsSupported && Branches.Contains(item) && item.BranchId != pinnedBranchId;

    private bool CanMakePrimary(ConversationBranchItemViewModel item) => HasUnsupportedMembers && CanChange && !item.IsActive
        && Branches.Contains(item) && PrimaryBlockedReason is null && PrimaryConflict(item) is null;

    /// <summary>Each auto-participating friend's session in the shown branch.</summary>
    public ObservableCollection<BranchMemberStatusViewModel> Members { get; } = [];

    /// <summary>Reuse the live rows only when the manager is showing this window's actual branch.</summary>
    public ObservableCollection<BranchMemberStatusViewModel> PreviewMembers =>
        PreviewBranch is { IsViewed: true } ? Members : previewRows;

    public bool HasMembers => PreviewMembers.Count > 0;

    public string BranchCountText => Loc.F("Branch.Manager.Count", OrdinaryBranches.Count());
    public bool CanDeleteViewed => ViewedBranch is { } branch && IsDeletable(branch);
    public bool CanDeletePreview => PreviewBranch is { } branch && IsDeletable(branch);
    public string ManagerHint => IsPinned || HasNoParticipants ? FollowText : Loc.T("Branch.Manager.Hint");
    public string? MemberNotice => PreviewBranch?.Session switch
    {
        { OpenCount: 0 } => Loc.T("Branch.Manager.Start"),
        { OpenCount: > 0 } => Loc.F("Branch.Manager.Idle", group.IdleCloseMinutes),
        _ => null
    };

    /// <summary>Overall start state in the manager's preview, including pending and failed sessions.</summary>
    public string? ProgressText { get; private set; }

    public bool HasProgress => ProgressText is not null;
    public string? ReadySummary => PreviewMembers.Any(member => member.Phase == BranchMemberPhase.Unknown)
        ? null : Loc.F("Branch.0133", PreviewMembers.Count(member => member.Phase == BranchMemberPhase.Ready));

    /// <summary>"warn" when some friend failed / could not resume, "pending" while any is pending, else "ok".</summary>
    public string ProgressTone { get; private set; } = "ok";

    public string MembersHeading => Loc.F("Branch.0089", PreviewBranch?.Title ?? ActiveTitle);

    /// <summary>Most @branch references on one message (meta context_branches_per_message, fixed at 3 in this contract version).</summary>
    public int ContextLimit => ConversationBranchLimits.ContextBranchesPerMessage;

    /// <summary>Ordinary branches other than the current destination, most recently active first.</summary>
    public IReadOnlyList<ConversationBranchItemViewModel> ReferenceCandidates => OrdinaryBranches.Where(item => group.IsNewConversation || item.BranchId != ViewedBranchId).ToArray();

    /// <summary>The window is visible: keep the list and the session states fresh while messages arrive.</summary>
    public bool IsWindowOpen
    {
        get => windowOpen;
        set
        {
            if (!SetProperty(ref windowOpen, value)) return;
            previewSerial++;
            SetPreviewBranch(ViewedBranch);
            RebuildPreviewMembers();
            if (value)
            {
                // The rail can open this window before a chat has initialized the live projections.
                _ = group.ChatStream;
                group.Activity.PropertyChanged += OnActivityChanged;
                group.Activity.SetShown(this, true);
                RefreshMemberActivities();
                Error = null;
                _ = RefreshAsync();
                _ = RefreshSessionsAsync();
            }
            else
            {
                group.Activity.PropertyChanged -= OnActivityChanged;
                group.Activity.SetShown(this, false);
                foreach (var member in Members) member.SetActivity(null);
                if (!IsBusy) IsSelecting = false;
            }
        }
    }

    private void OnActivityChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        // HasRows is raised after ActivityBar finishes reconciling the whole roster.
        if (args.PropertyName == nameof(ActivityBarViewModel.HasRows)) RefreshMemberActivities();
    }

    private void RefreshMemberActivities()
    {
        if (!IsWindowOpen) return;
        var rows = group.Activity.AllRows.Where(row => row.IsWorking && row.Member?.MembershipId != null)
            .ToLookup(row => row.Member!.MembershipId);
        foreach (var member in Members)
        {
            var row = member.BranchId == ViewedBranchId && group.Branches == this
                ? rows[member.MembershipId].FirstOrDefault() : null;
            member.SetActivity(row, row?.Member?.AgentId is { } agentId ? group.Work.FindPlan(agentId) : null);
        }
    }

    public ICommand RefreshCommand { get; }
    public ICommand CreateCommand { get; }

    /// <summary>"查看": the main window shows that branch; a branch window opens it in its own window instead.</summary>
    public ICommand RequestSwitchCommand { get; }
    public ICommand OpenWindowCommand { get; }
    public ICommand MakePrimaryCommand { get; }

    // ---- 群消息参与, per branch (group-message-notifications.md, 2026-11-06) ------------------------------------
    // The header toggle follows the viewed branch. The service validates its version before saving.

    private (Guid BranchId, bool Value)? pendingNotify;
    private string? notifyError;

    /// <summary>Group conversations only; direct chats have no unmentioned-message delivery.</summary>
    public bool ShowsNotifySetting => IsSupported && IsGroupConversation && ViewedBranch?.IsSideQuestion != true;

    /// <summary>The shown branch's switch; while a change is in flight it shows the requested value, then the service's.</summary>
    public bool ViewedNotifyUnmentioned
    {
        get => pendingNotify is { } pending && pending.BranchId == ViewedBranchId
            ? pending.Value : ViewedBranch?.NotifyUnmentionedMembers ?? false;
        set
        {
            if (value == ViewedNotifyUnmentioned) return;
            _ = SetNotifyAsync(value);
        }
    }

    public bool CanEditNotify => ShowsNotifySetting && ViewedBranch is not null && pendingNotify is null && group.CanManageConversation;

    public bool IsNotifySaving => pendingNotify is { } pending && pending.BranchId == ViewedBranchId;

    public string NotifyToggleTip
    {
        get
        {
            if (IsNotifySaving) return Loc.T("Branch.0090");
            if (ViewedBranch is null) return Loc.T("Branch.0091");
            var enabled = ViewedNotifyUnmentioned;
            return (enabled ? Loc.T("Branch.0092") : Loc.T("Branch.0093"))
                + (CanEditNotify ? (enabled ? Loc.T("Branch.0094") : Loc.T("Branch.0095")) : string.Empty);
        }
    }

    public string? NotifyError
    {
        get => notifyError;
        private set { if (SetProperty(ref notifyError, value)) OnPropertyChanged(nameof(HasNotifyError)); }
    }

    public bool HasNotifyError => NotifyError is not null;

    private async Task SetNotifyAsync(bool value)
    {
        if (!CanEditNotify || ViewedBranch is not { } item)
        {
            OnPropertyChanged(nameof(ViewedNotifyUnmentioned));
            return;
        }
        var version = item.Version;
        var key = KeyFor($"notify:{item.BranchId:N}:{version}:{value}");
        pendingNotify = (item.BranchId, value);
        NotifyError = null;
        RaiseNotify();
        try
        {
            var result = await gateway.AdminAsync(admin => admin.UpdateConversationBranchSettingsAsync(projectId, item.BranchId,
                new UpdateConversationBranchSettingsCommand { ExpectedVersion = version, NotifyUnmentionedMembers = value },
                new CommandOptions { IdempotencyKey = key }));
            if (lifetime.IsCancellationRequested) return;
            attempt = null;
            if (result.Data.Version >= item.Version) item.Apply(result.Data with { IsActive = item.IsActive });
        }
        catch (Exception exception)
        {
            if (lifetime.IsCancellationRequested) return;
            if (exception is HarnessHubBusinessException { Code: not BusinessErrorCodes.StorageBusy }) attempt = null;
            if (ViewedBranchId == item.BranchId)
                NotifyError = exception is HarnessHubBusinessException { Code: BusinessErrorCodes.VersionConflict or BusinessErrorCodes.BranchConflict }
                    ? Loc.T("Branch.0096")
                    : DescribeError(exception);
            _ = RefreshAsync();
        }
        finally
        {
            pendingNotify = null;
            RaiseNotify();
        }
    }

    private void RaiseNotify()
    {
        OnPropertyChanged(nameof(ViewedNotifyUnmentioned));
        OnPropertyChanged(nameof(CanEditNotify));
        OnPropertyChanged(nameof(IsNotifySaving));
        OnPropertyChanged(nameof(NotifyToggleTip));
        CommandManager.InvalidateRequerySuggested();
    }
    public ICommand RequestDeleteCommand { get; }
    public ICommand DeleteSelectedCommand { get; }
    public ICommand ToggleSelectingCommand { get; }
    public ICommand SelectAllCommand { get; }
    public ICommand BeginRenameCommand { get; }
    public ICommand SaveRenameCommand { get; }
    public ICommand ResetTitleCommand { get; }
    public ICommand CancelRenameCommand { get; }

    /// <summary>The primary branch changed (not on the first report).</summary>
    public event Action? ActiveBranchChanged;

    /// <summary>The branch this window shows changed: the timeline, work panel, search and foreground report follow.</summary>
    public event Action? ViewedBranchChanged;

    /// <summary>Fresh session state is ready for activity and control projection.</summary>
    public event Action? SessionStateChanged;

    /// <summary>Permission menus need to distinguish an unavailable read from an observed native state.</summary>
    public string? SessionReadError { get; private set; }
    public bool HasSessionSnapshot => sessions is not null;

    public IReadOnlyList<MemberView> ActivityMembers
    {
        get
        {
            var now = DateTimeOffset.UtcNow;
            var branch = IsSupported ? ViewedBranchId : null;
            return lastMembers.Select(member => BranchReceiverProjection.Member(member, sessions, branch, now)).ToArray();
        }
    }

    public IReadOnlySet<Guid> NonBaseMemberships => sessions?.Items
        .Where(item => item.BranchId == ViewedBranchId && !item.IsBase).Select(item => item.MembershipId).ToHashSet() ?? [];

    internal ReceiverWorkspaceView? ViewedOpenWorkspace(Guid membershipId) => sessions?.Items.FirstOrDefault(item =>
        item.MembershipId == membershipId && item.BranchId == ViewedBranchId && item.State == "open")?.Workspace;

    internal (bool? Active, bool HasStarted) ModelSessionStatus(Guid? branchId, Guid? membershipId)
    {
        if (sessions is null || branchId is null || membershipId is null) return default;
        var session = FindSession(membershipId.Value, branchId);
        if (session is null or { State: "closed" }) return (false, false);
        if (session.Session == ReceiverSessionStates.Ready) return (true, true);

        // A temporarily missing live report does not erase evidence from this session generation.
        var hasStarted = session.HistoricalRuntime?.Generation == session.Workspace.Generation
            || session.Workspace.Applied is { State: "ready", NativeHistory: not null };
        return (session.Session is null ? null : false, hasStarted);
    }

    public static bool SupportsPermissionMode(MemberView member) =>
        member.Receiver?.Capabilities?.TryGetValue(ReceiverCapabilityKeys.LivePermissionModes, out var capability) == true
        && capability.State == ReceiverCapabilityStates.Supported;

    public bool IsPermissionSessionClosed(Guid branchId, Guid membershipId) =>
        sessions?.Items.Any(item => item.BranchId == branchId && item.MembershipId == membershipId && item.State == "closed") == true;

    /// <summary>Closed sessions accept the next-open preference; open sessions require their own current native report.</summary>
    public string? PermissionModeUnavailableReason(Guid branchId, MemberView member)
    {
        if (!IsSupported || ViewedBranchId != branchId) return Loc.T("Settings.0239");
        if (!SupportsPermissionMode(member)) return Loc.T("Settings.0213");
        if (member.Receiver is not { Status: ReceiverStatuses.Live, ReceiverInstanceId: { } instance, ExpiresAt: { } expires } || expires <= DateTimeOffset.UtcNow
            || member.ParticipationConnectorId is not { } connector) return Loc.T("Settings.0220");
        if (!group.CanManageConversation) return Loc.T("Settings.0216");
        var session = FindSession(member.MembershipId, branchId);
        if (session is null || member.Workspace is not { } workspace) return Loc.T("Branch.0097");
        if (workspace.BranchId != branchId || workspace.Generation != session.Workspace.Generation || workspace.RequestId != session.Workspace.RequestId)
            return Loc.T("Settings.0239");
        if (session.State == "closed") return null;
        if (session.State != "open" || session.ConnectorId != connector || session.ReceiverInstanceId != instance || session.ReportedAt is null
            || session.Session != ReceiverSessionStates.Ready || session.Queue is null
            || session.Workspace.Applied is not { State: "ready" } receipt || receipt.Generation != workspace.Generation || receipt.RequestId != workspace.RequestId)
            return Loc.T("Branch.0098");
        return null;
    }

    public async Task<string?> SetPermissionModeAsync(Guid branchId, MemberView member, string mode, string idempotencyKey)
    {
        if (PermissionModeUnavailableReason(branchId, member) is { } unavailable) return unavailable;
        var workspace = member.Workspace!;
        var connector = member.ParticipationConnectorId!.Value;
        var instance = member.Receiver!.ReceiverInstanceId!.Value;
        try
        {
            await gateway.AdminAsync(admin => admin.RequestReceiverPermissionModeAsync(projectId,
                new RequestReceiverPermissionModeCommand
                {
                    BranchId = branchId, MembershipId = member.MembershipId, PermissionMode = mode,
                    ExpectedGeneration = workspace.Generation, ExpectedRequestId = workspace.RequestId,
                    ExpectedConnectorId = connector, ExpectedReceiverInstanceId = instance,
                    ExpectedPermissionRevision = workspace.PermissionRevision
                },
                new CommandOptions { IdempotencyKey = idempotencyKey }, lifetime.Token));
            if (!lifetime.IsCancellationRequested) await RefreshSessionsAsync();
            return null;
        }
        catch (Exception exception)
        {
            // Refresh the display only. Never replace the captured CAS fences and silently resend a permission request.
            if (!lifetime.IsCancellationRequested)
            {
                try { await RefreshSessionsAsync(); }
                catch (Exception) { } // Keep the original command failure if the refresh also fails.
            }
            return lifetime.IsCancellationRequested ? null : exception is HarnessHubBusinessException
                { Code: BusinessErrorCodes.ParticipationConflict or BusinessErrorCodes.ParticipationStale }
                ? Loc.T("Branch.0099") : DescribeError(exception);
        }
    }

    public event Action<Guid>? BranchDeleted;

    /// <summary>Asks the conversation's view to show the branch window (e.g. "切换到该分支" from a search hit).</summary>
    public event Action? ShowRequested;

    /// <summary>"在新窗口打开": the host opens (or brings forward) the window bound to this branch.</summary>
    public event Action<Guid>? OpenWindowRequested;

    public IReadOnlyList<ConversationBranchItemViewModel> SideQuestions { get; private set; } = [];
    public bool HasSideQuestions => SideQuestions.Count > 0;
    internal bool CanStartSideQuestion => !lifetime.IsCancellationRequested && gateway.SupportsSideQuestionStart
        && CanCreate && ViewedBranchId.HasValue && ViewedBranch?.IsSideQuestion != true && !group.IsTaskConversation;

    public sealed record QuestionRow(ConversationBranchItemViewModel Thread, MemberViewModel? Recipient)
    {
        public string Name => Recipient?.Name ?? Loc.T("Chat.SideQuestion.Unavailable");
        public string Label => $"{Name} · {Thread.Title}";
    }

    public IReadOnlyList<QuestionRow> QuestionRows { get; private set; } = [];

    internal void RefreshQuestionRows()
    {
        if (!IsPinned || ViewedBranch is not { IsSideQuestion: true } selected) return;
        var rows = Branches.Where(item => item == selected || item.IsSideQuestion
                && selected.SideQuestionSourceBranchId.HasValue && item.SideQuestionSourceBranchId == selected.SideQuestionSourceBranchId
                && (gateway.SupportsSideQuestionStart || item.MessageCount > 0 || item.WorkspaceFolderLocked == true))
            .OrderByDescending(item => item.LastActiveAt).ThenByDescending(item => item.Ordinal)
            .Select(item =>
            {
                var id = item.SideQuestionRecipientAgentId ?? group.DirectAgentId;
                var recipient = group.Members.FirstOrDefault(m => m.AgentId == id)
                    ?? group.BranchViewSource?.Members.FirstOrDefault(m => m.AgentId == id);
                if (recipient is null && branchRoster.FirstOrDefault(m => m.AgentId == id && !m.Archived
                    && m.ScopeBranchId == item.SideQuestionSourceBranchId) is { } clone)
                    recipient = QuestionRows.FirstOrDefault(row => row.Recipient is { } prior && prior.AgentId == id && prior.Name == clone.Name)?.Recipient
                        ?? ContractMapping.ToMember(clone, [], group.Avatars);
                return new QuestionRow(item, recipient);
            }).ToArray();
        if (QuestionRows.SequenceEqual(rows)) return;
        QuestionRows = rows;
        OnPropertyChanged(nameof(QuestionRows));
    }

    private void RefreshSideQuestions()
    {
        RefreshQuestionRows();
        // Older Hubs also returned abandoned drafts. A cleared but previously used branch retains its folder lock.
        var next = Branches.Where(item => item.IsSideQuestion && item.SideQuestionSourceBranchId is { } source
            && source == ViewedBranchId && (gateway.SupportsSideQuestionStart || item.MessageCount > 0 || item.WorkspaceFolderLocked == true)).ToArray();
        if (SideQuestions.SequenceEqual(next)) return;
        SideQuestions = next;
        OnPropertyChanged(nameof(SideQuestions));
        OnPropertyChanged(nameof(HasSideQuestions));
        group.RefreshChatStream();
    }

    // ---- Inputs from the live connection ---------------------------------------------------------------

    /// <summary>The project's primary branch and revision from a snapshot or event; older revisions are ignored.</summary>
    public void ApplyProject(Guid? active, long revision)
    {
        if (active is null) return;
        if (activeBranchId is not null && revision < branchRevision) return;
        var first = activeBranchId is null;
        SetActive(active.Value, revision);
        // The header pill and 后台任务 subtitle name the branch and its state: read both lists once up front.
        if (first && !listLoaded) _ = RefreshAsync();
        if (first) _ = RefreshSessionsAsync();
    }

    /// <summary>conversation.branch_changed / branch_updated / branch_deleted (no recipients; desktop refresh only).</summary>
    public void ApplyEvent(string type, JsonElement payload)
    {
        if (type is "conversation.branch_changed" or "conversation.branch_deleted" && payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("active_branch_id", out var active) && active.TryGetGuid(out var activeId)
            && payload.TryGetProperty("branch_revision", out var revision) && revision.TryGetInt64(out var value))
        {
            ApplyProject(activeId, value);
        }

        if (type == "conversation.branch_deleted" && payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("branch_id", out var deleted) && deleted.TryGetGuid(out var deletedId))
            NoteDeleted(deletedId);
        // C5 清除聊天记录：清除点前进时通知连接重读这个分支的时间线。
        if (type == "conversation.branch_updated" && payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("branch_id", out var updated) && updated.TryGetGuid(out var updatedId)
            && payload.TryGetProperty("history_cleared_after_seq", out var cleared) && cleared.TryGetInt64(out var clearedSeq))
            NoteHistoryCleared(updatedId, clearedSeq);
        if (listLoaded || windowOpen) _ = RefreshAsync();
        _ = RefreshSessionsAsync();
    }

    private readonly Dictionary<Guid, long> clearedAfter = [];

    // The list carries clears that predate this window; a live event can be ahead of that list.
    internal long ViewedHistoryClearedAfterSeq => ViewedBranchId is { } id
        ? Math.Max(clearedAfter.GetValueOrDefault(id), ViewedBranch?.HistoryClearedAfterSeq ?? 0)
        : 0;

    /// <summary>Raised with the branch id when that branch's history was cleared (C5); the connection reloads it if shown.</summary>
    public event Action<Guid>? HistoryCleared;

    internal void NoteHistoryCleared(Guid branchId, long clearedSeq)
    {
        if (clearedSeq <= 0 || clearedAfter.TryGetValue(branchId, out var known) && known >= clearedSeq) return;
        clearedAfter[branchId] = clearedSeq;
        HistoryCleared?.Invoke(branchId);
    }

    /// <summary>
    /// 清除聊天记录（2026-11-10 一期 R10 / C5）：返回错误文案或 null。成功后本地立即按清除点重读，不等事件。
    /// </summary>
    public async Task<string?> ClearHistoryAsync(Guid branchId)
    {
        try
        {
            var result = await gateway.AdminAsync(admin => admin.ClearConversationBranchHistoryAsync(projectId, branchId,
                new CommandOptions { IdempotencyKey = KeyFor($"clear-history:{branchId:N}:{Guid.NewGuid():N}") }));
            Branches.FirstOrDefault(item => item.BranchId == branchId)?.Apply(result.Data);
            NoteHistoryCleared(branchId, result.Data.HistoryClearedAfterSeq);
            return null;
        }
        catch (Exception exception)
        {
            return DescribeError(exception);
        }
    }

    /// <summary>清除这个会话所有好友的上下文（全部重开，C5 批量接口）：返回错误文案或 null。</summary>
    public async Task<string?> ReopenAllSessionsAsync(Guid branchId)
    {
        try
        {
            var result = await gateway.AdminAsync(admin => admin.ReopenConversationBranchSessionsAsync(projectId, branchId,
                new CommandOptions { IdempotencyKey = KeyFor($"reopen-all:{branchId:N}:{Guid.NewGuid():N}") }));
            ApplyList(result.Data);
            _ = RefreshSessionsAsync();
            return null;
        }
        catch (Exception exception)
        {
            return DescribeError(exception);
        }
    }

    /// <summary>A message landed (sending opens sessions): counts and "最近活动" move while somebody looks.</summary>
    public void NoteMessages()
    {
        if (windowOpen) _ = RefreshAsync();
    }

    internal bool SharesReadStateAcrossWindows { get; set; }

    /// <summary>Hosted windows acknowledge read positions when their own content is applied.</summary>
    public bool IsForeground(Guid branchId) => branchId == ViewedBranchId
        || !SharesReadStateAcrossWindows && Branches.FirstOrDefault(item => item.BranchId == branchId)?.Session is { Foreground: true };

    /// <summary>A friend's message landed in <paramref name="branchId"/>; counts as unread when no window shows that branch.</summary>
    public void NoteFriendMessage(Guid branchId, long seq = 0)
    {
        if (seq > 0)
        {
            group.NoteBranchMessage(branchId, seq, IsForeground(branchId));
            return;
        }
        if (IsForeground(branchId) || Branches.FirstOrDefault(item => item.BranchId == branchId) is not { } item) return;
        item.AddUnread();
        RaiseUnread();
    }

    private void RaiseUnread()
    {
        OnPropertyChanged(nameof(OtherUnreadCount));
        OnPropertyChanged(nameof(OtherUnreadText));
        OnPropertyChanged(nameof(HasOtherUnread));
        OnPropertyChanged(nameof(ButtonName));
    }

    internal void NotifyUnreadChanged() => RaiseUnread();

    /// <summary>receiver.* / membership.* events: sessions opened, closed, confirmed or failed.</summary>
    public void NoteReceiverChanged() => _ = RefreshSessionsAsync();

    /// <summary>The live connection went to the background or was suspended: no clock, no queries meanwhile.</summary>
    public void SetPaused(bool value)
    {
        if (paused == value) return;
        paused = value;
        UpdateClock();
        if (!value)
        {
            if (listLoaded && !initialViewApplied && !IsPinned) ApplyInitialView(activeBranchId);
            _ = RefreshSessionsAsync();
        }
    }

    /// <summary>Use this window's merged roster for chat and the full snapshot for other branches' temporary members.</summary>
    internal bool IsVisibleMember(MemberView member, Guid? branchId) =>
        MemberVisibility.InBranch(member, branchId)
        || (branchId.HasValue && ViewedBranchId == branchId && ViewedBranch is { IsSideQuestion: true } side
            && member.ScopeBranchId.HasValue && member.AgentId == side.SideQuestionRecipientAgentId);

    public void ApplyMembers(IReadOnlyList<MemberView> members, IReadOnlyList<MemberView>? allMembers = null)
    {
        var viewed = ViewedBranchId;
        lastMembers = members.Where(member => IsVisibleMember(member, viewed)).ToArray();
        // A branch read may be newer than the snapshot, including removal of a temporary member.
        // Only supplement it with clones outside the branch that was read.
        var roster = lastMembers.Concat((allMembers ?? members).Where(member =>
            member.ScopeBranchId is not null && !IsVisibleMember(member, viewed))).ToArray();
        var changed = !branchRoster.Where(IsEligible).Select(member => (member.MembershipId, member.ScopeBranchId))
            .SequenceEqual(roster.Where(IsEligible).Select(member => (member.MembershipId, member.ScopeBranchId)));
        branchRoster = roster;
        RefreshQuestionRows();
        if (changed && sessions is not null) ApplySessions();
        else RebuildMembers();
        // A snapshot may observe an accepted receiver report before the session list does: the shown state keeps the
        // list's last report (no blank in between) and the out-of-date list is re-read.
        if (SessionReadError is not null || SessionsBehindSnapshot(members, ViewedBranchId))
            _ = RefreshSessionsAsync();
    }

    private bool SessionsBehindSnapshot(IReadOnlyList<MemberView> members, Guid? viewedBranchId)
    {
        if (sessionsByMember is null) return false;
        foreach (var member in members)
        foreach (var session in sessionsByMember[member.MembershipId])
        {
            if (session.ReportedAt is not null && member.Receiver is not { Status: ReceiverStatuses.Live })
                return true;
            if (member.Receiver is not { Status: ReceiverStatuses.Live } receiver) continue;
            if (session.ReportedAt is null && receiver.ReportedAt is not null
                && !(session.IsBase && session.ConnectorId is null && session.Activity is null))
                return true;
            if (session.ReportedAt is { } reportedAt && receiver.ReportedAt > reportedAt) return true;
            if (session.ReportedAt is not null && receiver.ReceiverInstanceId is not null
                && session.ReceiverInstanceId != receiver.ReceiverInstanceId)
                return true;
            if (session.IsBase && session.ReportedAt is not null && member.Workspace is { } workspace
                && workspace.BranchId == session.BranchId
                && workspace.Generation == session.Workspace.Generation
                && workspace.RequestId == session.Workspace.RequestId
                && BaseReceiverDiffers(session, receiver))
                return true;
        }
        if (viewedBranchId is { } viewed)
        {
            foreach (var member in members)
            {
                if (member.MembershipId == Guid.Empty || member.Workspace?.BranchId != viewed
                    || member.Receiver is not { Status: ReceiverStatuses.Live, ReportedAt: not null })
                    continue;
                if (FindSession(member.MembershipId, viewed) is null)
                    return true;
            }
        }
        return false;
    }

    private static bool BaseReceiverDiffers(BranchSessionView session, ReceiverStatusView receiver)
    {
        if (!string.Equals(session.Session, receiver.Session, StringComparison.Ordinal)) return true;
        if (!string.Equals(session.Activity, receiver.Activity, StringComparison.Ordinal)) return true;
        if (!Equals(session.ActiveTurn, receiver.ActiveTurn)) return true;
        if (!Equals(session.TurnStop, receiver.TurnStop)) return true;
        if (!Equals(session.LastOutcome, receiver.LastOutcome)) return true;
        // Desktop BranchSessionView synthesizes model_unavailable only on a queued base session whose route model failed.
        var syntheticModelUnavailable = session.Activity == ReceiverActivities.Queued
            && session.Error?.Code == BranchSessionView.ModelUnavailableErrorCode
            && receiver.Error is null;
        return !syntheticModelUnavailable && !Equals(session.Error, receiver.Error);
    }

    // ---- Queries and commands ---------------------------------------------------------------------------

    /// <summary>Reads the list once at a time; a request while reading reads once more afterwards.</summary>
    public Task RefreshAsync()
    {
        if (!IsSupported || lifetime.IsCancellationRequested) return Task.CompletedTask;
        if (refreshing)
        {
            refreshAgain = true;
            return refreshCompletion?.Task ?? Task.CompletedTask;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        refreshCompletion = completion;
        refreshing = true;
        _ = RunRefreshLoopAsync(completion);
        return completion.Task;
    }

    private async Task RunRefreshLoopAsync(TaskCompletionSource completion)
    {
        IsLoading = !listLoaded;
        try
        {
            do
            {
                refreshAgain = false;
                var serial = ++listSerial;
                var view = await gateway.QueryAsync((queries, token) => queries.GetConversationBranchesAsync(projectId, token), lifetime.Token);
                if (lifetime.IsCancellationRequested || serial != listSerial) return;
                ApplyList(view);
            }
            while (refreshAgain && !lifetime.IsCancellationRequested);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (!lifetime.IsCancellationRequested) Error = DescribeError(exception);
        }
        finally
        {
            refreshing = false;
            if (ReferenceEquals(refreshCompletion, completion)) refreshCompletion = null;
            if (!lifetime.IsCancellationRequested) IsLoading = false;
            completion.TrySetResult();
        }
    }

    /// <summary>Reads every friend's sessions in this conversation (desktop-only list); coalesced like the branch list.</summary>
    public async Task RefreshSessionsAsync()
    {
        if (!IsSupported || lifetime.IsCancellationRequested || paused) return;
        if (sessionsRefreshing) { sessionsAgain = true; return; }
        sessionsRefreshing = true;
        try
        {
            do
            {
                sessionsAgain = false;
                var serial = ++sessionSerial;
                var view = await gateway.AdminAsync(admin => admin.GetBranchSessionsAsync(projectId, lifetime.Token));
                if (lifetime.IsCancellationRequested || serial != sessionSerial || view.ProjectId != projectId) return;
                // A session list is replaced as a whole. Share its index across runtime ticks and previews.
                sessionsByMember = view.Items.ToLookup(item => item.MembershipId);
                unsupportedMembers = view.UnsupportedMembershipIds.ToHashSet();
                sessions = view;
                SessionReadError = null;
                ApplySessions();
                SessionStateChanged?.Invoke();
                // Legacy permission state is the session list itself. Reading it again
                // from this callback would continuously schedule another session read.
                if (!PermissionSettings.UsesReceiverPermissions) _ = PermissionSettings.RefreshAsync();
            }
            while (sessionsAgain && !lifetime.IsCancellationRequested && !paused);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            // Status stays as last read (or generic); the branch window shows why.
            if (!lifetime.IsCancellationRequested)
            {
                SessionReadError = DescribeError(exception);
                if (windowOpen) Error = SessionReadError;
            }
        }
        finally
        {
            sessionsRefreshing = false;
        }
    }

    /// <summary>Ensures the list is read (for the "@" picker); does nothing when it already is.</summary>
    public Task EnsureListAsync() => listLoaded || !IsSupported
        ? Task.CompletedTask
        : refreshCompletion?.Task ?? RefreshAsync();

    /// <summary>From a search hit in another branch: show it here (main window) or in its own window (branch window).</summary>
    public async Task RequestSwitchToAsync(Guid branchId)
    {
        await EnsureListAsync();
        if (Branches.FirstOrDefault(item => item.BranchId == branchId) is not { } target) return;
        if (IsPinned) { if (target.BranchId != pinnedBranchId) OpenWindowRequested?.Invoke(target.BranchId); return; }
        ShowRequested?.Invoke();
        View(target);
    }

    private void View(ConversationBranchItemViewModel target)
    {
        if (!Branches.Contains(target)) return;
        if (IsPinned)
        {
            if (target.BranchId != pinnedBranchId) OpenWindowRequested?.Invoke(target.BranchId);
            return;
        }
        viewChosen = true;
        viewSelectionSerial++;
        SetViewed(target.BranchId);
        group.LeaveNewConversation();
        // Remembered on this computer: the next start opens this branch again (main window only, never a branch window).
        group.PreferredBranchId = target.BranchId;
        Notice = null;
    }

    private void SetViewed(Guid? id)
    {
        if (IsPinned) id = pinnedBranchId;
        var previous = ViewedBranchId;
        viewedBranchId = id;
        if (previous != id) lastMembers = branchRoster.Where(member => MemberVisibility.InBranch(member, id)).ToArray();
        foreach (var item in Branches) item.SetViewed(item.BranchId == id);
        SetPreviewBranch(ViewedBranch);
        if (!paused && id is { } branchId)
        {
            group.MarkKnownBranchRead(branchId);
            Branches.FirstOrDefault(item => item.BranchId == branchId)?.ClearUnread();
        }
        if (previous != id)
        {
            foreach (var editing in Branches.Where(item => item.IsEditing)) editing.EndEdit();
            NotifyError = null;
            // Notify ProjectConnection first so ResetTimeline clears old-branch items before ViewedBranchId
            // property notifications trigger ChatStreamProjection.Rebuild().
            ViewedBranchChanged?.Invoke();
        }
        RefreshSelectable();
        RebuildMembers();
        RaiseUnread();
        if (previous != id)
        {
            RefreshSideQuestions();
        }
    }

    public void RefreshViewProperties()
    {
        foreach (var name in new[] { nameof(ViewedBranchId), nameof(ViewedBranch), nameof(IsViewingPrimary), nameof(ActiveTitle), nameof(PrimaryTitle),
            nameof(ButtonName), nameof(ButtonTip), nameof(ViewedSession), nameof(IsSessionOpen), nameof(SessionStateText), nameof(SessionTone), nameof(HeaderTag),
            nameof(FollowText), nameof(SendHint), nameof(HasSendHint), nameof(MembersHeading), nameof(ReferenceCandidates),
            nameof(ManagerHint), nameof(MemberNotice), nameof(BranchCountText), nameof(CanDeleteViewed), nameof(CanDeletePreview),
            nameof(HasUnsupportedMembers), nameof(UnsupportedNote), nameof(PrimaryBlockedReason), nameof(HasPrimaryBlockedReason),
            nameof(BlockedReason), nameof(HasBlockedReason), nameof(ShowsNotifySetting), nameof(ViewedNotifyUnmentioned), nameof(CanEditNotify),
            nameof(IsNotifySaving), nameof(NotifyToggleTip) })
            OnPropertyChanged(name);
        CommandManager.InvalidateRequerySuggested();
    }

    internal bool SupportsNewBranchStart => gateway.SupportsNewBranchStart;
    internal bool SupportsNewBranchModels => gateway.SupportsNewBranchModels;

    internal RouteModelPickerViewModel CreateDraftPicker(MemberViewModel member, Action changed)
    {
        var picker = new RouteModelPickerViewModel(gateway, projectId, routeMemberName: member.Name)
        {
            NewBranchSelectionChanged = changed
        };
        picker.SetRoute(member.MembershipId);
        return picker;
    }


    internal async Task<Guid?> SendNewBranchAsync(MessageItemViewModel message, long generation)
    {
        if (lifetime.IsCancellationRequested || gateway.Generation != generation || !CanCreate)
            throw new ComposerAttachmentException(Loc.T("Branch.0082"));
        var result = await new ProjectMessageChannel(gateway, projectId).SendCommandAsync(message, startNewBranch: true);
        if (result is null) throw new ComposerAttachmentException(Loc.T("Shell.0065"));
        var receipt = result.Data;
        if (receipt.MessageId == Guid.Empty || receipt.BranchId is not { } id || id == Guid.Empty
            || receipt.Branch is { } branch && (branch.BranchId != id || branch.ProjectId != projectId
                || ConversationBranchItemViewModel.IsSide(branch))) return null;
        if (lifetime.IsCancellationRequested || gateway.Generation != generation) return null;
        // A simultaneous event may have already published the row. A pre-send read must not remove it.
        if (refreshing || HasNoBranches || receipt.Branch is null) await RefreshAsync();
        if (lifetime.IsCancellationRequested || gateway.Generation != generation) return null;
        if (OrdinaryBranches.All(row => row.BranchId != id))
        {
            if (receipt.Branch is not { } committed || deletedBranches.Contains(id)) return null;
            Branches.Insert(0, new ConversationBranchItemViewModel(committed) { SelectionChanged = RaiseSelection });
            RefreshSelectable();
            group.RaiseRailBranches();
        }
        return id;
    }

    internal int AttachmentLimit => gateway.AttachmentsPerMessageLimit;

    internal async Task<Guid?> SendSideQuestionAsync(MessageItemViewModel message, StartSideQuestionInput start, long generation)
    {
        if (!CanStartSideQuestion || gateway.Generation != generation || ViewedBranchId != start.SourceBranchId
            || !group.Members.Any(member => member.AgentId == start.RecipientAgentId
                && (!member.IsClone || member.ScopeBranchId == start.SourceBranchId)))
            throw new HarnessHubBusinessException(BusinessErrorCodes.NotFound, Loc.T("Chat.SideQuestion.Unavailable"));

        var result = await new ProjectMessageChannel(gateway, projectId).SendCommandAsync(message, start);
        if (result is null) throw new ComposerAttachmentException(Loc.T("Shell.0065"));
        if (result.Data.MessageId == Guid.Empty || result.Data.BranchId is not { } branchId
            || branchId == Guid.Empty || branchId == start.SourceBranchId) return null;
        // Let a pre-send list read finish before publishing the receipt, so it cannot remove the new window.
        if (refreshing || result.Data.Branch is null) await RefreshAsync();
        if (lifetime.IsCancellationRequested || gateway.Generation != generation) return null;
        if (result.Data.Branch is { } committed)
        {
            if (committed.BranchId != branchId || committed.ProjectId != projectId || !committed.IsSideQuestion
                || (committed.SideQuestionRecipientAgentId != start.RecipientAgentId
                    && !(group.IsDirect && start.RecipientAgentId == group.DirectAgentId && committed.SideQuestionRecipientAgentId is null))) return null;
            // The branch event can race the command receipt. Keep an already refreshed row and its newer state.
            if (!Branches.Any(item => item.BranchId == branchId))
            {
                Branches.Insert(0, new ConversationBranchItemViewModel(committed));
                RefreshSideQuestions();
            }
        }
        return branchId;
    }

    internal long ConnectionGeneration => gateway.Generation;

    internal void OpenSentSideQuestion(Guid branchId)
    {
        if (!lifetime.IsCancellationRequested) OpenWindowRequested?.Invoke(branchId);
    }

    /// <summary>Create a branch in the manager without opening a window or changing the chat.</summary>
    public async Task<ConversationBranchItemViewModel?> CreateForPreviewAsync(string? title)
    {
        if (!CanCreate || lifetime.IsCancellationRequested) return null;
        await EnsureListAsync();
        if (!listLoaded || lifetime.IsCancellationRequested) return null;
        title = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        if (title is not null && (title.Length > ConversationBranchLimits.TitleMaxLength || title.Any(char.IsControl)))
        {
            Error = Loc.F("Branch.0147", ConversationBranchLimits.TitleMaxLength);
            return null;
        }
        // A late receipt must not replace a newer selection or reopen a dismissed preview.
        var serial = previewSerial;
        var created = await CreateAsync(title, forPreview: true);
        if (created is not null && serial == previewSerial) Preview(created);
        return created;
    }

    private async Task<ConversationBranchItemViewModel?> CreateAsync(string? title = null, bool forPreview = false)
    {
        if (!CanCreate || activeBranchId is not { } active || lifetime.IsCancellationRequested) return null;
        var revision = branchRevision;
        var existing = Branches.Select(item => item.BranchId).ToHashSet();
        var key = KeyFor($"create-only:{active:N}:{revision}:{title}");
        ConversationBranchView? Created(ConversationBranchesView view) => view.Branches
            .Where(item => !ConversationBranchItemViewModel.IsSide(item) && !existing.Contains(item.BranchId)).MaxBy(item => item.Ordinal);
        var result = await RunBranchCommandAsync(
            () => gateway.AdminAsync(admin => admin.CreateConversationBranchAsync(projectId,
                new CreateConversationBranchCommand { ExpectedBranchRevision = revision, ExpectedActiveBranchId = active, CreateOnly = true, Title = title },
                new CommandOptions { IdempotencyKey = key })),
            view => Loc.F("Branch.0101", Created(view)?.Title ?? Loc.T("Branch.0100"))
                + (forPreview ? string.Empty : active == Guid.Empty ? Loc.T("Branch.0102") : Loc.T("Branch.0103")));
        return result is not null && Created(result) is { } created
            ? OrdinaryBranches.FirstOrDefault(item => item.BranchId == created.BranchId) : null;
    }

    /// <summary>
    /// 分支 fork（2026-11-10 一期，左侧分支项右键）：新建一个「源 · 分叉」会话并转到它，返回新分支 id；
    /// 调用方再把源分支作为引用放进输入框，好友处理第一条消息时读取源分支截至此刻的公开记录。服务端没有复制历史的接口，
    /// 所以 fork = 新会话 + 引用，不伪造已复制的历史。
    /// </summary>
    public async Task<Guid?> ForkAsync(ConversationBranchItemViewModel source)
    {
        if (!CanCreate || activeBranchId is not { } active) return null;
        var revision = branchRevision;
        var existing = Branches.Select(item => item.BranchId).ToHashSet();
        var title = source.Title.Length > 40 ? source.Title[..40] + "…" : source.Title;
        var key = KeyFor($"fork:{source.BranchId:N}:{revision}");
        await RunBranchCommandAsync(
            () => gateway.AdminAsync(admin => admin.CreateConversationBranchAsync(projectId,
                new CreateConversationBranchCommand { ExpectedBranchRevision = revision, ExpectedActiveBranchId = active, CreateOnly = true, Title = Loc.F("Branch.0104", title) },
                new CommandOptions { IdempotencyKey = key })),
            view => Loc.F("Branch.0105", source.Title));
        var created = OrdinaryBranches.Where(item => !existing.Contains(item.BranchId)).MaxBy(item => item.Ordinal);
        if (created is null) return null;
        View(created);
        return created.BranchId;
    }

    /// <summary>Rail “新建分支”: creates an empty branch, shows it here, and returns it (null on failure).</summary>
    public async Task<ConversationBranchItemViewModel?> CreateAndViewAsync()
    {
        var created = await CreateAsync();
        if (created is null) return null;
        View(created);
        return created;
    }

    /// <summary>Rail click on a branch row: show it in this window (a branch window opens its own instead).</summary>
    public void ViewFromRail(ConversationBranchItemViewModel item)
    {
        if (Branches.FirstOrDefault(row => row.BranchId == item.BranchId) is not { } live) return;
        if (CanView(live)) View(live);
        else group.LeaveNewConversation();
    }

    /// <summary>"设为主分支" (BS-3): only friends whose receiver cannot run several branches move; the service gates it as a switch.</summary>
    private async Task SwitchAsync(ConversationBranchItemViewModel target)
    {
        if (!CanChange || activeBranchId is not { } active || target.IsActive) return;
        var revision = branchRevision;
        var key = KeyFor($"switch:{active:N}:{target.BranchId:N}:{revision}");
        await RunBranchCommandAsync(
            () => gateway.AdminAsync(admin => admin.SwitchConversationBranchAsync(projectId,
                new SwitchConversationBranchCommand { ExpectedBranchRevision = revision, ExpectedActiveBranchId = active, BranchId = target.BranchId },
                new CommandOptions { IdempotencyKey = key })),
            _ => Loc.F("Branch.0106", target.Title, Join(UnsupportedNames())));
        _ = RefreshSessionsAsync();
    }

    /// <summary>
    /// One or several branches through the popup confirmation: the window names them and their messages; confirming deletes
    /// them one by one (each with the current revision and its own version). A failure stops there, stays in the window with
    /// what was already deleted and why the next one was not, and the rest stay selected.
    /// </summary>
    internal async Task DeleteAsync(IReadOnlyList<ConversationBranchItemViewModel> requested,
        Func<ConfirmRequest, Task<bool>>? confirm = null)
    {
        var targets = requested.Where(CanDelete).ToList();
        confirm ??= Confirm;
        if (targets.Count == 0 || confirm is null) return;
        var messages = targets.Sum(item => item.MessageCount);
        var names = string.Join("、", targets.Take(5).Select(item => $"「{item.Title}」")) + (targets.Count > 5 ? Loc.F("Branch.0107", targets.Count) : string.Empty);
        var request = new ConfirmRequest(
            targets.Count == 1 ? Loc.T("Branch.0108") : Loc.F("Branch.0109", targets.Count),
            (targets.Count == 1 ? Loc.F("Branch.0110", names, messages) : Loc.F("Branch.0111", names, messages))
                + Loc.T("Branch.0112")
                + (OrdinaryBranches.Count() == 1 ? Loc.T("Branch.0113") : ""),
            targets.Count == 1 ? Loc.T("Common.Delete") : Loc.F("Branch.0114", targets.Count),
            () => DeleteConfirmedAsync(targets));
        Error = null;
        Notice = null;
        var confirmed = await confirm(request);
        if (lifetime.IsCancellationRequested) return;
        if (confirmed && IsSelecting && SelectedCount == 0) IsSelecting = false;
    }

    private async Task<string?> DeleteConfirmedAsync(List<ConversationBranchItemViewModel> remaining)
    {
        var deleted = new List<string>();
        IsBusy = true;
        try
        {
            foreach (var target in remaining.ToList())
            {
                var error = await DeleteOneAsync(target);
                if (lifetime.IsCancellationRequested) return null;
                if (error is not null)
                {
                    if (deleted.Count > 0) Notice = Loc.F("Branch.0115", Join(deleted.Select(title => $"「{title}」").ToList()));
                    return (deleted.Count > 0 ? Loc.F("Branch.0116", deleted.Count) : string.Empty) + Loc.F("Branch.0117", target.Title, error);
                }
                remaining.Remove(target);
                target.IsSelected = false;
                deleted.Add(target.Title);
            }
            Notice = deleted.Count == 1 ? Loc.F("Branch.0118", deleted[0]) : Loc.F("Branch.0119", deleted.Count);
            return null;
        }
        finally
        {
            if (!lifetime.IsCancellationRequested) IsBusy = false;
            RefreshSelectable();
        }
    }

    private async Task<string?> DeleteOneAsync(ConversationBranchItemViewModel target)
    {
        if (!IsDeletable(target) || activeBranchId is not { } active) return Loc.T("Branch.0120");
        var revision = branchRevision;
        var version = target.Version;
        var key = KeyFor($"delete:{active:N}:{target.BranchId:N}:{revision}:{version}");
        try
        {
            var result = await gateway.AdminAsync(admin => admin.DeleteConversationBranchAsync(projectId, target.BranchId,
                new DeleteConversationBranchCommand { ExpectedBranchRevision = revision, ExpectedActiveBranchId = active, ExpectedVersion = version },
                new CommandOptions { IdempotencyKey = key }));
            if (lifetime.IsCancellationRequested) return null;
            attempt = null;
            listSerial++;
            ApplyList(result.Data);
            return null;
        }
        catch (Exception exception)
        {
            if (lifetime.IsCancellationRequested) return null;
            if (exception is HarnessHubBusinessException { Code: not BusinessErrorCodes.StorageBusy }) attempt = null;
            if (exception is HarnessHubBusinessException { Code: BusinessErrorCodes.BranchConflict or BusinessErrorCodes.InvalidTransition or BusinessErrorCodes.VersionConflict or BusinessErrorCodes.NotFound })
                _ = RefreshAsync();
            return DescribeError(exception);
        }
    }

    private void NoteDeleted(Guid id)
    {
        if (PreviewBranch?.BranchId == id)
        {
            SetPreviewBranch(ViewedBranchId == id ? null : ViewedBranch);
            RebuildPreviewMembers();
        }
        group.ForgetBranchUnread(id);
        if (deletedBranches.Add(id)) BranchDeleted?.Invoke(id);
    }

    private async Task<ConversationBranchesView?> RunBranchCommandAsync(Func<Task<CommandResult<ConversationBranchesView>>> call, Func<ConversationBranchesView, string> describe)
    {
        IsBusy = true;
        Error = null;
        Notice = null;
        try
        {
            var result = await call();
            if (lifetime.IsCancellationRequested) return null;
            attempt = null;
            listSerial++;
            ApplyList(result.Data);
            Notice = describe(result.Data);
            return result.Data;
        }
        catch (Exception exception)
        {
            if (lifetime.IsCancellationRequested) return null;
            if (exception is HarnessHubBusinessException { Code: not BusinessErrorCodes.StorageBusy }) attempt = null;
            Error = DescribeError(exception);
            if (exception is HarnessHubBusinessException { Code: BusinessErrorCodes.BranchConflict or BusinessErrorCodes.InvalidTransition or BusinessErrorCodes.VersionConflict or BusinessErrorCodes.NotFound })
                _ = RefreshAsync();
            return null;
        }
        finally
        {
            if (!lifetime.IsCancellationRequested) IsBusy = false;
        }
    }

    private void BeginRename(ConversationBranchItemViewModel item)
    {
        foreach (var other in Branches.Where(other => other != item && other.IsEditing)) other.EndEdit();
        item.BeginEdit();
    }

    public Task RenameForPreviewAsync(ConversationBranchItemViewModel item, string? title)
    {
        if (lifetime.IsCancellationRequested || !CanChange || item.IsSaving || item.IsSideQuestion || !Branches.Contains(item))
        {
            item.RenameError = BlockedReason ?? Loc.T("Branch.0124");
            return Task.CompletedTask;
        }
        return RenameAsync(item, title);
    }

    private async Task RenameAsync(ConversationBranchItemViewModel item, string? title)
    {
        if (title is not null)
        {
            title = title.Trim();
            if (title.Length == 0 || title.Length > ConversationBranchLimits.TitleMaxLength || title.Any(char.IsControl))
            {
                item.RenameError = Loc.F("Branch.0121", ConversationBranchLimits.TitleMaxLength);
                return;
            }
            if (item.TitleIsCustom && title == item.Title) { item.EndEdit(); return; }
        }

        var version = item.Version;
        var key = KeyFor($"rename:{item.BranchId:N}:{version}:{title}");
        item.IsSaving = true;
        OnPropertyChanged(nameof(CanDeletePreview));
        item.RenameError = null;
        try
        {
            var result = await gateway.AdminAsync(admin => admin.RenameConversationBranchAsync(projectId, item.BranchId,
                new RenameConversationBranchCommand { ExpectedVersion = version, Title = title },
                new CommandOptions { IdempotencyKey = key }));
            if (lifetime.IsCancellationRequested) return;
            attempt = null;
            if (result.Data.Version >= item.Version) item.Apply(result.Data with { IsActive = item.IsActive });
            item.EndEdit();
            Notice = title is null ? Loc.F("Branch.0122", item.Title) : Loc.F("Branch.0123", item.Title);
            RefreshViewProperties();
        }
        catch (Exception exception)
        {
            if (lifetime.IsCancellationRequested) return;
            if (exception is HarnessHubBusinessException { Code: not BusinessErrorCodes.StorageBusy }) attempt = null;
            item.RenameError = exception is HarnessHubBusinessException { Code: BusinessErrorCodes.VersionConflict or BusinessErrorCodes.BranchConflict }
                ? Loc.T("Branch.0124")
                : DescribeError(exception);
            _ = RefreshAsync();
        }
        finally
        {
            item.IsSaving = false;
            OnPropertyChanged(nameof(CanDeletePreview));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>
    /// A friend's failed session (branch-sessions.md §5.1): retry only this branch's native session.
    /// </summary>
    private async Task RetryAsync(BranchMemberStatusViewModel member, bool resume)
    {
        if (!Members.Contains(member) || !member.CanRetry || member.BranchId is not { } branchId || branchId != ViewedBranchId) return;
        var generation = member.Generation;
        var requestId = member.RequestId;
        var isBase = member.IsBase;
        var key = KeyFor($"retry:{member.MembershipId:N}:{branchId:N}:{generation}:{requestId}:{resume}");
        member.IsRetrying = true;
        member.Error = null;
        try
        {
            var result = await gateway.AdminAsync(admin => admin.RequestReceiverSessionAsync(projectId,
                new RequestReceiverSessionCommand
                {
                    MembershipId = member.MembershipId,
                    BranchId = branchId,
                    ExpectedGeneration = generation,
                    ExpectedRequestId = requestId,
                    ResumeBranchSession = resume ? true : null
                },
                new CommandOptions { IdempotencyKey = key }));
            if (lifetime.IsCancellationRequested) return;
            attempt = null;
            // An extra branch's receipt must never replace the member's base workspace.
            if (isBase && member.IsBase && member.BranchId == branchId)
                group.WorkspaceSessions?.Members.FirstOrDefault(item => item.MembershipId == member.MembershipId)?.ApplyWorkspace(result.Data);
            member.ApplyWorkspace(result.Data, DateTimeOffset.UtcNow);
            ComputeProgress();
            _ = RefreshSessionsAsync();
        }
        catch (Exception exception)
        {
            if (lifetime.IsCancellationRequested) return;
            if (exception is HarnessHubBusinessException { Code: not BusinessErrorCodes.StorageBusy }) attempt = null;
            member.Error = DescribeError(exception);
        }
        finally
        {
            member.IsRetrying = false;
        }
    }

    // ---- Helpers --------------------------------------------------------------------------------------

    /// <summary>The same intent retried after a transient failure reuses its idempotency key; a new intent gets a new one.</summary>
    private string KeyFor(string intent)
    {
        if (attempt is not { } previous || previous.Intent != intent) attempt = (intent, $"branch-{Guid.NewGuid():N}");
        return attempt.Value.Key;
    }

    private void ApplyList(ConversationBranchesView view)
    {
        if (view.ProjectId != projectId) return;
        if (activeBranchId is not null && view.BranchRevision < branchRevision) return;
        var removed = Branches.Where(item => view.Branches.All(next => next.BranchId != item.BranchId)).Select(item => item.BranchId).ToArray();
        var editing = Branches.Where(item => item.IsEditing).Select(item => item.BranchId).ToHashSet();
        // 2026-11-06 用户：“列表排序按最近活动时间倒排”: newest activity first, the primary branch included (it keeps its badge).
        var ordered = view.Branches
            .OrderByDescending(item => item.LastActiveAt)
            .ThenByDescending(item => item.Ordinal)
            .ToList();
        for (var index = 0; index < ordered.Count; index++)
        {
            var source = ordered[index] with { IsActive = ordered[index].BranchId == view.ActiveBranchId };
            var existing = Branches.FirstOrDefault(item => item.BranchId == source.BranchId);
            if (existing is null) Branches.Insert(Math.Min(index, Branches.Count), new ConversationBranchItemViewModel(source) { SelectionChanged = RaiseSelection });
            else
            {
                existing.Apply(source);
                var at = Branches.IndexOf(existing);
                if (at != index) Branches.Move(at, Math.Min(index, Branches.Count - 1));
            }
        }
        while (Branches.Count > ordered.Count) Branches.RemoveAt(Branches.Count - 1);
        group.RegisterUnreadBranches(ordered.Select(item => item.BranchId));
        foreach (var item in Branches.Where(item => item.IsEditing && !editing.Contains(item.BranchId))) item.EndEdit();
        listLoaded = true;
        SetActive(view.ActiveBranchId, view.BranchRevision);
        // 2026-11-07 用户：“首次打开会话时，会话分支是最近活跃的一个”: the first list moves the opening view (the primary
        // branch until the list is known) to the branch with the latest activity, unless the user already picked one or
        // this is a window pinned to its own branch. Only once: later refreshes never move what is shown, and dormant/
        // paused background refreshes wait until the conversation returns to the foreground before auto-moving or marking read.
        if (!initialViewApplied && !paused) ApplyInitialView(view.ActiveBranchId);

        // The remembered branch was deleted: forget it so the next start uses the usual rule.
        if (!IsPinned && group.PreferredBranchId is { } remembered && OrdinaryBranches.All(item => item.BranchId != remembered) && listLoaded)
            group.PreferredBranchId = null;
        // A deleted shown branch falls back to the primary branch, if one remains.
        if (!IsPinned && ViewedBranchId is { } shown && Branches.All(item => item.BranchId != shown)) SetViewed(ActiveBranchId);
        foreach (var item in Branches) item.SetViewed(item.BranchId == ViewedBranchId);
        if (PreviewBranch is not { IsSideQuestion: false } preview || !Branches.Contains(preview)) SetPreviewBranch(ViewedBranch);
        ApplySessions();
        RefreshSelectable();
        foreach (var id in removed) NoteDeleted(id);
        RefreshSideQuestions();
        OnPropertyChanged(nameof(IsListLoaded));
        OnPropertyChanged(nameof(ActiveBranch));
    }

    private void ApplyInitialView(Guid? activeId)
    {
        initialViewApplied = true;
        // Only a branch strictly more recent than the primary one moves the view; a tie stays on the primary branch.
        var primary = Branches.FirstOrDefault(item => item.BranchId == activeId);
        // The branch the user chose last time (saved on this computer) wins while it still exists.
        if (!IsPinned && !viewChosen && group.PreferredBranchId is { } preferred && OrdinaryBranches.Any(item => item.BranchId == preferred))
        {
            viewChosen = true;
            if (preferred != ViewedBranchId) SetViewed(preferred);
        }
        else if (!IsPinned && !viewChosen && OrdinaryBranches.FirstOrDefault() is { } latest && latest.BranchId != ViewedBranchId
            && (primary is null || latest.LastActiveAt > primary.LastActiveAt))
        {
            SetViewed(latest.BranchId);
        }
    }

    private void SetActive(Guid active, long revision)
    {
        var previous = activeBranchId;
        var changed = previous != active;
        activeBranchId = active;
        branchRevision = Math.Max(branchRevision, revision);
        foreach (var item in Branches) item.SetActive(item.BranchId == active);
        // The view starts on the pinned branch (branch window) or the primary branch (main window), then stays put.
        if (HasNoBranches && !IsPinned) SetViewed(null);
        else if (viewedBranchId is null) SetViewed(pinnedBranchId ?? active);
        RefreshSelectable();
        if (!changed) { RefreshViewProperties(); return; }
        OnPropertyChanged(nameof(ActiveBranchId));
        OnPropertyChanged(nameof(BranchRevision));
        OnPropertyChanged(nameof(IsSupported));
        OnPropertyChanged(nameof(HasNoBranches));
        OnPropertyChanged(nameof(ActiveBranch));
        RebuildMembers();
        Changed();
        if (previous is not null)
        {
            if (!listLoaded || (HasNoBranches ? Branches.Count > 0 : Branches.All(item => item.BranchId != active))) _ = RefreshAsync();
            ActiveBranchChanged?.Invoke();
        }
    }

    /// <summary>Re-derives every row's session summary and the friends of the shown branch from the last session list.</summary>
    private void ApplySessions()
    {
        var now = DateTimeOffset.UtcNow;
        var list = sessions;
        var eligible = branchRoster.Where(IsEligible).ToLookup(member => member.ScopeBranchId, member => member.MembershipId);
        var shared = eligible[null].ToHashSet();
        foreach (var item in Branches)
        {
            var active = eligible.Contains(item.BranchId) ? shared.Union(eligible[item.BranchId]).ToHashSet() : shared;
            item.ApplySession(list is null ? null : BranchSessionSummary.From(list, item.BranchId, active, group.IsDirect, now));
        }
        RebuildMembers();
        RaiseUnread();
        UpdateClock();
    }

    private static bool IsEligible(MemberView member) => !member.Archived && member.ParticipationConnectorId is not null && member.MembershipId != Guid.Empty;

    private void RebuildMembers()
    {
        UpdateMemberRows(Members, lastMembers, ViewedBranchId, ViewedBranch is { MessageCount: 0 });
        RefreshMemberActivities();
        RebuildPreviewMembers();
        Changed();
        RefreshViewProperties();
    }

    private void RebuildPreviewMembers()
    {
        if (PreviewBranch is { IsViewed: false } branch)
            UpdateMemberRows(previewRows, branchRoster.Where(member => MemberVisibility.InBranch(member, branch.BranchId)),
                branch.BranchId, branch.MessageCount == 0);
        else if (previewRows.Count != 0)
            previewRows.Clear();
        ComputeProgress();
        OnPropertyChanged(nameof(PreviewMembers));
        OnPropertyChanged(nameof(HasMembers));
        OnPropertyChanged(nameof(MembersHeading));
        OnPropertyChanged(nameof(MemberNotice));
        OnPropertyChanged(nameof(CanDeletePreview));
    }

    private void UpdateMemberRows(ObservableCollection<BranchMemberStatusViewModel> rows, IEnumerable<MemberView> members,
        Guid? branchId, bool empty)
    {
        var now = DateTimeOffset.UtcNow;
        var primaryTitle = PrimaryTitle;
        var profiles = new Dictionary<Guid, MemberViewModel>(group.Members.Count);
        foreach (var profile in group.Members)
            if (profile.MembershipId is { } id) profiles.TryAdd(id, profile);

        var eligible = members.Where(IsEligible).ToList();
        var active = eligible.Select(member => member.MembershipId).ToHashSet();
        for (var i = rows.Count - 1; i >= 0; i--)
            if (!active.Contains(rows[i].MembershipId)) rows.RemoveAt(i);
        var byId = rows.ToDictionary(row => row.MembershipId);
        foreach (var member in eligible)
        {
            var id = member.MembershipId;
            var here = FindSession(id, branchId);
            // A route without branch sessions only works in its base branch (BS-9).
            var unsupportedHere = unsupportedMembers.Contains(id) && branchId is not null
                && sessionsByMember?[id].FirstOrDefault(item => item.IsBase)?.BranchId is { } baseBranch && baseBranch != branchId;
            var input = new BranchMemberInput(member, here, sessions is not null, unsupportedHere, primaryTitle, group.IdleCloseMinutes)
            {
                TargetBranchId = branchId,
                Profile = profiles.GetValueOrDefault(id) ?? (rows == previewRows
                    ? ContractMapping.ToMember(BranchReceiverProjection.Member(member, sessions, branchId, now), []) : null)
            };
            if (byId.TryGetValue(id, out var row)) row.Update(input, now);
            else
            {
                row = new BranchMemberStatusViewModel(input, now, RetryAsync);
                byId.Add(id, row);
                rows.Add(row);
            }
        }
        foreach (var member in rows) member.SetEmptyBranch(empty);
    }

    /// <summary>Mirrors the service's switch gate (CB-C1 §5.2) for "设为主分支"; the service still decides.</summary>
    private string? ComputePrimaryBlockedReason()
    {
        if (!group.CanManageConversation) return null;
        var running = lastMembers.Where(member => IsEligible(member) && member.ActiveRunCount > 0).Select(member => member.Name).ToList();
        if (running.Count > 0) return Loc.F("Branch.0125", Join(running));
        var busy = lastMembers.Where(member => IsEligible(member) && IsMemberBusy(member)).Select(member => member.Name).ToList();
        if (busy.Count > 0) return Loc.F("Branch.0126", Join(busy));
        var waiting = lastMembers.Where(member => IsEligible(member) && IsOnline(member) && member.Workspace?.State == "pending").Select(member => member.Name).ToList();
        if (waiting.Count > 0) return Loc.F("Branch.0127", Join(waiting));
        return null;
    }

    /// <summary>
    /// A friend that can run several branches already has a separate session in the target: moving the primary branch
    /// there would bind its base session to a branch that already has one (reported to the Hub owner), so it waits.
    /// </summary>
    private string? PrimaryConflict(ConversationBranchItemViewModel target)
    {
        if (sessions is not { } list) return Loc.T("Work.0019");
        var names = list.Items.Where(item => item.BranchId == target.BranchId && !item.IsBase && item.State == "open"
                && !unsupportedMembers.Contains(item.MembershipId))
            .Select(item => item.AgentName).Distinct().ToList();
        return names.Count == 0 ? null : Loc.F("Branch.0128", Join(names), target.Title);
    }

    public string? PrimaryConflictText(ConversationBranchItemViewModel target) => HasUnsupportedMembers && !target.IsActive ? PrimaryConflict(target) : null;

    private static bool IsOnline(MemberView member) => member.Receiver is { Status: ReceiverStatuses.Live, ExpiresAt: { } expires } && expires > DateTimeOffset.UtcNow;

    private static bool IsMemberBusy(MemberView member) => IsOnline(member) && member.Workspace?.State != "failed" && member.Receiver is { } receiver
        && (receiver.Activity is ReceiverActivities.Responding or ReceiverActivities.WaitingUser
            || receiver.Queue is { } queue && (queue.InFlight > 0 || queue.WaitingUser > 0 || queue.Queued > 0));

    private void ComputeProgress()
    {
        string? text = null;
        var tone = "ok";
        int tracked = 0, ready = 0, offline = 0, caveats = 0;
        var pending = false;
        List<string>? failed = null;
        foreach (var member in PreviewMembers)
        {
            if (!member.IsTracked) continue;
            tracked++;
            switch (member.Phase)
            {
                case BranchMemberPhase.Ready:
                    ready++;
                    if (member.IsCaveat) caveats++;
                    break;
                case BranchMemberPhase.Failed:
                    (failed ??= []).Add(member.Name);
                    break;
                case BranchMemberPhase.Pending:
                    pending = true;
                    if (!member.IsOnline) offline++;
                    break;
            }
        }

        if (failed is not null)
        {
            text = Loc.F("Branch.0129", Join(failed));
            tone = "warn";
        }
        else if (pending)
        {
            text = Loc.F("Branch.0130", ready, tracked) + (offline > 0 ? Loc.F("Branch.0131", offline) : Loc.T("Branch.0132"));
            tone = "pending";
        }
        else if (tracked > 0)
        {
            text = Loc.F("Branch.0133", ready) + (caveats > 0 ? Loc.F("Branch.0134", caveats) : string.Empty);
            tone = caveats > 0 ? "warn" : "ok";
        }

        ProgressText = text;
        ProgressTone = tone;
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(ProgressTone));
        OnPropertyChanged(nameof(HasProgress));
        OnPropertyChanged(nameof(ReadySummary));
    }

    private void UpdateClock()
    {
        if (clock is null) return;
        var needed = !paused && !lifetime.IsCancellationRequested && Branches.Any(item => item.Session is { Deadline: not null });
        if (needed && !clock.IsEnabled) clock.Start();
        else if (!needed && clock.IsEnabled) clock.Stop();
    }

    private void OnClock()
    {
        if (paused || lifetime.IsCancellationRequested) return;
        // Re-read: deadlines move with activity and the service closes sessions on its own sweep.
        _ = RefreshSessionsAsync();
    }

    public string? TitleOf(Guid branchId) => Branches.FirstOrDefault(item => item.BranchId == branchId)?.Title;

    /// <summary>"引用分支：「A」「B」" under a message with @branch references; unknown titles stay generic.</summary>
    public string? DescribeReferences(IReadOnlyList<Guid>? ids)
    {
        if (ids is not { Count: > 0 }) return null;
        return Loc.T("Branch.0135") + string.Join("、", ids.Select(id => TitleOf(id) is { } title ? $"「{title}」" : deletedBranches.Contains(id) || listLoaded ? Loc.T("Branch.0136") : Loc.T("Branch.0137")));
    }

    /// <summary>Same branch as the timeline (or no branch information at all, i.e. an older Hub).</summary>
    public bool IsActive(Guid? branchId) => !HasNoBranches && (branchId is null || ViewedBranchId is null || branchId == ViewedBranchId);

    internal static string Join(IReadOnlyList<string> names) => names.Count switch
    {
        0 => string.Empty,
        1 => names[0],
        2 => $"{names[0]}、{names[1]}",
        _ => Loc.F("Branch.0138", names[0], names[1], names.Count)
    };

    private string NameOf(HarnessHubBusinessException business)
    {
        var raw = business.Details?.GetValueOrDefault("membership_id");
        Guid? id = raw switch
        {
            Guid guid => guid,
            string text when Guid.TryParse(text, out var parsed) => parsed,
            JsonElement { ValueKind: JsonValueKind.String } element when element.TryGetGuid(out var parsed) => parsed,
            _ => null
        };
        return (id is { } membership ? lastMembers.FirstOrDefault(member => member.MembershipId == membership)?.Name : null) ?? Loc.T("Branch.0139");
    }

    private string DescribeError(Exception exception) => exception switch
    {
        HarnessHubBusinessException business => business.Code switch
        {
            BusinessErrorCodes.BranchConflict => Loc.T("Branch.0140"),
            BusinessErrorCodes.ResourceBusy => Loc.F("Branch.0141", NameOf(business)),
            BusinessErrorCodes.ActiveRunExists => Loc.F("Branch.0142", NameOf(business)),
            BusinessErrorCodes.UnsupportedCapability => Loc.F("Branch.0143", NameOf(business)),
            BusinessErrorCodes.InvalidTransition => Loc.T("Branch.0144"),
            BusinessErrorCodes.VersionConflict => Loc.T("Branch.0145"),
            BusinessErrorCodes.ValidationError when business.Details?.GetValueOrDefault("field") is "branches" =>
                Loc.F("Branch.0146", ConversationBranchLimits.BranchesPerConversation),
            BusinessErrorCodes.ValidationError when business.Details?.GetValueOrDefault("field") is "title" =>
                Loc.F("Branch.0147", ConversationBranchLimits.TitleMaxLength),
            BusinessErrorCodes.NotFound => Loc.T("Branch.0148"),
            BusinessErrorCodes.ParticipationConflict when DetailText(business, "reason") is "workspace_selection_required" or "workspace_required" =>
                UiError.From(business).Message,
            BusinessErrorCodes.ParticipationConflict or BusinessErrorCodes.ParticipationStale => Loc.T("Branch.0149"),
            _ => UiError.From(exception).Message
        },
        _ => UiError.From(exception).Message
    };

    private static string? DetailText(HarnessHubBusinessException business, string key) =>
        business.Details?.GetValueOrDefault(key) switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null
        };

    private void Changed()
    {
        OnPropertyChanged(nameof(CanChange));
        OnPropertyChanged(nameof(CanCreate));
        OnPropertyChanged(nameof(HasBlockedReason));
        OnPropertyChanged(nameof(BlockedReason));
        OnPropertyChanged(nameof(PrimaryBlockedReason));
        OnPropertyChanged(nameof(HasPrimaryBlockedReason));
        CommandManager.InvalidateRequerySuggested();
    }

    public void Dispose()
    {
        IsWindowOpen = false;
        PermissionSettings.Dispose();
        lifetime.Cancel();
        clock?.Stop();
        ActiveBranchChanged = null;
        ViewedBranchChanged = null;
        SessionStateChanged = null;
        BranchDeleted = null;
        ShowRequested = null;
        OpenWindowRequested = null;
    }
}

/// <summary>
/// One branch's sessions as the service listed them (branch-sessions.md §5 / §11): how many friends have an open session,
/// whether a window shows it, and the earliest idle-close deadline while it runs in the background.
/// </summary>
/// <remarks>
/// 2026-11-06 用户：“agent 看不出来是否在后台运行……没有状态提示”。"运行中" only meant "session open"; the text now says
/// what the friends are doing from each session's own report (activity / queue / active turn): 思考中 / 等你决定 / 排队中 /
/// 空闲, and the same with 后台 for a branch no window shows. Without a report the session is only "已开启" (never "空闲").
/// </remarks>
public sealed record BranchSessionSummary(int OpenCount, bool Foreground, DateTimeOffset? Deadline, int UnsupportedCount, bool IsDirect, DateTimeOffset At,
    int Working = 0, int Waiting = 0, int Queued = 0, int Reported = 0, string? LastTurnNote = null, int Blocked = 0, int ModelUnavailable = 0,
    int ProcessingUnconfirmed = 0, int Retrying = 0)
{
    public static BranchSessionSummary From(BranchSessionListView list, Guid branchId, IReadOnlySet<Guid> members, bool isDirect, DateTimeOffset now)
    {
        var here = list.Items.Where(item => item.BranchId == branchId && members.Contains(item.MembershipId)).ToList();
        // A route without branch sessions is only "open" where its base session is; elsewhere it does not count.
        var open = here.Where(item => item.State == "open" && item.Workspace.State != "failed").ToList();
        var unsupported = members.Count(membership => list.UnsupportedMembershipIds.Contains(membership)
            && list.Items.FirstOrDefault(item => item.MembershipId == membership && item.IsBase)?.BranchId is { } baseBranch && baseBranch != branchId);
        var foreground = here.Any(item => item.Foreground);
        var deadline = open.Where(item => item.IdleDeadlineAt is not null).Select(item => item.IdleDeadlineAt).Min();
        var reported = open.Where(item => item.Activity is not null).ToList();
        var actionable = reported.Where(item => item.Activity != ReceiverActivities.Blocked).ToList();
        var modelUnavailable = reported.Count(item => item.Activity == ReceiverActivities.Blocked
            && item.Error?.Code == BranchSessionView.ModelUnavailableErrorCode);
        var waiting = actionable.Count(item => item.Activity == ReceiverActivities.WaitingUser || item.Queue is { WaitingUser: > 0 }
            || item.WaitingInteractionIds is { Count: > 0 });
        var retrying = actionable.Count(item => !(item.Activity == ReceiverActivities.WaitingUser || item.Queue is { WaitingUser: > 0 } || item.WaitingInteractionIds is { Count: > 0 })
            && item.Activity == ReceiverActivities.Responding
            && item.Error?.Code == ReceiverErrorCodes.AgentUpstreamUnavailable);
        var activeTurns = actionable.Where(item => !(item.Activity == ReceiverActivities.WaitingUser || item.Queue is { WaitingUser: > 0 } || item.WaitingInteractionIds is { Count: > 0 })
            && !(item.Activity == ReceiverActivities.Responding && item.Error?.Code == ReceiverErrorCodes.AgentUpstreamUnavailable)
            && (item.Activity == ReceiverActivities.Responding || item.ActiveTurn is not null || item.Queue is { InFlight: > 0 })).ToList();
        var working = activeTurns.Count(item => item.Activity == ReceiverActivities.Responding && item.ActiveTurn?.NativeProgressAt is not null);
        var processingUnconfirmed = activeTurns.Count - working;
        var queued = actionable.Count(item => item.Activity == ReceiverActivities.Queued || item.Queue is { Queued: > 0 });
        // An idle session whose last native turn was cancelled / failed / blocked says so instead of a bare 空闲 (2026-11-06).
        var lastTurn = reported.Where(item => item.Activity == ReceiverActivities.Idle)
            .Select(item => BranchMemberStatusViewModel.LastTurnText(item.Runtime?.Turn?.Outcome)).FirstOrDefault(text => text is not null);
        return new BranchSessionSummary(open.Count, foreground, deadline, unsupported, isDirect, now, working, waiting, queued, reported.Count,
            lastTurn?[Loc.T("Branch.0150").Length..], reported.Count - actionable.Count - modelUnavailable, modelUnavailable, processingUnconfirmed, retrying);
    }

    /// <summary>Some friend is in a turn, retrying upstream, or waiting for the user here.</summary>
    public bool IsBusy => Working > 0 || ProcessingUnconfirmed > 0 || Retrying > 0 || Waiting > 0;

    /// <summary>Whole minutes left, rounded up; 0 when the deadline already passed (the next sweep closes it).</summary>
    public int? RemainingMinutes(DateTimeOffset now) => Deadline is { } deadline
        ? Math.Max(0, (int)Math.Ceiling((deadline - now).TotalMinutes))
        : null;

    public string Tone => OpenCount == 0 ? "off" : Foreground ? "run" : "background";

    public string Text => TextAt(DateTimeOffset.UtcNow);

    public string TextAt(DateTimeOffset now, bool includeOpenCount = false)
    {
        if (OpenCount == 0) return Loc.T("Branch.0070");
        string Count(int count) => IsDirect ? string.Empty : Loc.F("Branch.0151", count);
        var activity = Waiting > 0 ? Loc.T("Member.0059") + Count(Waiting)
            : Retrying > 0 ? Loc.T("Member.0077") + Count(Retrying)
            : Working > 0 ? Loc.T("Usage.0033") + Count(Working)
            : ProcessingUnconfirmed > 0 ? Loc.T("Member.TurnProcessingUnconfirmed") + Count(ProcessingUnconfirmed)
            : Queued > 0 ? Loc.T("Branch.0006") + Count(Queued)
            : null;
        if (ModelUnavailable > 0)
        {
            var modelIssue = Loc.F("Branch.0152", Count(ModelUnavailable));
            var otherActivity = activity ?? (Blocked > 0 ? Loc.T("Branch.0008") + Count(Blocked) : null);
            activity = otherActivity is null ? modelIssue : $"{otherActivity} · {modelIssue}";
        }
        var note = LastTurnNote is null ? string.Empty : " · " + LastTurnNote;
        if (Foreground)
        {
            if (activity is not null) return activity;
            if (Blocked > 0) return Loc.T("Branch.0008") + Count(Blocked);
            if (Reported == 0) return Loc.T("Branch.0155") + Count(OpenCount);
            var detail = note.Length > 0 ? note + (includeOpenCount ? Count(OpenCount) : "")
                : IsDirect ? Loc.T("Branch.0153") : Loc.F("Branch.0154", OpenCount);
            return Loc.T("Usage.0030") + detail;
        }
        if (activity is not null) return Loc.F("Branch.BackgroundActivity", activity);
        var idle = Blocked > 0 ? Loc.T("Branch.0156") + Count(Blocked) : Reported > 0 ? Loc.T("Branch.0157") + note : Loc.T("Branch.0158");
        if (includeOpenCount && Blocked == 0) idle += Count(OpenCount);
        return RemainingMinutes(now) switch
        {
            null => idle,
            0 => idle + Loc.T("Branch.0159"),
            var minutes => Loc.F("Branch.0160", idle, minutes)
        };
    }
}

/// <summary>One row of the branch list.</summary>
public sealed class ConversationBranchItemViewModel : ObservableObject
{
    private ConversationBranchView view;
    private bool isEditing;
    private bool isSaving;
    private string editTitle = string.Empty;
    private string? renameError;
    private bool isViewed;
    private bool isPreviewed;
    private BranchSessionSummary? session;
    private string? liveTraceSummary;
    private DateTimeOffset? liveTraceSummaryAt;

    public ConversationBranchItemViewModel(ConversationBranchView view)
    {
        this.view = view;
        ObserveLanguage();
    }

    private bool isSelected;
    private bool isSelectable;

    /// <summary>Raised when the check box changes (the list's count and commands follow).</summary>
    internal Action? SelectionChanged { get; init; }

    /// <summary>Checked for 删除所选; only selectable rows can be checked.</summary>
    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (value && !isSelectable) value = false;
            if (SetProperty(ref isSelected, value)) SelectionChanged?.Invoke();
        }
    }

    /// <summary>Multi-select is on and this row may be deleted (not 主分支, not shown here).</summary>
    public bool IsSelectable => isSelectable;

    internal void SetSelectable(bool value)
    {
        if (SetProperty(ref isSelectable, value, nameof(IsSelectable)) && !value) IsSelected = false;
    }

    public Guid BranchId => view.BranchId;
    internal long HistoryClearedAfterSeq => view.HistoryClearedAfterSeq;
    public Guid? SideQuestionSourceBranchId => view.SideQuestionSourceBranchId;
    public Guid? SideQuestionSourceMessageId => view.SideQuestionSourceMessageId;
    internal static bool IsSide(ConversationBranchView branch) =>
        branch.IsSideQuestion || branch.SideQuestionSourceBranchId.HasValue || branch.SideQuestionSourceMessageId.HasValue;
    public bool IsSideQuestion => IsSide(view);
    public Guid? SideQuestionRecipientAgentId => view.SideQuestionRecipientAgentId;
    internal Guid? DraftRecipientId { get; set; }
    internal bool IsRecipientLocked { get; set; }
    public int Ordinal => view.Ordinal;
    public string Title => !view.TitleIsCustom && view.Ordinal > 0 && IsDefaultPlaceholderTitle(view.Title, view.Ordinal)
        ? Loc.F(IsSideQuestion ? "Chat.SideQuestion.Title" : "Branch.DefaultTitleFormat", view.Ordinal)
        : view.Title;
    public bool TitleIsCustom => view.TitleIsCustom;

    private static bool IsDefaultPlaceholderTitle(string? title, int ordinal)
    {
        if (string.IsNullOrWhiteSpace(title)) return true;
        var trimmed = title.Trim();
        return string.Equals(trimmed, $"会话 {ordinal}", StringComparison.Ordinal)
            || string.Equals(trimmed, $"Chat {ordinal}", StringComparison.Ordinal);
    }

    /// <summary>The primary branch (BS-3).</summary>
    public bool IsActive => view.IsActive;
    public bool IsViewed => isViewed;
    internal void SetViewed(bool value) => SetProperty(ref isViewed, value, nameof(IsViewed));
    public bool IsPreviewed => isPreviewed;
    internal void SetPreviewed(bool value) => SetProperty(ref isPreviewed, value, nameof(IsPreviewed));
    public int MessageCount => view.MessageCount;
    public string? WorkspacePath => view.WorkspacePath;
    public bool? WorkspaceFolderLocked => view.WorkspaceFolderLocked;
    public DateTimeOffset LastActiveAt => view.LastActiveAt;
    public int Version => view.Version;

    /// <summary>This branch's 群消息参与 switch (group-message-notifications.md).</summary>
    public bool NotifyUnmentionedMembers => view.NotifyUnmentionedMembers;

    /// <summary>Session status of this branch; null until the service list was read.</summary>
    public BranchSessionSummary? Session => session;

    private int unreadCount;

    /// <summary>Friends' new messages here since this window last showed the branch (live events only).</summary>
    public int UnreadCount => unreadCount;

    public bool HasUnread => unreadCount > 0;

    public string UnreadText => Loc.F("Branch.0161", unreadCount);

    internal void AddUnread()
    {
        unreadCount++;
        RaiseUnread();
    }

    internal void SetUnreadCount(int count)
    {
        if (unreadCount == count) return;
        unreadCount = count;
        RaiseUnread();
    }

    internal void ClearUnread()
    {
        if (unreadCount == 0) return;
        unreadCount = 0;
        RaiseUnread();
    }

    private void RaiseUnread()
    {
        OnPropertyChanged(nameof(UnreadCount));
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(UnreadText));
        OnPropertyChanged(nameof(AccessibleName));
    }

    public string SessionText => session?.Text ?? Loc.T("Branch.0162");
    public string WindowSessionText => session?.TextAt(DateTimeOffset.UtcNow, includeOpenCount: true) ?? SessionText;
    public string SessionTone => session?.Tone
        ?? (view.SessionSummary is { OpenMembers: > 0 } summary
            ? (summary.RunningMembers > 0 ? "run" : "background")
            : "off");

    /// <summary>One visible row status for waiting, retrying, working, unconfirmed processing, blocked or model trouble; idle rows keep the time.</summary>
    public bool HasRailAttention => session is { } summary
        && (summary.Waiting > 0 || summary.Retrying > 0 || summary.Working > 0
            || summary.ProcessingUnconfirmed > 0 || summary.Blocked > 0 || summary.ModelUnavailable > 0);

    /// <summary>Priority tone follows the same waiting &gt; retrying &gt; working &gt; processing &gt; blocked &gt; model order as SessionText.</summary>
    public string RailStatusTone => session switch
    {
        { Waiting: > 0 } => "waiting",
        { Retrying: > 0 } => "retrying",
        { Working: > 0 } => "working",
        { ProcessingUnconfirmed: > 0 } => "processing",
        { Blocked: > 0 } => "blocked",
        { ModelUnavailable: > 0 } => "model",
        _ => "none"
    };

    /// <summary>"N 位好友的接收端不支持同时开启多个会话" for branches those friends do not work in.</summary>
    public string? UnsupportedText => session is { UnsupportedCount: > 0 } summary
        ? Loc.F("Branch.0163", summary.UnsupportedCount)
        : null;

    /// <summary>Desktop-only single-line summary of the newest visible message or trace activity in this branch.</summary>
    public string? LatestTraceSummary => !string.IsNullOrWhiteSpace(liveTraceSummary)
        ? liveTraceSummary
        : view.LatestTraceSummary;

    internal bool HasServerTraceSummary => !string.IsNullOrWhiteSpace(view.LatestTraceSummary);

    public bool HasLatestTraceSummary => !string.IsNullOrWhiteSpace(LatestTraceSummary);

    internal void SetLiveTraceSummary(string? summary, DateTimeOffset? observedAt = null)
    {
        var normalized = string.IsNullOrWhiteSpace(summary) ? null : summary.Trim();
        var nextAt = normalized is null ? null : observedAt;
        if (string.Equals(liveTraceSummary, normalized, StringComparison.Ordinal) && liveTraceSummaryAt == nextAt) return;
        liveTraceSummary = normalized;
        liveTraceSummaryAt = nextAt;
        RaiseTraceSummary();
    }

    private void RaiseTraceSummary()
    {
        OnPropertyChanged(nameof(LatestTraceSummary));
        OnPropertyChanged(nameof(HasLatestTraceSummary));
    }

    public string TitleKindText => TitleIsCustom ? Loc.T("Branch.0164") : Loc.T("Branch.0165");
    public string MessageCountText => Loc.F("Branch.0166", MessageCount);
    public string LastActiveText => Loc.T("Branch.0167") + TimeText(LastActiveAt);
    /// <summary>Right-hand time in the ⌄ quick list: "14:05", "昨天 09:12", "11月3日".</summary>
    public string LastActiveShortText => TimeText(LastActiveAt);

    /// <summary>
    /// 分支累计估算 Token（2026-11-10 一期，左侧分支行）。服务端字段 <c>estimated_tokens</c>（C3，Codex）合入前一律为 null：
    /// 行内不显示数字，悬停说明“未提供”，绝不显示为 0。
    /// </summary>
    public long? EstimatedTokens => view.EstimatedTokens;

    public string? TokenText => EstimatedTokens is { } tokens ? "≈" + Presentation.MetricText.Abbreviate(tokens) : null;

    public string TokenTip => EstimatedTokens is { } tokens ? Loc.F("Branch.0168", tokens) : Loc.T("Branch.0169");

    /// <summary>Short status for the rail's status icon tooltip.</summary>
    public string RailStatusTip => SessionText + (HasUnread ? " · " + UnreadText : string.Empty);
    public string MetaText => $"{MessageCountText} · {LastActiveText}";
    public string AccessibleName => (IsActive ? Loc.T("Branch.0170") : string.Empty) + $"{Title}，{SessionText}，{TitleKindText}，{MessageCountText}，{LastActiveText}"
        + (UnsupportedText is { } unsupported ? "，" + unsupported : string.Empty)
        + (HasUnread ? "，" + UnreadText : string.Empty);

    /// <summary>Second line in the "@" list.</summary>
    public string ReferenceSubtitle => Loc.F("Branch.0171", MessageCountText, TimeText(LastActiveAt));

    public bool IsEditing { get => isEditing; private set => SetProperty(ref isEditing, value); }
    public bool IsSaving { get => isSaving; set { if (SetProperty(ref isSaving, value)) CommandManager.InvalidateRequerySuggested(); } }
    public string EditTitle { get => editTitle; set { if (SetProperty(ref editTitle, value)) RenameError = null; } }
    public string? RenameError { get => renameError; set => SetProperty(ref renameError, value); }

    internal void BeginEdit()
    {
        EditTitle = Title;
        RenameError = null;
        IsEditing = true;
        CommandManager.InvalidateRequerySuggested();
    }

    internal void EndEdit()
    {
        IsEditing = false;
        RenameError = null;
        CommandManager.InvalidateRequerySuggested();
    }

    internal void Apply(ConversationBranchView next)
    {
        var previousPath = view.WorkspacePath;
        var previousLock = view.WorkspaceFolderLocked;
        var previousSummary = view.LatestTraceSummary;
        var clearedAdvanced = next.HistoryClearedAfterSeq > view.HistoryClearedAfterSeq;
        if (next.Version < view.Version && next.IsActive == view.IsActive && next.MessageCount == view.MessageCount
            && next.EstimatedTokens == view.EstimatedTokens && next.HistoryClearedAfterSeq == view.HistoryClearedAfterSeq
            && string.Equals(next.LatestTraceSummary, view.LatestTraceSummary, StringComparison.Ordinal)) return;
        if (previousLock == true || next.WorkspaceFolderLocked is null)
            next = next with { WorkspaceFolderLocked = previousLock };
        if (next.LatestTraceSummary is null && previousSummary is not null
            && next.MessageCount == view.MessageCount && next.HistoryClearedAfterSeq == view.HistoryClearedAfterSeq)
            next = next with { LatestTraceSummary = previousSummary };
        if (clearedAdvanced
            || !string.Equals(next.LatestTraceSummary, previousSummary, StringComparison.Ordinal)
            || (next.LatestTraceSummary is not null && (liveTraceSummaryAt is null || next.LastActiveAt >= liveTraceSummaryAt)))
        {
            liveTraceSummary = null;
            liveTraceSummaryAt = null;
        }
        view = next.Version < view.Version ? next with
        {
            Title = view.Title, TitleIsCustom = view.TitleIsCustom, Version = view.Version,
            NotifyUnmentionedMembers = view.NotifyUnmentionedMembers, WorkspacePath = previousPath,
            WorkspaceFolderLocked = previousLock
        } : next;
        if (previousPath != view.WorkspacePath) OnPropertyChanged(nameof(WorkspacePath));
        if (previousLock != view.WorkspaceFolderLocked) OnPropertyChanged(nameof(WorkspaceFolderLocked));
        Raise();
    }

    internal void SetActive(bool active)
    {
        if (view.IsActive == active) return;
        view = view with { IsActive = active };
        Raise();
    }

    internal void ApplySession(BranchSessionSummary? next)
    {
        session = next;
        foreach (var name in new[] { nameof(Session), nameof(SessionText), nameof(WindowSessionText), nameof(SessionTone), nameof(HasRailAttention), nameof(RailStatusTone),
            nameof(UnsupportedText), nameof(AccessibleName) })
            OnPropertyChanged(name);
    }

    private void Raise()
    {
        foreach (var name in new[] { nameof(Title), nameof(TitleIsCustom), nameof(IsActive), nameof(MessageCount), nameof(LastActiveAt), nameof(Version),
            nameof(TitleKindText), nameof(MessageCountText), nameof(LastActiveText), nameof(MetaText), nameof(AccessibleName), nameof(ReferenceSubtitle),
            nameof(NotifyUnmentionedMembers), nameof(EstimatedTokens), nameof(TokenText), nameof(TokenTip), nameof(LastActiveShortText),
            nameof(SessionTone), nameof(LatestTraceSummary), nameof(HasLatestTraceSummary) })
            OnPropertyChanged(name);
        CommandManager.InvalidateRequerySuggested();
    }

    internal static string TimeText(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        var days = (DateTime.Today - local.Date).Days;
        return days switch
        {
            <= 0 => local.ToString("HH:mm", CultureInfo.InvariantCulture),
            1 => Loc.T("Branch.0172") + local.ToString("HH:mm", CultureInfo.InvariantCulture),
            _ when local.Year == DateTime.Today.Year => local.ToString(Loc.T("Shell.0051"), CultureInfo.InvariantCulture),
            _ => local.ToString("yyyy-M-d", CultureInfo.InvariantCulture)
        };
    }
}
