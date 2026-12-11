using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>One bar segment inside the compact plan progress indicator.</summary>
public sealed record PlanSegmentItem(bool IsDone, bool IsActive);

/// <summary>
/// Phase 1 message-anchored friend activity bubble.
/// Each friend who has been active in the current branch owns one instance anchored beneath the
/// triggering root message (or at their real chronological position when unattributed).
/// Combines:
/// 1. Latest message + left/right history browsing without forced jumps on new arrivals.
/// 2. Priority pending approval/interaction cards (multi-card switcher, never swallowed by history browsing).
/// 3. Evidence-only plan/step/tool/subagent/elapsed progress, expandable details, list link, stop/resume, and failure recovery.
/// </summary>
public sealed class FriendActivityBubbleViewModel : ChatItemViewModel
{
    private readonly GroupViewModel group;
    private readonly List<MessageItemViewModel> messages = [];
    private readonly List<MessageItemViewModel> currentRoundMessages = [];
    private readonly ObservableCollection<InteractionCardViewModel> pendingInteractions = [];
    private readonly ObservableCollection<BackgroundTaskItemViewModel> backgroundTasks = [];
    private readonly ObservableCollection<PlanSegmentItem> planSegments = [];
    private readonly ObservableCollection<WorkPlanEntryViewModel> detailPlanEntries = [];
    private readonly ObservableCollection<WorkItemViewModel> detailRecentOperations = [];

    private readonly LocalCommand previousMessageCommand;
    private readonly LocalCommand nextMessageCommand;
    private readonly LocalCommand jumpToLatestCommand;
    private readonly LocalCommand previousPendingCommand;
    private readonly LocalCommand nextPendingCommand;
    private readonly LocalCommand togglePendingDetailsCommand;
    private readonly LocalCommand toggleDetailsCommand;
    private readonly LocalCommand toggleTurnCommand;

    private ActivityRowViewModel? activityRow;
    private WorkPlanViewModel? plan;
    private MessageItemViewModel? currentMessage;
    private int selectedIndex = -1;
    private bool isViewingCurrentRound = true;
    private int newMessagesWhileBrowsing;
    private int activePendingIndex = -1;
    private bool isPendingDetailsExpanded;
    private bool isDetailsExpanded;
    private Guid? anchorRootMessageId;
    private Guid? triggerMessageId;
    private Guid? unloadedAnchorMessageId;
    private string? actionId;
    private MessageItemViewModel? replacedStandaloneMessage;
    private int realToolCount;
    private int realSubagentCount;
    private int realBackgroundCommandCount;
    private string processSummaryText = string.Empty;

    public FriendActivityBubbleViewModel(GroupViewModel group, MemberViewModel member, string memberKey)
    {
        this.group = group;
        Member = member;
        MemberKey = memberKey;

        previousMessageCommand = new LocalCommand(GoPreviousMessage, () => CanGoPrevious);
        nextMessageCommand = new LocalCommand(GoNextMessage, () => CanGoNext);
        jumpToLatestCommand = new LocalCommand(JumpToLatest, () => !IsViewingLatest);
        previousPendingCommand = new LocalCommand(GoPreviousPending, () => CanGoPrevPending);
        nextPendingCommand = new LocalCommand(GoNextPending, () => CanGoNextPending);
        togglePendingDetailsCommand = new LocalCommand(() => IsPendingDetailsExpanded = !IsPendingDetailsExpanded);
        toggleDetailsCommand = new LocalCommand(() => IsDetailsExpanded = !IsDetailsExpanded);
        toggleTurnCommand = new LocalCommand(
            () =>
            {
                if (activityRow is { } row) _ = group.Activity.ToggleTurnAsync(row);
            },
            () => activityRow is { HasTurn: true, TurnEnabled: true });

        PropertyChangedEventManager.AddHandler(member, OnMemberChanged, string.Empty);
        ObserveLanguage<FriendActivityBubbleViewModel>(static self =>
        {
            self.RebuildProcessSummary();
            self.RaiseAllDisplayProperties();
        });
    }

    public GroupViewModel Group => group;
    public MemberViewModel Member { get; }
    public string MemberKey { get; }
    public Guid? AgentId => Member.AgentId;
    public string AuthorName => Member.Name;

    public Guid? AnchorRootMessageId
    {
        get => anchorRootMessageId;
        internal set => SetProperty(ref anchorRootMessageId, value);
    }

