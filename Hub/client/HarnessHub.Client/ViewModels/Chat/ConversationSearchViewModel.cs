using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>One window's read-only search. Never writes to the live group's history or read cursor.</summary>
public sealed class ConversationSearchViewModel : ObservableObject, IDisposable
{
    private readonly ServiceGateway gateway;
    private readonly AttachmentFiles? attachments;
    private readonly IReadOnlyCollection<GroupViewModel>? conversations;
    private readonly Func<GroupViewModel, Guid?, Guid, Task>? navigateGlobal;
    private Dictionary<Guid, GroupViewModel> otherGroups = [];
    private Guid? preferredBranch;
    private bool localSearch;
    private GroupViewModel? group;
    private CancellationTokenSource? searchCancellation;
    private CancellationTokenSource? contextCancellation;
    private long searchSerial;
    private long contextSerial;
    private bool isOpen;
    private bool isSearching;
    private bool isContextLoading;
    private bool hasSearched;
    private string query = string.Empty;
    private string? error;
    private string? contextError;
    private string? nextCursor;
    private string? olderCursor;
    private string? newerCursor;
    private Guid? hitTarget;
    private Guid? contextTarget;
    private Guid? contextBranchId;
    private readonly HashSet<Guid> deletedBranches = [];
    private bool contextOpenThread;
    private bool isThread;
    private HistoryMessageViewModel? root;
    private IReadOnlyList<HistoryMessageViewModel> contextItems = [];
    private long contextRevision;
    private readonly HashSet<ConversationSearchViewModel> historyWindows = [];
    private bool isJumping;
    private long jumpSerial;
    private CancellationTokenSource? jumpCancellation;
    private bool disposed;
    private CancellationTokenSource? backgroundCancellation;
    private long backgroundSerial;
    private bool isBackgroundSearching;
    private bool hasSearchedBackground;
    private bool backgroundTruncated;
    private string? backgroundError;
    private bool showsBackground;
    private bool sectionChosen;

    public ConversationSearchViewModel(ServiceGateway gateway, AttachmentFiles? attachments = null,
        IReadOnlyCollection<GroupViewModel>? conversations = null, Func<GroupViewModel, Guid?, Guid, Task>? navigateGlobal = null)
    {
        this.gateway = gateway;
        this.attachments = attachments;
        this.conversations = conversations;
        this.navigateGlobal = navigateGlobal;
        OpenCommand = new RelayCommand(Open, () => CanOpen);
        CloseCommand = new RelayCommand(Close);
        SearchCommand = new RelayCommand(() => _ = SearchAsync(), () => IsOpen && !IsSearching);
        MoreCommand = new RelayCommand(() => _ = SearchAsync(append: true), () => HasMore && !IsSearching);
        OpenHitThreadCommand = new RelayCommand(value => { if (value is MessageSearchHitViewModel hit) _ = OpenHitThreadAsync(hit); },
            value => value is MessageSearchHitViewModel { HasThread: true } hit && CurrentHit(hit) && !IsJumping);
        // branch-sessions §11: viewing is local everywhere, so a hit in another branch browses there, then jumps. A branch window
        // is pinned to its branch: a hit elsewhere opens that branch in its own window instead.
        JumpHitCommand = new RelayCommand(value => { if (value is MessageSearchHitViewModel hit) _ = JumpHitAsync(hit); },
            value => value is MessageSearchHitViewModel hit && (navigateGlobal is not null || !hit.IsOtherBranch || hit.BrowsesLocally && group?.Branches is { IsSupported: true })
                && CurrentHit(hit) && !IsJumping);
        // conversation-branches §4: a hit in another branch never jumps the timeline; view it read-only or switch explicitly.
        ViewHitContextCommand = new RelayCommand(value => { if (value is MessageSearchHitViewModel hit) _ = ViewHitContextAsync(hit); },
            value => value is MessageSearchHitViewModel hit && CurrentHit(hit) && !IsJumping);
        SwitchHitBranchCommand = new RelayCommand(value => { if (value is MessageSearchHitViewModel { BranchId: { } branch } && group?.Branches is { } branches) _ = branches.RequestSwitchToAsync(branch); },
            value => value is MessageSearchHitViewModel { OffersSwitch: true } hit && CurrentHit(hit) && group?.Branches is { IsSupported: true });
        OlderCommand = new RelayCommand(() => _ = LoadContextPageAsync(olderCursor), () => olderCursor is not null && !IsContextLoading);
        NewerCommand = new RelayCommand(() => _ = LoadContextPageAsync(newerCursor), () => newerCursor is not null && !IsContextLoading);
        BackToHitCommand = new RelayCommand(() => _ = BackToHitAsync(), () => hitTarget is not null && !IsContextLoading);
        OpenThreadCommand = new RelayCommand(value => { if (value is HistoryMessageViewModel message) _ = OpenThreadAsync(message); },
            value => value is HistoryMessageViewModel { CanOpenThread: true } && !IsThread && !IsContextLoading && !IsJumping);
        JumpCommand = new RelayCommand(value => { if (value is HistoryMessageViewModel message) _ = JumpAsync(message); },
            value => value is HistoryMessageViewModel message && IsOpen && !disposed && (navigateGlobal is not null || group?.Branches?.IsActive(message.BranchId) != false) &&
                (ContextItems.Contains(message) || ReferenceEquals(Root, message)) && !IsContextLoading && !IsJumping);
        CloseContextCommand = new RelayCommand(CloseContext);
        RevealBackgroundHitCommand = new RelayCommand(value => { if (value is BackgroundTaskSearchHitViewModel hit) _ = RevealBackgroundHitAsync(hit); },
            value => value is BackgroundTaskSearchHitViewModel hit && CurrentBackgroundHit(hit) && !IsJumping
                && (!hit.IsOtherBranch || group?.Branches is { IsSupported: true }));
    }

