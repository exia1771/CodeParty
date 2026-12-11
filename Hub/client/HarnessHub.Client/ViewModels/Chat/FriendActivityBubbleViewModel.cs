using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>One bar segment inside the compact plan progress indicator.</summary>
public sealed record PlanSegmentItem(bool IsDone, bool IsActive);

/// <summary>
/// One browsable chronological item (message or interaction card) inside a friend's activity bubble or snapshot.
/// Supports arbitrary-index jumping and low-noise visual markers for @me, replies-to-me, and cards.
/// </summary>
public sealed class BubbleHistoryEntryViewModel : ObservableObject
{
    private bool isSelected;
    private bool isLatest;

    public BubbleHistoryEntryViewModel(
        int index,
        MessageItemViewModel? message,
        InteractionCardViewModel? card,
        bool mentionsMe,
        bool repliesToMe,
        ICommand selectCommand)
    {
        Index = index;
        Message = message;
        Card = card;
        MentionsMe = mentionsMe;
        RepliesToMe = repliesToMe;
        SelectCommand = selectCommand;
        CreatedAt = message?.CreatedAt ?? card?.CreatedAt ?? DateTimeOffset.MinValue;
    }

    public int Index { get; }
    public int Number => Index + 1;
    public MessageItemViewModel? Message { get; }
    public InteractionCardViewModel? Card { get; }
    public DateTimeOffset CreatedAt { get; }
    public string TimeText => CreatedAt.ToLocalTime().ToString("HH:mm");
    public bool IsCard => Card is not null;
    public bool IsPendingCard => Card is { IsPending: true };
    public bool MentionsMe { get; }
    public bool RepliesToMe { get; }
    public ICommand SelectCommand { get; }

    public Guid? StableMessageId => Message?.MessageId ?? (Card is { MessageId: var id } && id != Guid.Empty ? id : null);
    public Guid? StableInteractionId => Card?.InteractionId;

    public bool IsSelected
    {
        get => isSelected;
        internal set => SetProperty(ref isSelected, value);
    }

    public bool IsLatest
    {
        get => isLatest;
        internal set => SetProperty(ref isLatest, value);
    }

    /// <summary>Visual marker category: pending | card | mention | reply | normal.</summary>
    public string MarkerKind => IsPendingCard ? "pending"
        : IsCard ? "card"
        : MentionsMe ? "mention"
        : RepliesToMe ? "reply"
        : "normal";

    public bool HasMarker => MarkerKind != "normal";

    public string? MarkerBadgeText => MarkerKind switch
    {
        "pending" => Loc.T("Chat.Activity.MarkerPending"),
        "card" => Loc.T("Chat.Activity.MarkerCard"),
        "mention" => Loc.T("Chat.0591"),
        "reply" => Loc.T("Chat.Activity.MarkerReplyToMe"),
        _ => null
    };

    public string PreviewText => Message is not null
        ? (!string.IsNullOrWhiteSpace(Message.BodyLine) ? Message.BodyLine : Message.ListAttachmentText ?? Loc.T("Chat.0063"))
        : Card?.Title ?? string.Empty;

    public string TooltipText
    {
        get
        {
            var header = $"#{Number} · {TimeText}";
            if (!string.IsNullOrEmpty(MarkerBadgeText)) header += $" · {MarkerBadgeText}";
            return string.IsNullOrEmpty(PreviewText) ? header : $"{header}\n{PreviewText}";
        }
    }

    public string AccessibleName => $"{Number}，{TimeText}"
        + (string.IsNullOrEmpty(MarkerBadgeText) ? string.Empty : $"，{MarkerBadgeText}")
        + (string.IsNullOrEmpty(PreviewText) ? string.Empty : $"：{PreviewText}");
}