    public Guid? TriggerMessageId
    {
        get => triggerMessageId;
        internal set => SetProperty(ref triggerMessageId, value);
    }

    /// <summary>Authoritative root message ID returned by backend when that message is not yet loaded in the current timeline.</summary>
    public Guid? UnloadedAnchorMessageId
    {
        get => unloadedAnchorMessageId;
        internal set => SetProperty(ref unloadedAnchorMessageId, value);
    }

    public string? ActionId
    {
        get => actionId;
        internal set => SetProperty(ref actionId, value);
    }

    public bool IsAnchoredToRoot => AnchorRootMessageId is not null;
    public MessageItemViewModel? LatestMessage => currentRoundMessages.Count > 0 ? currentRoundMessages[^1] : null;
    public IReadOnlyList<MessageItemViewModel> CurrentRoundMessages => currentRoundMessages;
    public bool HasCurrentRoundMessages => currentRoundMessages.Count > 0;

    /// <summary>
    /// When unattributed, the bubble occupies the chronological position of this standalone top-level message
    /// instead of duplicating it.
    /// </summary>
    internal MessageItemViewModel? ReplacedStandaloneMessage
    {
        get => replacedStandaloneMessage;
        set => replacedStandaloneMessage = value;
    }

    public IReadOnlyList<MessageItemViewModel> Messages => messages;
    public MessageItemViewModel? CurrentMessage => currentMessage;
    public bool HasCurrentMessage => currentMessage is not null;
    public int SelectedIndex => selectedIndex;
    public int TotalMessageCount => messages.Count;
    public bool HasMultipleMessages => messages.Count > 1;
    public bool ShowsHistoryNavigation => messages.Count > 1 || (currentRoundMessages.Count == 0 && messages.Count > 0);
    public bool IsViewingLatest => isViewingCurrentRound;
    public bool IsBrowsingHistory => !isViewingCurrentRound && selectedIndex >= 0 && selectedIndex < messages.Count;
    public bool CanGoPrevious => isViewingCurrentRound
        ? (currentRoundMessages.Count == 0 ? messages.Count > 0 : selectedIndex > 0)
        : selectedIndex > 0;
    public bool CanGoNext => !isViewingCurrentRound
        && (selectedIndex < messages.Count - 1 || currentRoundMessages.Count == 0);
    public string HistoryPositionText => selectedIndex >= 0 && TotalMessageCount > 0
        ? Loc.F("Chat.Activity.HistoryPosition", selectedIndex + 1, TotalMessageCount)
        : TotalMessageCount > 0
            ? Loc.F("Chat.Activity.HistorySavedCount", TotalMessageCount)
            : string.Empty;
    public string? ViewingHistoryLabel => IsBrowsingHistory
        ? Loc.F("Chat.Activity.ViewingHistory", selectedIndex + 1, TotalMessageCount)
        : null;
    public int NewMessagesWhileBrowsing => newMessagesWhileBrowsing;
    public bool HasNewMessagesWhileBrowsing => IsBrowsingHistory && newMessagesWhileBrowsing > 0;
    public string? NewMessagesBannerText => HasNewMessagesWhileBrowsing
        ? Loc.F("Chat.Activity.NewMessagesJump", newMessagesWhileBrowsing)
        : IsBrowsingHistory
            ? Loc.T("Chat.Activity.BackToLatest")
            : null;
    public bool ShowsBackToLatest => IsBrowsingHistory;

    public ICommand PreviousMessageCommand => previousMessageCommand;
    public ICommand NextMessageCommand => nextMessageCommand;
    public ICommand JumpToLatestCommand => jumpToLatestCommand;

    // Priority pending interactions (never hidden while browsing history).
    public ObservableCollection<InteractionCardViewModel> PendingInteractions => pendingInteractions;
    public int PendingCount => pendingInteractions.Count;
    public bool HasPendingInteractions => pendingInteractions.Count > 0;
    public bool HasMultiplePending => pendingInteractions.Count > 1;
    public int ActivePendingIndex => activePendingIndex;
    public InteractionCardViewModel? ActivePendingInteraction =>
        activePendingIndex >= 0 && activePendingIndex < pendingInteractions.Count
            ? pendingInteractions[activePendingIndex]
            : null;
    public string? PendingCounterText => HasMultiplePending
        ? Loc.F("Chat.Activity.PendingCounter", activePendingIndex + 1, pendingInteractions.Count)
        : null;
    public bool CanGoPrevPending => activePendingIndex > 0;
    public bool CanGoNextPending => activePendingIndex >= 0 && activePendingIndex < pendingInteractions.Count - 1;
    public ICommand PreviousPendingCommand => previousPendingCommand;
    public ICommand NextPendingCommand => nextPendingCommand;
    public ICommand TogglePendingDetailsCommand => togglePendingDetailsCommand;