    /// <summary>后台任务 hits (receiver-background-tasks §6): every branch of the conversation, newest started first.</summary>
    public ObservableCollection<BackgroundTaskSearchHitViewModel> BackgroundResults { get; } = [];

    /// <summary>The segmented switch: messages or 后台任务 results.</summary>
    public bool ShowsBackground
    {
        get => showsBackground;
        set => SetSection(value, chosen: true);
    }

    public bool ShowsMessages
    {
        get => !showsBackground;
        set => SetSection(!value, chosen: true);
    }

    private void SetSection(bool background, bool chosen)
    {
        if (chosen) sectionChosen = true;
        if (!SetProperty(ref showsBackground, background, nameof(ShowsBackground))) return;
        OnPropertyChanged(nameof(ShowsMessages));
        OnPropertyChanged(nameof(ScopeHint));
    }

    public string ScopeHint => Loc.T(ShowsBackground || localSearch || conversations is null ? "Chat.0133" : "Chat.GlobalSearch.Scope");
    public string MessagesTabText => hasSearched ? Loc.F("Chat.0134", Results.Count, (HasMore ? "+" : string.Empty)) : Loc.T("Ui.0011");
    public string BackgroundTabText => hasSearchedBackground ? Loc.F("Chat.0135", BackgroundResults.Count, (backgroundTruncated ? "+" : string.Empty)) : Loc.T("Background.0032");
    public bool IsBackgroundSearching { get => isBackgroundSearching; private set { if (SetProperty(ref isBackgroundSearching, value)) BackgroundChanged(); } }
    public string? BackgroundError { get => backgroundError; private set => SetProperty(ref backgroundError, value); }
    public string BackgroundStatus => IsBackgroundSearching ? Loc.T("Chat.0136") : !hasSearchedBackground ? Loc.T("Chat.0137")
        : BackgroundResults.Count == 0 ? Loc.T("Chat.0138")
        : Loc.F("Chat.0139", BackgroundResults.Count) + (backgroundTruncated ? Loc.T("Chat.0140") : string.Empty);
    public ICommand RevealBackgroundHitCommand { get; }

    public ObservableCollection<MessageSearchHitViewModel> Results { get; } = [];
    public GroupViewModel? Conversation => group;
    public bool CanOpen => !disposed && group?.ProjectId is not null;
    public string Title => group is null ? Loc.T("Chat.0141") : Loc.F("Chat.0142", group.Name);
    public string Query
    {
        get => query;
        set
        {
            if (!SetProperty(ref query, value ?? string.Empty)) return;
            CancelSearch();
            Results.Clear();
            nextCursor = null;
            hasSearched = false;
            Error = null;
            ResetBackground();
            CloseContext();
            Changed();
        }
    }
    public bool IsOpen { get => isOpen; private set => SetProperty(ref isOpen, value); }
    public bool IsSearching { get => isSearching; private set { SetProperty(ref isSearching, value); Changed(); } }
    public bool IsContextLoading { get => isContextLoading; private set { SetProperty(ref isContextLoading, value); Changed(); } }
    public bool IsJumping { get => isJumping; private set { SetProperty(ref isJumping, value); Changed(); } }
    public bool NavigationSucceeded { get; private set; }
    public string? Error { get => error; private set => SetProperty(ref error, value); }
    public string? ContextError { get => contextError; private set => SetProperty(ref contextError, value); }
    public bool HasMore => nextCursor is not null;
    public bool HasOlder => olderCursor is not null;
    public bool HasNewer => newerCursor is not null;
    public bool HasContext => hitTarget is not null;
    public bool IsThread { get => isThread; private set => SetProperty(ref isThread, value); }
    public string ContextTitle => (IsThread ? Loc.T("Chat.0143") : Loc.T("Chat.0144")) + (ContextBranchText is { } branch ? $" · {branch}" : string.Empty);

    /// <summary>"分支「X」（只读）" when the history shown belongs to a branch other than the active one.</summary>
    public string? ContextBranchText => (Root?.BranchId ?? ContextItems.FirstOrDefault()?.BranchId) is { } branch && group?.Branches is { } branches && !branches.IsActive(branch)
        ? Loc.F("Chat.0145", branches.TitleOf(branch) ?? Loc.T("Conn.0002")) : null;
    public string HistoryTitle => $"{group?.Name} · {(IsThread ? Loc.T("Chat.0146") : Loc.T("Chat.0147"))}";
    public string ResultStatus => IsJumping ? Loc.T("Chat.0148") : IsSearching ? Loc.T("Chat.0149") : !hasSearched ? Loc.T("Chat.0150") :
        Results.Count == 0 ? Loc.T("Chat.0151") : Loc.F("Chat.0152", Results.Count);
    public HistoryMessageViewModel? Root { get => root; private set => SetProperty(ref root, value); }
    public IReadOnlyList<HistoryMessageViewModel> ContextItems { get => contextItems; private set => SetProperty(ref contextItems, value); }
    /// <summary>Only the separate history view observes this, to locate the hit after layout.</summary>
    public long ContextRevision { get => contextRevision; private set => SetProperty(ref contextRevision, value); }
    public Guid? VisibleTargetId => contextTarget;
    public string? ResourceFolder => group?.ResourceFolder;
    public ICommand OpenCommand { get; }
    public ICommand CloseCommand { get; }
    public ICommand SearchCommand { get; }
    public ICommand MoreCommand { get; }
    public ICommand OpenHitThreadCommand { get; }
    public ICommand JumpHitCommand { get; }
    public ICommand ViewHitContextCommand { get; }
    public ICommand SwitchHitBranchCommand { get; }
    public ICommand OlderCommand { get; }
    public ICommand NewerCommand { get; }
    public ICommand BackToHitCommand { get; }
    public ICommand OpenThreadCommand { get; }
    public ICommand JumpCommand { get; }
    public ICommand CloseContextCommand { get; }