/// <summary>
/// Phase 1 message-anchored friend activity bubble / historical snapshot.
/// <list type="bullet">
/// <item><description>Live bubbles (<see cref="IsHistoricalSnapshot"/> == false) anchor beneath the triggering user message/reply, expose migrated ActivityBar capabilities (ContextRing, tok/s + basis, model speed/switch, Stop/Resume, workspace failure recovery, MemberMenu), priority pending cards, and in-bubble history navigation.</description></item>
/// <item><description>Historical snapshots (<see cref="IsHistoricalSnapshot"/> == true) remain in place when the user starts a new turn or the friend finishes, preserving only that round's own messages, cards, frozen plan/operations, and still-running old-round background tasks — never pulling live ContextRing/throughput or pointing old Stop buttons at a newer round.</description></item>
/// </list>
/// </summary>
public sealed class FriendActivityBubbleViewModel : ChatItemViewModel
{
    public const int InlineMarkerLimit = 6;

    private readonly GroupViewModel group;
    private readonly List<MessageItemViewModel> messages = [];
    private readonly ObservableCollection<BubbleHistoryEntryViewModel> historyEntries = [];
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
    private readonly LocalCommand toggleJumpListCommand;

    private ActivityRowViewModel? activityRow;
    private WorkPlanViewModel? plan;
    private WorkPlanViewModel? frozenHistoricalPlan;
    private bool isHistoricalSnapshot;
    private BubbleHistoryEntryViewModel? currentEntry;
    private int selectedIndex = -1;
    private bool isViewingCurrentRound = true;
    private int newMessagesWhileBrowsing;
    private int activePendingIndex = -1;
    private bool isPendingDetailsExpanded;
    private bool isDetailsExpanded;
    private bool isJumpListOpen;
    private Guid? anchorRootMessageId;
    private Guid? triggerMessageId;
    private Guid? unloadedAnchorMessageId;
    private string? actionId;
    private MessageItemViewModel? replacedStandaloneMessage;
    private int realToolCount;
    private int realSubagentCount;
    private int realBackgroundCommandCount;
    private string processSummaryText = string.Empty;