    public bool IsPendingDetailsExpanded
    {
        get => isPendingDetailsExpanded;
        set
        {
            if (SetProperty(ref isPendingDetailsExpanded, value))
            {
                OnPropertyChanged(nameof(ShowsPendingExpandedArea));
                OnPropertyChanged(nameof(PendingDetailsToggleLabel));
            }
        }
    }

    public string PendingDetailsToggleLabel => IsPendingDetailsExpanded
        ? Loc.T("Chat.Activity.PendingHideDetails")
        : Loc.T("Chat.Activity.PendingDetails");

    /// <summary>Compact single-line summary for the horizontal pending row.</summary>
    public string? PendingSummaryLine
    {
        get
        {
            if (ActivePendingInteraction is not { } card) return null;
            if (card.IsToolApproval)
            {
                if (card.HasActionCommandText)
                    return MessageItemViewModel.OneLine(card.ActionCommandText!);
                if (!string.IsNullOrWhiteSpace(card.ActionSummary))
                    return MessageItemViewModel.OneLine(card.ActionSummary!);
                if (!string.IsNullOrWhiteSpace(card.ActionScope))
                    return MessageItemViewModel.OneLine(card.ActionScope!);
            }
            if (card.HasBody && !string.IsNullOrWhiteSpace(card.PlainBody))
                return MessageItemViewModel.OneLine(card.PlainBody);
            return card.StatusText;
        }
    }

    public bool PendingSummaryIsCode => ActivePendingInteraction is { HasActionCommandText: true };

    public string PendingKindIcon => ActivePendingInteraction switch
    {
        { IsToolApproval: true } => "Shield",
        { IsConfirm: true } => "Check",
        _ => "Question"
    };

    /// <summary>True when the pending card can be answered directly from the compact horizontal action buttons.</summary>
    public bool ShowsCompactPendingActions => ActivePendingInteraction is { IsPending: true } card
        && (card.IsToolApproval || card.IsConfirm);

    /// <summary>True when the pending card has extra command/scope/body/grant details worth toggling via "详情".</summary>
    public bool PendingHasExpandableDetails
    {
        get
        {
            if (ActivePendingInteraction is not { } card) return false;
            if (PendingRequiresFormArea) return false;
            return card.HasOperationOption
                || card.ShowsApprovalOptions
                || card.IsMarkdownBody
                || (card.HasActionCommandText && (!string.IsNullOrWhiteSpace(card.ActionScope) || card.HasBody || card.ActionCommandText!.Length > 64))
                || (card.HasBody && (card.PlainBody?.Length ?? 0) > 72);
        }
    }

    /// <summary>True when the pending card requires form controls, danger notice, or error visibility.</summary>
    public bool PendingRequiresFormArea => ActivePendingInteraction is { } card
        && (card.IsSingleChoice || card.IsMultiChoice || card.IsMultiStep || card.ShowsTextInput
            || card.IsDangerous || !string.IsNullOrWhiteSpace(card.Error));

    public bool ShowsPendingExpandedArea => HasPendingInteractions && (PendingRequiresFormArea || IsPendingDetailsExpanded);

    /// <summary>False when this bubble only hosts a pending approval row with no message, active status, or process footer.</summary>
    public bool HasBubbleSurface => HasCurrentMessage || HasProcessSummary || HasWorkspaceWarning
        || IsWorking || HasTurn || ShowsHistoryNavigation || !HasPendingInteractions;

    // Header & status (strictly real data).
    public string? ConnectorOrModelText =>
        !string.IsNullOrWhiteSpace(currentMessage?.AuthorConnectorName) ? currentMessage!.AuthorConnectorName
        : Member.ChatRuntime is { } runtime && (runtime.Snapshot.Model.DisplayName ?? runtime.Snapshot.Model.Id) is { Length: > 0 }
            ? runtime.ModelName
            : null;
    public string? DisplayTimeText => currentMessage?.TimeText;
    public string Status => activityRow?.Status ?? "idle";
    public bool IsWorking => activityRow?.IsWorking == true;
    public bool IsWaiting => Status is "waiting" or "retrying" || HasPendingInteractions;
    public bool IsPaused => Status is "paused";
    public bool IsBlocked => Status is "blocked" or "unavailable" || HasWorkspaceWarning;
    public bool HasLiveStatus => IsWorking || IsWaiting || IsPaused || IsBlocked;
    public string? LiveStatusText =>
        HasWorkspaceWarning ? WorkspaceFailure!.ShortStatusText
        : HasPendingInteractions ? Loc.T("Member.0059")
        : IsWorking || IsPaused || IsBlocked ? activityRow?.StateText
        : null;