    /// <summary>The owning window navigates to this message, resolving its actual thread as needed.</summary>
    public event Func<Guid, CancellationToken, Task>? JumpRequested;
    public event Action<ConversationSearchViewModel>? HistoryRequested;
    public event Action? HistoryClosed;

    public void SetConversation(GroupViewModel? value)
    {
        if (ReferenceEquals(group, value)) return;
        CloseHistoryWindows();
        Close();
        UnobserveBranches();
        observedBranches = null;
        deletedBranches.Clear();
        group = value;
        OnPropertyChanged(nameof(Conversation));
        OnPropertyChanged(nameof(CanOpen));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(ResourceFolder));
        CommandManager.InvalidateRequerySuggested();
    }

    public void Open()
    {
        if (CanOpen)
        {
            if (!IsOpen) NavigationSucceeded = false;
            IsOpen = true;
            ObserveBranches();
        }
    }

    public void Close()
    {
        var wasOpen = IsOpen;
        IsOpen = false;
        CloseHistoryWindows();
        CancelSearch();
        CloseContext();
        Results.Clear();
        otherGroups.Clear();
        localSearch = false;
        nextCursor = null;
        hasSearched = false;
        ResetBackground();
        sectionChosen = false;
        SetSection(false, chosen: false);
        query = string.Empty;
        OnPropertyChanged(nameof(Query));
        Error = null;
        Changed();
        if (wasOpen) HistoryClosed?.Invoke();
    }

    private Branches.ConversationBranchesViewModel? observedBranches;

    /// <summary>After a switch, "当前分支 / 其他分支" of every shown hit is recomputed (the hits themselves stay).</summary>
    private void OnViewedBranchChanged()
    {
        CancelJump();
        for (var index = 0; index < Results.Count; index++)
            if (Results[index].ProjectId == group?.ProjectId) Results[index] = ProjectHit(Results[index].Source, group);
        for (var index = 0; index < BackgroundResults.Count; index++)
            BackgroundResults[index] = new(BackgroundResults[index].Source, BackgroundResults[index].ProjectId, group?.Branches, BrowsesLocally(group));
        OnPropertyChanged(nameof(ContextBranchText));
        OnPropertyChanged(nameof(ContextTitle));
        CommandManager.InvalidateRequerySuggested();
    }

    private void ObserveBranches()
    {
        var next = group?.Branches;
        if (ReferenceEquals(observedBranches, next)) return;
        UnobserveBranches();
        observedBranches = next;
        if (next is not null)
        {
            next.ViewedBranchChanged += OnViewedBranchChanged;
            next.BranchDeleted += OnBranchDeleted;
        }
    }

    private void UnobserveBranches()
    {
        if (observedBranches is null) return;
        observedBranches.ViewedBranchChanged -= OnViewedBranchChanged;
        observedBranches.BranchDeleted -= OnBranchDeleted;
    }

    private void OnBranchDeleted(Guid branchId)
    {
        deletedBranches.Add(branchId);
        var affected = IsSearching || Results.Any(hit => hit.BranchId == branchId);
        CancelSearch();
        CancelJump();
        foreach (var hit in Results.Where(hit => hit.BranchId == branchId).ToArray()) Results.Remove(hit);
        var backgroundAffected = IsBackgroundSearching || BackgroundResults.Any(hit => hit.BranchId == branchId);
        if (IsBackgroundSearching) CancelBackground();
        foreach (var hit in BackgroundResults.Where(hit => hit.BranchId == branchId).ToArray()) BackgroundResults.Remove(hit);
        if (backgroundAffected) BackgroundError = Loc.T("Chat.0153");
        BackgroundChanged();
        nextCursor = null;
        if (affected) Error = Loc.T("Chat.0154");
        if (contextBranchId == branchId || Root?.BranchId == branchId || ContextItems.Any(item => item.BranchId == branchId)) Close();
        Changed();
    }

    /// <summary>Read-only history around a hit (any branch): the existing history window, nothing switches.</summary>
    public Task ViewHitContextAsync(MessageSearchHitViewModel hit) => CurrentHit(hit) && !IsJumping
        ? OpenHistoryWindowAsync(hit.MessageId, hit.IsReply, hit.BranchId, hit.TargetGroup) : Task.CompletedTask;

    private MessageSearchHitViewModel ProjectHit(MessageSearchHitView hit, GroupViewModel owner) =>
        new(hit, owner.Branches, navigateGlobal is not null || BrowsesLocally(owner),
            otherGroups.GetValueOrDefault(hit.ProjectId));

    public async Task SearchAsync(bool append = false)
    {
        if (!IsOpen || group?.ProjectId is not { } projectId || disposed || append && (IsSearching || nextCursor is null)) return;
        if (ValidationError(Query) is { } validation)
        {
            Error = validation;
            return;
        }
        var owner = group;
        var keyword = Query;
        var cursor = append ? nextCursor : null;
        CancelSearch();
        var request = searchSerial;
        var cancellation = searchCancellation = new CancellationTokenSource();
        if (!append)
        {
            Results.Clear();
            nextCursor = null;
            hasSearched = false;
            CloseContext();
            preferredBranch = owner.PinnedBranchId ?? owner.Branches?.ViewedBranchId;
            otherGroups = conversations?.Where(item => item is { IsListed: true, IsTaskConversation: false, ProjectId: { } id } && id != projectId)
                .ToDictionary(item => item.ProjectId!.Value) ?? [];
            localSearch = conversations is null;
            OnPropertyChanged(nameof(ScopeHint));
            _ = SearchBackgroundAsync(owner, projectId, keyword);
        }
        Error = null;
        IsSearching = true;
        try
        {
            var ids = otherGroups.Keys.ToArray();
            var branchId = preferredBranch;
            var global = !localSearch;
            PageResult<MessageSearchHitView> page;
            try
            {
                page = await gateway.QueryAsync((queries, token) => global
                    ? queries.SearchGlobalMessagesAsync(projectId, branchId, ids, keyword, cursor, token)
                    : queries.SearchMessagesAsync(projectId, keyword, cursor, token), cancellation.Token);
            }
            catch (Exception ex) when (global && !append && ex is NotSupportedException or HarnessHubBusinessException
                { Code: BusinessErrorCodes.UnsupportedCapability or BusinessErrorCodes.UnsupportedContractVersion })
            {
                if (!SearchCurrent(owner, request)) return;
                localSearch = true;
                otherGroups.Clear();
                OnPropertyChanged(nameof(ScopeHint));
                page = await gateway.QueryAsync((queries, token) => queries.SearchMessagesAsync(projectId, keyword, null, token), cancellation.Token);
            }
            if (!SearchCurrent(owner, request)) return;
            ObserveBranches();
            if (page.Items.Any(hit => hit.ProjectId == projectId && hit.BranchId is not null) && owner.Branches is { IsListLoaded: false } branches)
            {
                // Branch names for hits outside the current branch; a failed read only leaves them generic.
                await branches.EnsureListAsync();
                if (!SearchCurrent(owner, request)) return;
            }
            var known = Results.Select(hit => (hit.ProjectId, hit.MessageId)).ToHashSet();
            foreach (var hit in page.Items)
            {
                if (hit.ProjectId != projectId && !otherGroups.ContainsKey(hit.ProjectId)) continue;
                if (hit.BranchId is { } branch && deletedBranches.Contains(branch)) continue;
                if (known.Add((hit.ProjectId, hit.MessageId))) Results.Add(ProjectHit(hit, owner));
            }
            nextCursor = page.NextCursor;
            hasSearched = true;
            PreferNonEmptySection();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (SearchCurrent(owner, request)) Error = DescribeError(exception); }
        finally { if (SearchCurrent(owner, request)) IsSearching = false; }
    }

    public Task OpenHitThreadAsync(MessageSearchHitViewModel hit)
    {
        if (!CurrentHit(hit) || !hit.HasThread || IsJumping) return Task.CompletedTask;
        return OpenHistoryWindowAsync(hit.MessageId, true, hit.BranchId, hit.TargetGroup);
    }

    public Task JumpHitAsync(MessageSearchHitViewModel hit)
    {
        if (!CurrentHit(hit) || IsJumping) return Task.CompletedTask;
        if (hit.IsOtherBranch && navigateGlobal is not null)
        {
            var target = hit.TargetGroup ?? group!;
            Close();
            return navigateGlobal(target, hit.BranchId, hit.MessageId);
        }
        if (!hit.IsOtherBranch) return JumpMessageAsync(hit.MessageId, fromHit: true);
        return hit.BrowsesLocally && hit.BranchId is { } branch ? BrowseThenJumpAsync(hit.MessageId, branch) : Task.CompletedTask;
    }

    /// <summary>
    /// Group conversations browse locally (conversation-branches, browsing separated from activation): view the hit's branch
    /// first — nothing moves the harnesses — then navigate; the connection waits for the branch's timeline to be rebuilt.
    /// </summary>
    private async Task BrowseThenJumpAsync(Guid messageId, Guid branchId)
    {
        if (group is not { } owner) return;
        Error = null;
        if (!await BrowseToBranchAsync(owner, branchId, message => Error = message)) return;
        await JumpMessageAsync(messageId, fromHit: true);
    }

    /// <summary>
    /// Shows <paramref name="branchId"/> in this conversation: a local browse in groups, the explicit (confirmed in the branch
    /// window) switch in direct chats. True once that branch is the viewed one.
    /// </summary>
    private async Task<bool> BrowseToBranchAsync(GroupViewModel owner, Guid branchId, Action<string> fail)
    {
        if (owner.Branches is not { } branches) return false;
        if (branches.ViewedBranchId == branchId) return true;
        var request = ++jumpSerial;
        IsJumping = true;
        bool Current() => !disposed && IsOpen && ReferenceEquals(group, owner);
        try
        {
            if (!BrowsesLocally(owner))
            {
                await branches.RequestSwitchToAsync(branchId);
                return Current() && branches.ViewedBranchId == branchId;
            }
            await branches.EnsureListAsync();
            if (!Current() || request != jumpSerial) return false;
            if (branches.Branches.FirstOrDefault(item => item.BranchId == branchId) is not { } target || deletedBranches.Contains(branchId))
            {
                fail(Loc.T("Chat.0155"));
                return false;
            }
            if (!branches.RequestSwitchCommand.CanExecute(target))
            {
                fail(Loc.T("Chat.0156"));
                return false;
            }
            // Browsing raises ViewedBranchChanged synchronously: hits are re-projected and stale navigation is cancelled.
            branches.RequestSwitchCommand.Execute(target);
            return Current() && branches.ViewedBranchId == branchId;
        }
        finally
        {
            if (request == jumpSerial) IsJumping = false;
        }
    }

    /// <summary>Viewing another branch is local (branch-sessions §11); only a branch window, pinned to one branch, cannot.</summary>
    private static bool BrowsesLocally(GroupViewModel? owner) => owner?.Branches is { IsPinned: false };

    /// <summary>"查看" on a 后台任务 hit: show its branch if needed, then open the header flyout on that task.</summary>
    public async Task RevealBackgroundHitAsync(BackgroundTaskSearchHitViewModel hit)
    {
        if (!CurrentBackgroundHit(hit) || IsJumping || group is not { } owner) return;
        BackgroundError = null;
        if (hit.IsOtherBranch && !await BrowseToBranchAsync(owner, hit.BranchId, message => BackgroundError = message)) return;
        if (disposed || !ReferenceEquals(group, owner)) return;
        owner.Background.Reveal(hit.Key);
        NavigationSucceeded = true;
    }

    private bool CurrentBackgroundHit(BackgroundTaskSearchHitViewModel hit) =>
        IsOpen && !disposed && group?.ProjectId == hit.ProjectId && BackgroundResults.Contains(hit);

    private async Task SearchBackgroundAsync(GroupViewModel owner, Guid projectId, string keyword)
    {
        CancelBackground();
        BackgroundResults.Clear();
        hasSearchedBackground = false;
        backgroundTruncated = false;
        BackgroundError = null;
        var request = backgroundSerial;
        var cancellation = backgroundCancellation = new CancellationTokenSource();
        IsBackgroundSearching = true;
        bool Current() => !disposed && IsOpen && ReferenceEquals(group, owner) && request == backgroundSerial;
        try
        {
            // The query is never logged; errors below never echo it.
            var token = cancellation.Token;
            var result = await gateway.AdminAsync(admin => admin.SearchBackgroundTasksAsync(projectId, keyword, token));
            if (!Current()) return;
            if (result.Items.Count > 0 && owner.Branches is { IsListLoaded: false } branches)
            {
                // Branch names for every hit (current branch included); a failed read only leaves them generic.
                await branches.EnsureListAsync();
                if (!Current()) return;
            }
            var known = new HashSet<BackgroundTaskKey>();
            foreach (var hit in result.Items.Where(hit => !deletedBranches.Contains(hit.BranchId)))
            {
                var item = new BackgroundTaskSearchHitViewModel(hit, projectId, owner.Branches, BrowsesLocally(owner));
                if (known.Add(item.Key)) BackgroundResults.Add(item);
            }
            backgroundTruncated = result.Truncated;
            hasSearchedBackground = true;
            PreferNonEmptySection();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (Current())
            {
                hasSearchedBackground = true;
                BackgroundError = exception is NotImplementedException or NotSupportedException ? Loc.T("Chat.0157") : DescribeError(exception);
            }
        }
        finally { if (Current()) IsBackgroundSearching = false; BackgroundChanged(); }
    }

    /// <summary>Until the user picks a section, an empty message result with background hits shows the background hits.</summary>
    private void PreferNonEmptySection()
    {
        if (sectionChosen || !hasSearched || !hasSearchedBackground) return;
        if (Results.Count == 0 && BackgroundResults.Count > 0) SetSection(true, chosen: false);
    }

    private void CancelBackground()
    {
        backgroundSerial++;
        backgroundCancellation?.Cancel();
        backgroundCancellation?.Dispose();
        backgroundCancellation = null;
        IsBackgroundSearching = false;
    }

    private void ResetBackground()
    {
        CancelBackground();
        BackgroundResults.Clear();
        hasSearchedBackground = false;
        backgroundTruncated = false;
        BackgroundError = null;
        BackgroundChanged();
    }

    private void BackgroundChanged()
    {
        OnPropertyChanged(nameof(BackgroundStatus));
        OnPropertyChanged(nameof(BackgroundTabText));
        CommandManager.InvalidateRequerySuggested();
    }

    private bool CurrentHit(MessageSearchHitViewModel hit) => IsOpen && !disposed && Results.Contains(hit) &&
        (group?.ProjectId == hit.ProjectId || hit.TargetGroup is { IsListed: true } target && conversations?.Contains(target) == true);

    public Task BackToHitAsync() => hitTarget is { } target ? LoadContextAsync(target, contextOpenThread, null, clear: true) : Task.CompletedTask;

    public Task OpenThreadAsync(HistoryMessageViewModel message)
    {
        if (!message.CanOpenThread || IsThread || IsContextLoading || IsJumping || !ContextItems.Contains(message)) return Task.CompletedTask;
        return OpenHistoryWindowAsync(message.MessageId, true, message.BranchId);
    }

    private async Task OpenHistoryWindowAsync(Guid target, bool openThread, Guid? branchId, GroupViewModel? destination = null)
    {
        if (disposed || group is not { } sourceGroup) return;
        var child = new ConversationSearchViewModel(gateway, attachments, navigateGlobal: navigateGlobal);
        child.SetConversation(destination ?? sourceGroup);
        child.Open();
        child.hitTarget = target;
        child.contextBranchId = branchId;
        child.IsThread = openThread;
        child.JumpRequested += async (messageId, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (disposed || !ReferenceEquals(group, sourceGroup)) throw new OperationCanceledException(token);
            if (navigateGlobal is not null && (destination is not null || sourceGroup.Branches?.IsActive(branchId) == false))
            {
                Close();
                await navigateGlobal(destination ?? sourceGroup, branchId, messageId);
                return;
            }
            if (JumpRequested is not { } navigate) throw new InvalidOperationException("No navigation host");
            await navigate(messageId, token);
            token.ThrowIfCancellationRequested();
            if (disposed || !ReferenceEquals(group, sourceGroup)) throw new OperationCanceledException(token);
        };
        child.HistoryClosed += () => historyWindows.Remove(child);
        historyWindows.Add(child);
        HistoryRequested?.Invoke(child);
        await child.LoadContextAsync(target, openThread, null, clear: true);
    }

    public void CloseHistoryWindows()
    {
        foreach (var window in historyWindows.ToArray()) window.Dispose();
        historyWindows.Clear();
    }

    public Task JumpAsync(HistoryMessageViewModel message)
    {
        if (!IsOpen || IsJumping || IsContextLoading || group is null || navigateGlobal is null && group.Branches?.IsActive(message.BranchId) == false ||
            !(ContextItems.Contains(message) || ReferenceEquals(Root, message))) return Task.CompletedTask;
        return JumpMessageAsync(message.MessageId, fromHit: false);
    }

    private async Task JumpMessageAsync(Guid messageId, bool fromHit)
    {
        if (!IsOpen || IsJumping || disposed || group is null) return;
        CancelJump();
        var owner = group;
        var request = ++jumpSerial;
        var cancellation = jumpCancellation = new CancellationTokenSource();
        if (fromHit) Error = null;
        else ContextError = null;
        IsJumping = true;
        bool Current() => !disposed && IsOpen && ReferenceEquals(group, owner) && request == jumpSerial;
        try
        {
            if (JumpRequested is not { } navigate) throw new InvalidOperationException("No navigation host");
            await navigate(messageId, cancellation.Token);
            if (Current()) NavigationSucceeded = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (Current())
            {
                if (fromHit) Error = DescribeError(exception);
                else ContextError = DescribeError(exception);
            }
        }
        finally { if (Current()) IsJumping = false; }
    }

    private Task LoadContextPageAsync(string? cursor) => cursor is not null && contextTarget is { } target
        ? LoadContextAsync(target, contextOpenThread, cursor, clear: false) : Task.CompletedTask;

    private async Task LoadContextAsync(Guid target, bool openThread, string? cursor, bool clear)
    {
        if (!IsOpen || group?.ProjectId is not { } projectId || disposed) return;
        CancelJump();
        CancelContext();
        var owner = group;
        var request = contextSerial;
        var cancellation = contextCancellation = new CancellationTokenSource();
        contextTarget = target;
        contextOpenThread = openThread;
        if (clear) { Root = null; ContextItems = []; olderCursor = newerCursor = null; }
        ContextError = null;
        IsContextLoading = true;
        Changed();
        try
        {
            var page = await gateway.QueryAsync((queries, token) => queries.GetMessageContextAsync(projectId, target, openThread, cursor, token), cancellation.Token);
            if (!ContextCurrent(owner, request)) return;
            if (page.ProjectId != projectId || page.TargetMessageId != target) throw new InvalidOperationException("Invalid history identity");
            if (page.Root?.BranchId is { } rootBranch && deletedBranches.Contains(rootBranch)
                || page.Items.Any(message => message.BranchId is { } branch && deletedBranches.Contains(branch)))
            {
                Close();
                return;
            }
            contextBranchId = page.Root?.BranchId ?? page.Items.FirstOrDefault()?.BranchId ?? contextBranchId;
            IsThread = page.IsThread;
            Root = page.Root is { } rootMessage ? new(rootMessage, target, attachments) : null;
            ContextItems = page.Items.Select(message => new HistoryMessageViewModel(message, target, attachments)).ToArray();
            olderCursor = page.OlderCursor;
            newerCursor = page.NewerCursor;
            ContextRevision++;
            OnPropertyChanged(nameof(ContextTitle));
            OnPropertyChanged(nameof(ContextBranchText));
            OnPropertyChanged(nameof(HistoryTitle));
            OnPropertyChanged(nameof(VisibleTargetId));
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (ContextCurrent(owner, request)) ContextError = DescribeError(exception); }
        finally { if (ContextCurrent(owner, request)) IsContextLoading = false; }
    }

    private bool SearchCurrent(GroupViewModel owner, long request) => !disposed && IsOpen && ReferenceEquals(group, owner) && request == searchSerial;
    private bool ContextCurrent(GroupViewModel owner, long request) => !disposed && IsOpen && ReferenceEquals(group, owner) && request == contextSerial;
    private void CancelSearch() { searchSerial++; searchCancellation?.Cancel(); searchCancellation?.Dispose(); searchCancellation = null; IsSearching = false; }
    private void CancelContext() { contextSerial++; contextCancellation?.Cancel(); contextCancellation?.Dispose(); contextCancellation = null; IsContextLoading = false; }
    public void CloseContext()
    {
        CancelContext();
        CancelJump();
        hitTarget = contextTarget = null;
        contextBranchId = null;
        Root = null;
        ContextItems = [];
        olderCursor = newerCursor = null;
        ContextError = null;
        IsThread = false;
        Changed();
    }
    private void Changed()
    {
        OnPropertyChanged(nameof(ResultStatus));
        OnPropertyChanged(nameof(MessagesTabText));
        OnPropertyChanged(nameof(HasMore));
        OnPropertyChanged(nameof(HasOlder));
        OnPropertyChanged(nameof(HasNewer));
        OnPropertyChanged(nameof(HasContext));
        CommandManager.InvalidateRequerySuggested();
    }
    private void CancelJump()
    {
        jumpSerial++;
        jumpCancellation?.Cancel();
        jumpCancellation?.Dispose();
        jumpCancellation = null;
        IsJumping = false;
    }
    private static string? ValidationError(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Loc.T("Chat.0158");
        if (value.Length > 200) return Loc.T("Chat.0159");
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] == '\0') return Loc.T("Chat.0160");
            if (char.IsHighSurrogate(value[index])) { if (++index >= value.Length || !char.IsLowSurrogate(value[index])) return Loc.T("Chat.0160"); }
            else if (char.IsLowSurrogate(value[index])) return Loc.T("Chat.0160");
        }
        return null;
    }
    private static string DescribeError(Exception exception) => exception is HarnessHubBusinessException business ? business.Code switch
    {
        BusinessErrorCodes.NotFound or BusinessErrorCodes.Forbidden => Loc.T("Chat.0161"),
        BusinessErrorCodes.InvalidCursor => Loc.T("Chat.0162"),
        BusinessErrorCodes.ValidationError => Loc.T("Chat.0163"),
        _ => Loc.T("Chat.0164")
    } : Loc.T("Chat.0164");
    public void Dispose()
    {
        if (disposed) return;
        CloseHistoryWindows();
        Close();
        UnobserveBranches();
        observedBranches = null;
        disposed = true;
        OnPropertyChanged(nameof(CanOpen));
    }
}