    public FriendActivityBubbleViewModel(GroupViewModel group, MemberViewModel member, string memberKey, string? bubbleKey = null)
    {
        this.group = group;
        Member = member;
        MemberKey = memberKey;
        BubbleKey = string.IsNullOrEmpty(bubbleKey) ? memberKey : bubbleKey;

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
                if (!isHistoricalSnapshot && activityRow is { } row) _ = group.Activity.ToggleTurnAsync(row);
            },
            () => !isHistoricalSnapshot && activityRow is { HasTurn: true, TurnEnabled: true });
        toggleJumpListCommand = new LocalCommand(() => IsJumpListOpen = !IsJumpListOpen, () => UsesJumpList);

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
    public string BubbleKey { get; }
    public Guid? AgentId => Member.AgentId;
    public string AuthorName => Member.Name;

    /// <summary>True when this bubble is a preserved snapshot of an earlier/completed round at its original user anchor.</summary>
    public bool IsHistoricalSnapshot
    {
        get => isHistoricalSnapshot;
        internal set
        {
            if (SetProperty(ref isHistoricalSnapshot, value))
            {
                if (value && plan is not null && frozenHistoricalPlan is null)
                    frozenHistoricalPlan = plan;
                toggleTurnCommand.RaiseCanExecuteChanged();
            }
        }
    }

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
    public MessageItemViewModel? LatestMessage => messages.Count > 0 ? messages[^1] : null;
    public IReadOnlyList<MessageItemViewModel> CurrentRoundMessages => messages;
    public bool HasCurrentRoundMessages => messages.Count > 0;

    internal MessageItemViewModel? ReplacedStandaloneMessage
    {
        get => replacedStandaloneMessage;
        set => replacedStandaloneMessage = value;
    }

    // In-bubble history entries & arbitrary-index navigation.
    public ObservableCollection<BubbleHistoryEntryViewModel> HistoryEntries => historyEntries;
    public BubbleHistoryEntryViewModel? CurrentEntry => currentEntry;
    public IReadOnlyList<MessageItemViewModel> Messages => messages;
    public MessageItemViewModel? CurrentMessage => currentEntry?.Message;
    public InteractionCardViewModel? CurrentHistoryCard => currentEntry?.Card;
    public bool HasCurrentMessage => currentEntry?.Message is not null;
    public bool HasCurrentHistoryCard => currentEntry?.Card is not null;
    public bool HasCurrentContent => HasCurrentMessage || HasCurrentHistoryCard;
    public bool CurrentRepliesToMe => currentEntry?.RepliesToMe == true;
    public int SelectedIndex => selectedIndex;
    public int TotalEntryCount => historyEntries.Count;
    public int TotalMessageCount => messages.Count;
    public bool HasMultipleMessages => historyEntries.Count > 1;
    public bool ShowsHistoryNavigation => historyEntries.Count > 1 || IsBrowsingHistory;
    public bool UsesInlineMarkers => ShowsHistoryNavigation && historyEntries.Count <= InlineMarkerLimit;
    public bool UsesJumpList => ShowsHistoryNavigation && historyEntries.Count > InlineMarkerLimit;
    public bool IsViewingLatest => isViewingCurrentRound;
    public bool IsBrowsingHistory => !isViewingCurrentRound && selectedIndex >= 0 && selectedIndex < historyEntries.Count;
    public bool CanGoPrevious => isViewingCurrentRound
        ? (historyEntries.Count > 0 && (selectedIndex < 0 ? historyEntries.Count > 0 : selectedIndex > 0))
        : selectedIndex > 0;
    public bool CanGoNext => !isViewingCurrentRound && selectedIndex >= 0 && selectedIndex < historyEntries.Count - 1;
    public string HistoryPositionText => selectedIndex >= 0 && historyEntries.Count > 0
        ? Loc.F("Chat.Activity.HistoryPosition", selectedIndex + 1, historyEntries.Count)
        : historyEntries.Count > 0
            ? Loc.F("Chat.Activity.HistorySavedCount", historyEntries.Count)
            : string.Empty;
    public string? ViewingHistoryLabel => IsBrowsingHistory
        ? Loc.F("Chat.Activity.ViewingHistory", selectedIndex + 1, historyEntries.Count)
        : null;
    public int NewMessagesWhileBrowsing => newMessagesWhileBrowsing;
    public bool HasNewMessagesWhileBrowsing => IsBrowsingHistory && newMessagesWhileBrowsing > 0;
    public string? NewMessagesBannerText => HasNewMessagesWhileBrowsing
        ? Loc.F("Chat.Activity.NewMessagesJump", newMessagesWhileBrowsing)
        : IsBrowsingHistory
            ? Loc.T("Chat.Activity.BackToLatest")
            : null;
    public bool ShowsBackToLatest => IsBrowsingHistory;

    public bool IsJumpListOpen
    {
        get => isJumpListOpen;
        set => SetProperty(ref isJumpListOpen, value);
    }

    public ICommand PreviousMessageCommand => previousMessageCommand;
    public ICommand NextMessageCommand => nextMessageCommand;
    public ICommand JumpToLatestCommand => jumpToLatestCommand;
    public ICommand ToggleJumpListCommand => toggleJumpListCommand;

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

    public bool ShowsCompactPendingActions => ActivePendingInteraction is { IsPending: true } card
        && (card.IsToolApproval || card.IsConfirm);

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

    public bool PendingRequiresFormArea => ActivePendingInteraction is { } card
        && (card.IsSingleChoice || card.IsMultiChoice || card.IsMultiStep || card.ShowsTextInput
            || card.IsTaskAcceptance || card.IsDangerous || card.ShowsRevokeOperationAction
            || card.IsDeliveryProblem || !string.IsNullOrWhiteSpace(card.Error));

    public bool ShowsPendingExpandedArea => HasPendingInteractions && (PendingRequiresFormArea || IsPendingDetailsExpanded);

    /// <summary>False when this bubble only hosts a pending approval row with no message/card, active status, or footer.</summary>
    public bool HasBubbleSurface => HasCurrentContent || HasFooter || HasWorkspaceWarning
        || IsWorking || HasTurn || ShowsHistoryNavigation || !HasPendingInteractions;

    // Header & status (strictly truthful: historical snapshots never borrow live turn status or live runtime).
    public string? ConnectorOrModelText =>
        !string.IsNullOrWhiteSpace(CurrentMessage?.AuthorConnectorName) ? CurrentMessage!.AuthorConnectorName
        : (!isHistoricalSnapshot && Member.ChatRuntime is { } runtime && (runtime.Snapshot.Model.DisplayName ?? runtime.Snapshot.Model.Id) is { Length: > 0 })
            ? runtime.ModelName
            : null;
    public string? DisplayTimeText => currentEntry?.TimeText;
    public bool HasRunningBackgroundTasks => backgroundTasks.Any(task => task.IsLiveRunning);
    public bool IsHistoricalBackgroundRunning => isHistoricalSnapshot && HasRunningBackgroundTasks;
    public string Status => isHistoricalSnapshot
        ? (HasPendingInteractions ? "waiting" : HasRunningBackgroundTasks ? "working" : "snapshot")
        : (activityRow?.Status ?? "idle");
    public bool IsWorking => !isHistoricalSnapshot && activityRow?.IsWorking == true;
    public bool IsWaiting => (!isHistoricalSnapshot && Status is "waiting" or "retrying") || HasPendingInteractions;
    public bool IsPaused => !isHistoricalSnapshot && Status is "paused";
    public bool IsBlocked => !isHistoricalSnapshot && (Status is "blocked" or "unavailable" || HasWorkspaceWarning);
    public bool HasLiveStatus => IsWorking || IsWaiting || IsPaused || IsBlocked || IsHistoricalBackgroundRunning;
    public string? LiveStatusText =>
        !isHistoricalSnapshot && HasWorkspaceWarning ? WorkspaceFailure!.ShortStatusText
        : HasPendingInteractions ? Loc.T("Member.0059")
        : IsHistoricalBackgroundRunning ? Loc.T("Chat.Activity.OldRoundRunning")
        : !isHistoricalSnapshot && (IsWorking || IsPaused || IsBlocked) ? activityRow?.StateText
        : null;

    // Migrated ActivityBar pill capabilities (STRICTLY gated off on historical snapshots!).
    public bool ShowsAvatarConnectionDot => !isHistoricalSnapshot;
    public ConnectionState? AvatarConnection => !isHistoricalSnapshot
        ? (activityRow?.AvatarConnection ?? Member.ConnectionDot)
        : null;
    public string? AvatarConnectionText => !isHistoricalSnapshot
        ? (activityRow?.AvatarConnectionText ?? Member.ConnectionText)
        : null;
    public bool HasLiveContext => !isHistoricalSnapshot && Member.ChatRuntime is { HasContext: true };
    public double LiveContextRingValue => !isHistoricalSnapshot && Member.ChatRuntime is { } rt ? rt.ContextRingValue : double.NaN;
    public string? LiveContextText => HasLiveContext ? Member.ChatRuntime!.ChatContextText : null;
    public string? LiveContextDetail => HasLiveContext ? Member.ChatRuntime!.ChatContextDetail : null;
    public string? LiveContextAccessibleText => HasLiveContext ? Member.ChatRuntime!.ContextAccessibleText : null;
    public bool HasLiveThroughput => !isHistoricalSnapshot && Member.ChatRuntime is { HasThroughputValue: true };
    public string? LiveThroughputText => HasLiveThroughput ? Member.ChatRuntime!.PillThroughputValueText : null;
    public string? LiveThroughputLine => HasLiveThroughput ? Member.ChatRuntime!.ThroughputLine : null;
    public string? LiveThroughputDetail => HasLiveThroughput ? Member.ChatRuntime!.ThroughputDetail : null;
    public string? LiveThroughputToolTip => HasLiveThroughput ? $"{LiveThroughputLine}\n{LiveThroughputDetail}" : null;
    public bool HasModelSpeed => !isHistoricalSnapshot && activityRow?.HasModelSpeed == true;
    public string ModelSpeedIcon => activityRow?.ModelSpeedIcon ?? "SpeedFast";
    public string? ModelSpeedName => HasModelSpeed ? activityRow?.ModelSpeedName : null;
    public bool IsSwitchingModel => !isHistoricalSnapshot && activityRow?.IsSwitchingModel == true;
    public bool HasPendingModelSwitch => !isHistoricalSnapshot && activityRow?.HasPendingModelSwitch == true;
    public string? PendingModelSwitchTip => HasPendingModelSwitch ? activityRow?.PendingModelSwitchTip : null;
    public bool ShowsContextRing => !isHistoricalSnapshot && (HasLiveContext || IsSwitchingModel);
    public bool HasRuntimeMetrics => HasLiveContext || HasLiveThroughput || HasModelSpeed || HasPendingModelSwitch;

    // Turn control (real Stop / Resume ONLY on live bubble — historical snapshots NEVER point Stop at a new round!).
    public bool HasTurn => !isHistoricalSnapshot && activityRow?.HasTurn == true;
    public string? TurnAction => isHistoricalSnapshot ? null : activityRow?.TurnAction;
    public bool TurnEnabled => !isHistoricalSnapshot && activityRow?.TurnEnabled == true;
    public string TurnTip => isHistoricalSnapshot ? string.Empty : activityRow?.TurnTip ?? string.Empty;
    public ICommand ToggleTurnCommand => toggleTurnCommand;

    // Workspace failure recovery (live bubble only).
    public WorkspaceFailureRow? WorkspaceFailure => isHistoricalSnapshot ? null : activityRow?.WorkspaceFailure;
    public bool HasWorkspaceWarning => !isHistoricalSnapshot && activityRow?.HasWorkspaceWarning == true;
    public bool HasWorkspaceSelectionRequired => !isHistoricalSnapshot && activityRow?.HasWorkspaceSelectionRequired == true;

    // Evidence-backed process / plan / activity / background summary.
    public ActivityRowViewModel? ActivityRow => isHistoricalSnapshot ? null : activityRow;
    public WorkPlanViewModel? Plan => isHistoricalSnapshot ? frozenHistoricalPlan : plan;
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
    public bool HasPlanProgress => Plan is { HasPlan: true, Total: > 0 };
    public string? PlanFractionText => HasPlanProgress ? Plan!.ProgressText : null;
    public string? StepBadge => (!isHistoricalSnapshot ? activityRow?.StepBadge : null) ?? (HasPlanProgress ? Plan!.StepText : null);
    public string? CurrentActivityText => isHistoricalSnapshot ? null : activityRow?.InlineText;
    public bool CurrentActivityIsCode => !isHistoricalSnapshot && activityRow?.InlineIsCode == true;
    public string? ElapsedText => !isHistoricalSnapshot && activityRow is { IsWorking: true, HasElapsed: true } ? activityRow.ElapsedText : null;
    public bool HasElapsed => !string.IsNullOrEmpty(ElapsedText);
    public string ProcessSummaryText => processSummaryText;
    public bool HasProcessSummary =>
        HasTools || HasSubagents || HasBackgroundCommands || HasPlanProgress
        || !string.IsNullOrEmpty(CurrentActivityText) || HasElapsed;
    public bool HasFooter => HasProcessSummary || HasRuntimeMetrics || HasTurn || HasDetailsContent;
    public bool HasDetailsContent =>
        detailPlanEntries.Count > 0 || detailRecentOperations.Count > 0 || backgroundTasks.Count > 0 || HasRuntimeMetrics;
    public string? CurrentTaskTitle => Plan?.CurrentTask?.Title;
    public bool HasCurrentTaskTitle => !string.IsNullOrWhiteSpace(CurrentTaskTitle);

    public bool IsDetailsExpanded
    {
        get => isDetailsExpanded;
        set
        {
            if (SetProperty(ref isDetailsExpanded, value))
                OnPropertyChanged(nameof(DetailsToggleLabel));
        }
    }

    public string DetailsToggleLabel => IsDetailsExpanded
        ? Loc.T("Chat.Activity.CollapseDetails")
        : Loc.T("Chat.Activity.ExpandDetails");

    public ICommand ToggleDetailsCommand => toggleDetailsCommand;

    public override bool CanReply => CurrentMessage?.CanReply == true;

    public override string AccessibleText
    {
        get
        {
            var parts = new List<string> { AuthorName };
            if (!string.IsNullOrEmpty(LiveStatusText)) parts.Add(LiveStatusText);
            if (HasPendingInteractions) parts.Add(Loc.F("Chat.List.PendingCount", PendingCount));
            if (ShowsHistoryNavigation) parts.Add(HistoryPositionText);
            if (CurrentMessage is { HasBody: true }) parts.Add(CurrentMessage.BodyLine);
            else if (CurrentHistoryCard is { } card) parts.Add(card.Title);
            if (!string.IsNullOrEmpty(ProcessSummaryText)) parts.Add(ProcessSummaryText);
            if (HasLiveContext) parts.Add(LiveContextText!);
            if (HasLiveThroughput) parts.Add(LiveThroughputText!);
            return string.Join("，", parts);
        }
    }

    public ChatNavigationTarget BuildListNavigationTarget() => new(
        BranchId: group.Branches?.ViewedBranchId,
        MessageId: CurrentMessage?.MessageId ?? CurrentHistoryCard?.MessageId,
        InteractionId: ActivePendingInteraction?.InteractionId ?? CurrentHistoryCard?.InteractionId,
        SessionTaskId: Plan?.CurrentTask?.TaskId,
        AgentId: Member.AgentId);

    public bool ContainsMessage(Guid messageId) =>
        historyEntries.Any(entry => entry.StableMessageId == messageId)
        || pendingInteractions.Any(card => card.MessageId == messageId);

    public bool SelectMessageById(Guid messageId)
    {
        var idx = FindEntryIndexByMessageId(messageId);
        if (idx < 0) return false;
        SelectEntry(idx);
        return true;
    }

    /// <summary>Jumps directly to any entry inside this bubble's history without forcing auto-jump on future arrivals.</summary>
    public void SelectEntry(int index)
    {
        if (index < 0 || index >= historyEntries.Count) return;
        IsJumpListOpen = false;
        var latestIdx = historyEntries.Count - 1;
        isViewingCurrentRound = index == latestIdx;
        selectedIndex = index;
        currentEntry = historyEntries[index];
        if (isViewingCurrentRound) newMessagesWhileBrowsing = 0;
        SyncEntrySelectionFlags();
        RaiseAllDisplayProperties();
    }

    internal void UpdateState(
        IReadOnlyList<MessageItemViewModel> roundMessages,
        IReadOnlyList<InteractionCardViewModel> roundHistoryCards,
        IReadOnlyList<InteractionCardViewModel> nextPending,
        ActivityRowViewModel? nextActivityRow,
        WorkPlanViewModel? nextPlan,
        IReadOnlyList<BackgroundTaskItemViewModel> nextBackgroundTasks,
        bool historical,
        IReadOnlyDictionary<Guid, MessageItemViewModel> messageIndex)
    {
        var wasHistorical = isHistoricalSnapshot;
        if (historical && !wasHistorical && plan is not null && frozenHistoricalPlan is null)
            frozenHistoricalPlan = plan;

        isHistoricalSnapshot = historical;
        UpdateEntries(roundMessages, roundHistoryCards, messageIndex);
        UpdatePendingInteractions(nextPending);
        AttachActivityRow(historical ? null : nextActivityRow);
        UpdatePlanAndBackground(historical ? frozenHistoricalPlan : nextPlan, nextBackgroundTasks);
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
        if (!isHistoricalSnapshot)
        {
            OnPropertyChanged(nameof(AvatarConnection));
            OnPropertyChanged(nameof(AvatarConnectionText));
            OnPropertyChanged(nameof(HasLiveContext));
            OnPropertyChanged(nameof(LiveContextRingValue));
            OnPropertyChanged(nameof(LiveContextText));
            OnPropertyChanged(nameof(LiveContextDetail));
            OnPropertyChanged(nameof(LiveContextAccessibleText));
            OnPropertyChanged(nameof(HasLiveThroughput));
            OnPropertyChanged(nameof(LiveThroughputText));
            OnPropertyChanged(nameof(LiveThroughputLine));
            OnPropertyChanged(nameof(LiveThroughputDetail));
            OnPropertyChanged(nameof(LiveThroughputToolTip));
            OnPropertyChanged(nameof(ShowsContextRing));
            OnPropertyChanged(nameof(HasRuntimeMetrics));
            OnPropertyChanged(nameof(HasFooter));
            OnPropertyChanged(nameof(HasDetailsContent));
            OnPropertyChanged(nameof(HasBubbleSurface));
        }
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

    private void UpdateEntries(
        IReadOnlyList<MessageItemViewModel> nextMessages,
        IReadOnlyList<InteractionCardViewModel> nextCards,
        IReadOnlyDictionary<Guid, MessageItemViewModel> messageIndex)
    {
        var wasViewingLatest = isViewingCurrentRound;
        var pinnedMsg = currentEntry?.Message;
        var pinnedCard = currentEntry?.Card;
        var previousCount = historyEntries.Count;
        var previousLatestEntry = historyEntries.Count > 0 ? historyEntries[^1] : null;

        messages.Clear();
        messages.AddRange(nextMessages);

        // Merge round messages + attributed cards chronologically without duplicating pending-only entries
        // unless they also carry historical state (settled/answered cards stay browsable with a card marker).
        var combined = new List<(DateTimeOffset At, MessageItemViewModel? Msg, InteractionCardViewModel? Card)>(nextMessages.Count + nextCards.Count);
        foreach (var msg in nextMessages) combined.Add((msg.CreatedAt, msg, null));
        foreach (var card in nextCards) combined.Add((card.CreatedAt, null, card));
        combined.Sort((a, b) => a.At.CompareTo(b.At));

        var userCallName = group.UserCallName;
        historyEntries.Clear();
        for (var i = 0; i < combined.Count; i++)
        {
            var idx = i;
            var (_, msg, card) = combined[i];
            var mentionsMe = msg is { IsMine: false } && MentionText.MentionsSelf(msg.Body, userCallName);
            var repliesToMe = msg is { ReplyToMessageId: { } targetId }
                && messageIndex.TryGetValue(targetId, out var targetMsg)
                && targetMsg.IsMine;
            var entry = new BubbleHistoryEntryViewModel(
                idx, msg, card, mentionsMe, repliesToMe,
                new LocalCommand(() => SelectEntry(idx)));
            historyEntries.Add(entry);
        }

        if (historyEntries.Count == 0)
        {
            isViewingCurrentRound = true;
            selectedIndex = -1;
            currentEntry = null;
            newMessagesWhileBrowsing = 0;
            IsJumpListOpen = false;
            RaiseNavigationCommands();
            return;
        }

        if (wasViewingLatest || (pinnedMsg is null && pinnedCard is null))
        {
            isViewingCurrentRound = true;
            selectedIndex = historyEntries.Count - 1;
            currentEntry = historyEntries[selectedIndex];
            newMessagesWhileBrowsing = 0;
            SyncEntrySelectionFlags();
            RaiseNavigationCommands();
            return;
        }

        // Reader is manually browsing an older entry: keep them pinned to that exact item!
        var pinnedIndex = FindEntryIndex(pinnedMsg, pinnedCard);
        if (pinnedIndex >= 0)
        {
            isViewingCurrentRound = false;
            selectedIndex = pinnedIndex;
            currentEntry = historyEntries[pinnedIndex];
            if (previousLatestEntry is not null)
            {
                var prevLatestIdx = FindEntryIndex(previousLatestEntry.Message, previousLatestEntry.Card);
                var arrivals = prevLatestIdx >= 0
                    ? Math.Max(0, (historyEntries.Count - 1) - prevLatestIdx)
                    : Math.Max(0, historyEntries.Count - previousCount);
                if (arrivals > 0) newMessagesWhileBrowsing += arrivals;
            }
            else if (historyEntries.Count > previousCount)
            {
                newMessagesWhileBrowsing += historyEntries.Count - previousCount;
            }
        }
        else
        {
            isViewingCurrentRound = true;
            selectedIndex = historyEntries.Count - 1;
            currentEntry = historyEntries[selectedIndex];
            newMessagesWhileBrowsing = 0;
        }

        SyncEntrySelectionFlags();
        RaiseNavigationCommands();
    }

    private void SyncEntrySelectionFlags()
    {
        var last = historyEntries.Count - 1;
        for (var i = 0; i < historyEntries.Count; i++)
        {
            historyEntries[i].IsSelected = i == selectedIndex;
            historyEntries[i].IsLatest = i == last;
        }
    }

    private int FindEntryIndex(MessageItemViewModel? targetMsg, InteractionCardViewModel? targetCard)
    {
        for (var i = 0; i < historyEntries.Count; i++)
        {
            var entry = historyEntries[i];
            if (targetMsg is not null && entry.Message is not null)
            {
                if (ReferenceEquals(entry.Message, targetMsg)) return i;
                if (targetMsg.MessageId is { } id && entry.Message.MessageId == id) return i;
                if (entry.Message.ClientMessageId == targetMsg.ClientMessageId) return i;
            }
            if (targetCard is not null && entry.Card is not null)
            {
                if (ReferenceEquals(entry.Card, targetCard) || entry.Card.InteractionId == targetCard.InteractionId) return i;
            }
        }
        return -1;
    }

    private int FindEntryIndexByMessageId(Guid messageId)
    {
        for (var i = 0; i < historyEntries.Count; i++)
        {
            if (historyEntries[i].StableMessageId == messageId) return i;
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
        if (!isHistoricalSnapshot)
            plan = nextPlan;

        var activePlan = isHistoricalSnapshot ? frozenHistoricalPlan : plan;

        backgroundTasks.Clear();
        foreach (var task in nextBackground) backgroundTasks.Add(task);

        realSubagentCount = nextBackground.Count(task => task.IsSubagent);
        realBackgroundCommandCount = nextBackground.Count(task => !task.IsSubagent);

        var toolCount = 0;
        var recentOps = new List<WorkItemViewModel>();
        if (activePlan is not null)
        {
            foreach (var entry in activePlan.Entries)
            {
                foreach (var item in entry.Items)
                {
                    if (!item.IsThought) toolCount++;
                    recentOps.Add(item);
                }
            }
            if (activePlan.UnplannedActivity is { } unplanned)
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
        if (activePlan is { HasPlan: true, Total: > 0 })
        {
            foreach (var entry in activePlan.Entries)
                planSegments.Add(new PlanSegmentItem(entry.IsCompleted, entry.IsActive));
        }

        detailPlanEntries.Clear();
        if (activePlan is not null)
        {
            foreach (var entry in activePlan.Entries) detailPlanEntries.Add(entry);
        }

        detailRecentOperations.Clear();
        foreach (var op in recentOps.OrderBy(item => item.StartedAt).TakeLast(12))
            detailRecentOperations.Add(op);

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
        if (isViewingCurrentRound && selectedIndex < 0)
        {
            SelectEntry(historyEntries.Count - 1);
            return;
        }
        SelectEntry(selectedIndex - 1);
    }

    private void GoNextMessage()
    {
        if (!CanGoNext) return;
        SelectEntry(selectedIndex + 1);
    }

    private void JumpToLatest()
    {
        IsJumpListOpen = false;
        isViewingCurrentRound = true;
        newMessagesWhileBrowsing = 0;
        selectedIndex = historyEntries.Count - 1;
        currentEntry = selectedIndex >= 0 ? historyEntries[selectedIndex] : null;
        SyncEntrySelectionFlags();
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
        toggleJumpListCommand.RaiseCanExecuteChanged();
    }

    private void RaiseAllDisplayProperties()
    {
        RaiseNavigationCommands();
        previousPendingCommand.RaiseCanExecuteChanged();
        nextPendingCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(string.Empty);
    }
}