    // Turn control (real Stop / Resume only).
    public bool HasTurn => activityRow?.HasTurn == true;
    public string? TurnAction => activityRow?.TurnAction;
    public bool TurnEnabled => activityRow?.TurnEnabled == true;
    public string TurnTip => activityRow?.TurnTip ?? string.Empty;
    public ICommand ToggleTurnCommand => toggleTurnCommand;

    // Workspace failure recovery.
    public WorkspaceFailureRow? WorkspaceFailure => activityRow?.WorkspaceFailure;
    public bool HasWorkspaceWarning => activityRow?.HasWorkspaceWarning == true;
    public bool HasWorkspaceSelectionRequired => activityRow?.HasWorkspaceSelectionRequired == true;

    // Evidence-backed process / plan / activity / background summary.
    public ActivityRowViewModel? ActivityRow => activityRow;
    public WorkPlanViewModel? Plan => plan;
    public ObservableCollection<BackgroundTaskItemViewModel> BackgroundTasks => backgroundTasks;
    public ObservableCollection<PlanSegmentItem> PlanSegments => planSegments;
    public ObservableCollection<WorkPlanEntryViewModel> DetailPlanEntries => detailPlanEntries;
    public ObservableCollection<WorkItemViewModel> DetailRecentOperations => detailRecentOperations;

    public int RealToolCount => realToolCount;
    public int RealSubagentCount => realSubagentCount;
    public int RealBackgroundCommandCount => realBackgroundCommandCount;
    public bool HasTools => realToolCount > 0;
    public bool HasSubagents => realSubagentCount > 0;
    public bool HasBackgroundCommands => realBackgroundCommandCount > 0;
    public bool HasPlanProgress => plan is { HasPlan: true, Total: > 0 };
    public string? PlanFractionText => HasPlanProgress ? plan!.ProgressText : null;
    public string? StepBadge => activityRow?.StepBadge ?? (HasPlanProgress ? plan!.StepText : null);
    public string? CurrentActivityText => activityRow?.InlineText;
    public bool CurrentActivityIsCode => activityRow?.InlineIsCode == true;
    public string? ElapsedText => activityRow is { IsWorking: true, HasElapsed: true } ? activityRow.ElapsedText : null;
    public bool HasElapsed => !string.IsNullOrEmpty(ElapsedText);
    public string ProcessSummaryText => processSummaryText;
    public bool HasProcessSummary =>
        HasTools || HasSubagents || HasBackgroundCommands || HasPlanProgress
        || !string.IsNullOrEmpty(CurrentActivityText) || HasElapsed;
    public bool HasDetailsContent =>
        detailPlanEntries.Count > 0 || detailRecentOperations.Count > 0 || backgroundTasks.Count > 0;
    public string? CurrentTaskTitle => plan?.CurrentTask?.Title;
    public bool HasCurrentTaskTitle => !string.IsNullOrWhiteSpace(CurrentTaskTitle);

    public bool IsDetailsExpanded
    {
        get => isDetailsExpanded;
        set
        {
            if (SetProperty(ref isDetailsExpanded, value))
            {
                OnPropertyChanged(nameof(DetailsToggleLabel));
            }
        }
    }

    public string DetailsToggleLabel => IsDetailsExpanded
        ? Loc.T("Chat.Activity.CollapseDetails")
        : Loc.T("Chat.Activity.ExpandDetails");

    public ICommand ToggleDetailsCommand => toggleDetailsCommand;

    public override bool CanReply => currentMessage?.CanReply == true;

    public override string AccessibleText
    {
        get
        {
            var parts = new List<string> { AuthorName };
            if (!string.IsNullOrEmpty(LiveStatusText)) parts.Add(LiveStatusText);
            if (HasPendingInteractions) parts.Add(Loc.F("Chat.List.PendingCount", PendingCount));
            if (HasMultipleMessages) parts.Add(HistoryPositionText);
            if (currentMessage is { HasBody: true }) parts.Add(currentMessage.BodyLine);
            if (!string.IsNullOrEmpty(ProcessSummaryText)) parts.Add(ProcessSummaryText);
            return string.Join("，", parts);
        }
    }