/// <summary>Plain excerpt segments. No HTML/Markdown parsing is permitted here.</summary>
public sealed class MessageSearchHitViewModel
{
    public MessageSearchHitViewModel(MessageSearchHitView hit, Branches.ConversationBranchesViewModel? branches = null,
        bool browsesLocally = false, GroupViewModel? targetGroup = null)
    {
        Source = hit;
        BranchId = hit.BranchId;
        TargetGroup = targetGroup;
        IsOtherBranch = targetGroup is not null || branches is not null && !branches.IsActive(hit.BranchId);
        BrowsesLocally = browsesLocally;
        BranchName = hit.BranchId is { } branch ? hit.BranchTitle ?? (targetGroup is null ? branches : targetGroup.Branches)?.TitleOf(branch) ?? Loc.T("Conn.0002") : null;
        MessageId = hit.MessageId;
        ThreadId = hit.ThreadId;
        ProjectId = hit.ProjectId;
        IsReply = hit.ParentMessageId is not null;
        HasThread = IsReply || hit.HasThread || hit.ThreadReplyCount > 0;
        ThreadReplyCount = hit.ThreadReplyCount;
        AuthorName = hit.AuthorName ?? (hit.AuthorAgentId is null ? Loc.T("Shell.0003") : Loc.T("Ui.0046"));
        TimeText = hit.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        var start = Math.Clamp(hit.MatchStart, 0, hit.Excerpt.Length);
        var length = Math.Clamp(hit.MatchLength, 0, hit.Excerpt.Length - start);
        Before = hit.Excerpt[..start];
        Match = hit.Excerpt.Substring(start, length);
        After = hit.Excerpt[(start + length)..];
    }
    public MessageSearchHitView Source { get; }
    internal GroupViewModel? TargetGroup { get; }
    public Guid MessageId { get; }
    public Guid? BranchId { get; }

    /// <summary>
    /// The hit lives in a branch the timeline does not show. Groups that browse locally can still "跳转到会话" (browse there first);
    /// otherwise only "查看上下文" or an explicit switch.
    /// </summary>
    public bool IsOtherBranch { get; }
    /// <summary>Browsing another branch only changes this view (group, harnesses stay): jumping across branches is allowed.</summary>
    public bool BrowsesLocally { get; }
    public bool CanJumpHere => !IsOtherBranch || BrowsesLocally;
    public bool OffersSwitch => IsOtherBranch && !BrowsesLocally;
    public string? BranchName { get; }
    public string? BranchText => TargetGroup is { } other ? BranchName is null ? other.Name : $"{other.Name} · {BranchName}"
        : IsOtherBranch ? Loc.F("Chat.0167", BranchName, (BrowsesLocally ? Loc.T("Chat.0165") : Loc.T("Chat.0166"))) : null;
    public string JumpTip => IsOtherBranch ? Loc.F("Chat.0168", BranchName) : Loc.T("Chat.0169");
    public Guid ThreadId { get; }
    public Guid ProjectId { get; }
    public bool IsReply { get; }
    public bool HasThread { get; }
    public int ThreadReplyCount { get; }
    public string ReplyCountText => ThreadReplyCount > 0 ? ThreadReplyCount.ToString(System.Globalization.CultureInfo.CurrentCulture) : string.Empty;
    public string TopicTip => ThreadReplyCount > 0 ? Loc.F("Chat.0170", ThreadReplyCount) : Loc.T("Chat.0171");
    public string ReplyCountTip => ThreadReplyCount > 0 ? Loc.F("Chat.0172", ThreadReplyCount) : Loc.T("Chat.0173");
    public string AuthorName { get; }
    public string TimeText { get; }
    public string LocationText => IsReply ? Loc.T("Chat.0174") : Loc.T("Chat.0175");
    public string Before { get; }
    public string Match { get; }
    public string After { get; }
    public string AccessibleName => $"{AuthorName}，{TimeText}，{LocationText}，" + (BranchText is { } branch ? branch + "，" : string.Empty) + $"{Before}{Match}{After}";
}