    public ChatNavigationTarget BuildListNavigationTarget() => new(
        BranchId: group.Branches?.ViewedBranchId,
        MessageId: currentMessage?.MessageId,
        InteractionId: ActivePendingInteraction?.InteractionId,
        SessionTaskId: plan?.CurrentTask?.TaskId,
        AgentId: Member.AgentId);

    public bool ContainsMessage(Guid messageId) =>
        messages.Any(message => message.MessageId == messageId);

    public bool SelectMessageById(Guid messageId)
    {
        var idx = messages.FindIndex(message => message.MessageId == messageId);
        if (idx < 0) return false;
        var currentLatestIdx = currentRoundMessages.Count > 0 ? FindMessageIndex(messages, currentRoundMessages[^1]) : -1;
        isViewingCurrentRound = currentLatestIdx >= 0 && idx == currentLatestIdx;
        SetSelectedIndex(idx, userNavigated: true);
        return true;
    }

    internal void UpdateState(
        IReadOnlyList<MessageItemViewModel> nextAllHistoryMessages,
        IReadOnlyList<MessageItemViewModel> nextCurrentRoundMessages,
        IReadOnlyList<InteractionCardViewModel> nextPending,
        ActivityRowViewModel? nextActivityRow,
        WorkPlanViewModel? nextPlan,
        IReadOnlyList<BackgroundTaskItemViewModel> nextBackgroundTasks)
    {
        UpdateMessages(nextAllHistoryMessages, nextCurrentRoundMessages);
        UpdatePendingInteractions(nextPending);
        AttachActivityRow(nextActivityRow);
        UpdatePlanAndBackground(nextPlan, nextBackgroundTasks);
        RaiseAllDisplayProperties();
    }

    internal void Detach()
    {
        PropertyChangedEventManager.RemoveHandler(Member, OnMemberChanged, string.Empty);
        AttachActivityRow(null);
    }

    private void OnMemberChanged(object? sender, PropertyChangedEventArgs args)
    {
        OnPropertyChanged(nameof(AuthorName));
        OnPropertyChanged(nameof(ConnectorOrModelText));
        OnPropertyChanged(nameof(AccessibleText));
    }

    private void AttachActivityRow(ActivityRowViewModel? next)
    {
        if (ReferenceEquals(activityRow, next)) return;
        if (activityRow is not null)
            PropertyChangedEventManager.RemoveHandler(activityRow, OnActivityRowChanged, string.Empty);
        activityRow = next;
        if (activityRow is not null)
            PropertyChangedEventManager.AddHandler(activityRow, OnActivityRowChanged, string.Empty);
        toggleTurnCommand.RaiseCanExecuteChanged();
    }

    private void OnActivityRowChanged(object? sender, PropertyChangedEventArgs args)
    {
        RebuildProcessSummary();
        RaiseAllDisplayProperties();
    }

    private void UpdateMessages(
        IReadOnlyList<MessageItemViewModel> nextHistory,
        IReadOnlyList<MessageItemViewModel> nextCurrentRound)
    {
        var wasViewingCurrentRound = isViewingCurrentRound;
        var pinned = currentMessage;
        var previousLatest = messages.Count > 0 ? messages[^1] : null;
        var previousCount = messages.Count;

        messages.Clear();
        messages.AddRange(nextHistory);
        currentRoundMessages.Clear();
        currentRoundMessages.AddRange(nextCurrentRound);

        var currentLatestIdx = currentRoundMessages.Count > 0
            ? FindMessageIndex(messages, currentRoundMessages[^1])
            : -1;

        if (messages.Count == 0)
        {
            isViewingCurrentRound = true;
            selectedIndex = -1;
            currentMessage = null;
            newMessagesWhileBrowsing = 0;
            RaiseNavigationCommands();
            return;
        }

        if (wasViewingCurrentRound || pinned is null)
        {
            isViewingCurrentRound = true;
            selectedIndex = currentLatestIdx;
            currentMessage = currentLatestIdx >= 0 ? messages[currentLatestIdx] : null;
            newMessagesWhileBrowsing = 0;
            RaiseNavigationCommands();
            return;
        }

        // Reader is manually browsing an older message: keep them pinned to that exact message!
        var pinnedIndex = FindMessageIndex(messages, pinned);
        if (pinnedIndex >= 0)
        {
            isViewingCurrentRound = false;
            selectedIndex = pinnedIndex;
            currentMessage = messages[pinnedIndex];
            if (previousLatest is not null)
            {
                var prevLatestIdx = FindMessageIndex(messages, previousLatest);
                var arrivals = prevLatestIdx >= 0
                    ? Math.Max(0, (messages.Count - 1) - prevLatestIdx)
                    : Math.Max(0, messages.Count - previousCount);
                if (arrivals > 0) newMessagesWhileBrowsing += arrivals;
            }
            else if (messages.Count > previousCount)
            {
                newMessagesWhileBrowsing += messages.Count - previousCount;
            }
        }
        else
        {
            isViewingCurrentRound = true;
            selectedIndex = currentLatestIdx;
            currentMessage = currentLatestIdx >= 0 ? messages[currentLatestIdx] : null;
            newMessagesWhileBrowsing = 0;
        }

        RaiseNavigationCommands();
    }