/// <summary>Public display fields only: deliberately has no thought, interaction or command projection.</summary>
public sealed class HistoryMessageViewModel
{
    public HistoryMessageViewModel(MessageView message, Guid target, AttachmentFiles? files)
    {
        MessageId = message.MessageId;
        BranchId = message.BranchId;
        Body = message.Body;
        IsMine = message.AuthorAgentId is null;
        AuthorName = message.AuthorName ?? (message.AuthorAgentId is null ? Loc.T("Shell.0003") : Loc.T("Ui.0046"));
        TimeText = message.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        IsTarget = MessageId == target;
        CanOpenThread = message.ParentMessageId is null;
        Attachments = message.Attachments.Select(attachment => new MessageAttachmentViewModel(attachment.Kind, attachment.Name,
            attachment.MediaType, attachment.ByteSize, attachment.Width, attachment.Height, files?.Resolve(attachment.StorageRef), files)).ToArray();
    }
    public Guid MessageId { get; }
    public Guid? BranchId { get; }
    public string Body { get; }
    public bool IsMine { get; }
    public string AuthorName { get; }
    public string TimeText { get; }
    public bool IsTarget { get; }
    public bool CanOpenThread { get; }
    public IReadOnlyList<MessageAttachmentViewModel> Attachments { get; }
    public string AccessibleName => $"{(IsTarget ? Loc.T("Chat.0176") : string.Empty)}{AuthorName}，{TimeText}，{Body}";
}

/// <summary>One 后台任务 search hit: plain excerpt segments (never parsed as markup), kind / owner / status / branch.</summary>
public sealed class BackgroundTaskSearchHitViewModel
{
    public BackgroundTaskSearchHitViewModel(BackgroundTaskSearchHitView hit, Guid projectId, Branches.ConversationBranchesViewModel? branches = null, bool browsesLocally = false)
    {
        Source = hit;
        ProjectId = projectId;
        Key = new BackgroundTaskKey(hit.MembershipId, hit.BranchId, hit.SessionKey, hit.TaskId);
        BranchId = hit.BranchId;
        IsOtherBranch = branches is not null && !branches.IsActive(hit.BranchId);
        BrowsesLocally = browsesLocally;
        BranchName = branches?.TitleOf(hit.BranchId) ?? Loc.T("Conn.0002");
        var kind = BackgroundTaskText.KindKey(hit.Kind);
        KindKey = kind;
        KindIcon = BackgroundTaskText.KindIcon(kind);
        KindLabel = BackgroundTaskText.KindLabel(kind);
        Title = BackgroundTaskText.Title(kind, hit.Title, null);
        OwnerLine = BackgroundTaskText.OwnerLine(kind, hit.AgentName);
        StatusKey = BackgroundTaskText.StatusKey(hit.Status, hit.Live);
        StatusText = BackgroundTaskText.StatusLabel(StatusKey);
        StatusIcon = BackgroundTaskText.StatusIcon(StatusKey);
        IsLastKnown = !hit.Live;
        FieldLabel = BackgroundTaskText.FieldLabel(hit.Field);
        TimeText = hit.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        var start = Math.Clamp(hit.MatchStart, 0, hit.Excerpt.Length);
        var length = Math.Clamp(hit.MatchLength, 0, hit.Excerpt.Length - start);
        Before = hit.Excerpt[..start];
        Match = hit.Excerpt.Substring(start, length);
        After = hit.Excerpt[(start + length)..];
    }