    private static int FindMessageIndex(IReadOnlyList<MessageItemViewModel> list, MessageItemViewModel target)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], target)) return i;
            if (target.MessageId is { } id && list[i].MessageId == id) return i;
            if (list[i].ClientMessageId == target.ClientMessageId) return i;
        }
        return -1;
    }

    private void UpdatePendingInteractions(IReadOnlyList<InteractionCardViewModel> next)
    {
        var selectedId = ActivePendingInteraction?.InteractionId;
        var same = pendingInteractions.Count == next.Count
            && pendingInteractions.Select((card, idx) => ReferenceEquals(card, next[idx])).All(match => match);
        if (!same)
        {
            pendingInteractions.Clear();
            foreach (var card in next) pendingInteractions.Add(card);
        }

        if (pendingInteractions.Count == 0)
        {
            activePendingIndex = -1;
        }
        else if (selectedId is { } id)
        {
            var found = -1;
            for (var i = 0; i < pendingInteractions.Count; i++)
            {
                if (pendingInteractions[i].InteractionId == id) { found = i; break; }
            }
            activePendingIndex = found >= 0 ? found : 0;
        }
        else
        {
            activePendingIndex = 0;
        }

        previousPendingCommand.RaiseCanExecuteChanged();
        nextPendingCommand.RaiseCanExecuteChanged();
    }

    private void UpdatePlanAndBackground(WorkPlanViewModel? nextPlan, IReadOnlyList<BackgroundTaskItemViewModel> nextBackground)
    {
        plan = nextPlan;

        backgroundTasks.Clear();
        foreach (var task in nextBackground) backgroundTasks.Add(task);

        realSubagentCount = nextBackground.Count(task => task.IsSubagent);
        realBackgroundCommandCount = nextBackground.Count(task => !task.IsSubagent);

        var toolCount = 0;
        var recentOps = new List<WorkItemViewModel>();
        if (nextPlan is not null)
        {
            foreach (var entry in nextPlan.Entries)
            {
                foreach (var item in entry.Items)
                {
                    if (!item.IsThought) toolCount++;
                    recentOps.Add(item);
                }
            }
            if (nextPlan.UnplannedActivity is { } unplanned)
            {
                foreach (var item in unplanned.Items)
                {
                    if (!item.IsThought) toolCount++;
                    recentOps.Add(item);
                }
            }
        }
        realToolCount = toolCount;

        planSegments.Clear();
        if (nextPlan is { HasPlan: true, Total: > 0 })
        {
            foreach (var entry in nextPlan.Entries)
            {
                planSegments.Add(new PlanSegmentItem(entry.IsCompleted, entry.IsActive));
            }
        }

        detailPlanEntries.Clear();
        if (nextPlan is not null)
        {
            foreach (var entry in nextPlan.Entries) detailPlanEntries.Add(entry);
        }

        detailRecentOperations.Clear();
        foreach (var op in recentOps.OrderBy(item => item.StartedAt).TakeLast(12))
        {
            detailRecentOperations.Add(op);
        }

        RebuildProcessSummary();
    }

    private void RebuildProcessSummary()
    {
        var parts = new List<string>(5);
        if (realToolCount > 0) parts.Add(Loc.F("Chat.Activity.ToolsCount", realToolCount));
        if (realSubagentCount > 0) parts.Add(Loc.F("Chat.Activity.SubagentsCount", realSubagentCount));
        if (realBackgroundCommandCount > 0) parts.Add(Loc.F("Chat.Activity.BackgroundCount", realBackgroundCommandCount));
        if (HasPlanProgress) parts.Add(Loc.T("Chat.Activity.PlanLabel"));
        if (parts.Count == 0 && !string.IsNullOrWhiteSpace(CurrentActivityText))
            parts.Add(CurrentActivityText!);
        processSummaryText = string.Join(" · ", parts);
    }

    private void GoPreviousMessage()
    {
        if (!CanGoPrevious) return;
        if (isViewingCurrentRound && currentRoundMessages.Count == 0)
        {
            isViewingCurrentRound = false;
            SetSelectedIndex(messages.Count - 1, userNavigated: true);
            return;
        }
        isViewingCurrentRound = false;
        SetSelectedIndex(selectedIndex - 1, userNavigated: true);
    }

    private void GoNextMessage()
    {
        if (!CanGoNext) return;
        if (selectedIndex < messages.Count - 1)
        {
            var nextIdx = selectedIndex + 1;
            var currentLatestIdx = currentRoundMessages.Count > 0 ? FindMessageIndex(messages, currentRoundMessages[^1]) : -1;
            if (currentLatestIdx >= 0 && nextIdx == currentLatestIdx)
            {
                JumpToLatest();
                return;
            }
            SetSelectedIndex(nextIdx, userNavigated: true);
            return;
        }
        JumpToLatest();
    }

    private void JumpToLatest()
    {
        isViewingCurrentRound = true;
        newMessagesWhileBrowsing = 0;
        var currentLatestIdx = currentRoundMessages.Count > 0 ? FindMessageIndex(messages, currentRoundMessages[^1]) : -1;
        selectedIndex = currentLatestIdx;
        currentMessage = currentLatestIdx >= 0 ? messages[currentLatestIdx] : null;
        RaiseNavigationCommands();
        RaiseAllDisplayProperties();
    }

    private void SetSelectedIndex(int index, bool userNavigated)
    {
        if (index < 0 || index >= messages.Count) return;
        selectedIndex = index;
        currentMessage = messages[index];
        if (IsViewingLatest) newMessagesWhileBrowsing = 0;
        RaiseNavigationCommands();
        RaiseAllDisplayProperties();
    }

    private void GoPreviousPending()
    {
        if (!CanGoPrevPending) return;
        activePendingIndex--;
        isPendingDetailsExpanded = false;
        RaisePendingChanged();
    }

    private void GoNextPending()
    {
        if (!CanGoNextPending) return;
        activePendingIndex++;
        isPendingDetailsExpanded = false;
        RaisePendingChanged();
    }

    private void RaisePendingChanged()
    {
        previousPendingCommand.RaiseCanExecuteChanged();
        nextPendingCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(ActivePendingIndex));
        OnPropertyChanged(nameof(ActivePendingInteraction));
        OnPropertyChanged(nameof(PendingCounterText));
        OnPropertyChanged(nameof(CanGoPrevPending));
        OnPropertyChanged(nameof(CanGoNextPending));
        OnPropertyChanged(nameof(IsPendingDetailsExpanded));
        OnPropertyChanged(nameof(PendingDetailsToggleLabel));
        OnPropertyChanged(nameof(PendingSummaryLine));
        OnPropertyChanged(nameof(PendingSummaryIsCode));
        OnPropertyChanged(nameof(PendingKindIcon));
        OnPropertyChanged(nameof(ShowsCompactPendingActions));
        OnPropertyChanged(nameof(PendingHasExpandableDetails));
        OnPropertyChanged(nameof(PendingRequiresFormArea));
        OnPropertyChanged(nameof(ShowsPendingExpandedArea));
        OnPropertyChanged(nameof(HasBubbleSurface));
    }

    private void RaiseNavigationCommands()
    {
        previousMessageCommand.RaiseCanExecuteChanged();
        nextMessageCommand.RaiseCanExecuteChanged();
        jumpToLatestCommand.RaiseCanExecuteChanged();
        toggleTurnCommand.RaiseCanExecuteChanged();
    }

    private void RaiseAllDisplayProperties()
    {
        RaiseNavigationCommands();
        previousPendingCommand.RaiseCanExecuteChanged();
        nextPendingCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(string.Empty);
    }
}