    public BackgroundTaskSearchHitView Source { get; }
    public Guid ProjectId { get; }
    public BackgroundTaskKey Key { get; }
    public Guid BranchId { get; }
    public bool IsOtherBranch { get; }
    public bool BrowsesLocally { get; }
    public string BranchName { get; }
    /// <summary>Always shown: the branch the task ran in ("· 当前会话" when it is the viewed one).</summary>
    public string BranchText => Loc.F("Chat.0177", BranchName) + (!IsOtherBranch ? Loc.T("Background.0001") : BrowsesLocally ? Loc.T("Chat.0165") : Loc.T("Chat.0166"));
    public string KindKey { get; }
    public string KindIcon { get; }
    public string KindLabel { get; }
    public string Title { get; }
    public string OwnerLine { get; }
    public string StatusKey { get; }
    public string StatusText { get; }
    public string StatusIcon { get; }
    public bool IsLastKnown { get; }
    public string FieldLabel { get; }
    public string TimeText { get; }
    public string Before { get; }
    public string Match { get; }
    public string After { get; }
    public string RevealTip => !IsOtherBranch ? Loc.T("Chat.0178") : BrowsesLocally
        ? Loc.F("Chat.0179", BranchName) : Loc.F("Chat.0180", BranchName);
    public string AccessibleName => $"{Title}，{OwnerLine}，{StatusText}{(IsLastKnown && StatusKey != BackgroundTaskText.Unconfirmed ? Loc.T("Chat.0181") : string.Empty)}，{BranchText}，{TimeText}，{FieldLabel}：{Before}{Match}{After}";
}
