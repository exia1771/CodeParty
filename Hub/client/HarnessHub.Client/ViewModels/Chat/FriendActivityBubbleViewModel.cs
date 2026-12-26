using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>One bar segment inside the compact plan progress indicator.</summary>
public sealed record PlanSegmentItem(bool IsDone, bool IsActive);

/// <summary>Display row for one plan checklist step (from live <see cref="WorkPlanEntryViewModel"/> or persisted <see cref="ChatActivityPlanSnapshot"/>).</summary>
public sealed record BubblePlanStepItem(string Text, bool IsCompleted, bool IsActive, string StatusLabel);

/// <summary>Display row for one real tool/skill operation (from attributed <see cref="TimelineActivityView"/> or live <see cref="WorkItemViewModel"/>).</summary>
public sealed record BubbleOperationItem(string Title, string KindIcon, string StatusLabel, DateTimeOffset SortAt);

/// <summary>Display row for one completed native turn usage ledger entry from <see cref="ChatActivitySnapshotView.Usage"/>.</summary>
public sealed record BubbleUsageSampleItem(string EntryId, string HeaderText, string DetailText, string? CostText);

public readonly record struct BubbleRecipient(Guid AgentId, string Name, Color Color);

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
        ICommand selectCommand,
        IReadOnlyList<BubbleRecipient>? recipients = null)
    {
        Index = index;
        Message = message;
        Card = card;
        MentionsMe = mentionsMe;
        RepliesToMe = repliesToMe;
        SelectCommand = selectCommand;
        Recipients = recipients ?? [];
        RecipientBrush = CreateRecipientBrush(Recipients);
        CreatedAt = message?.ChatTime ?? card?.CreatedAt ?? DateTimeOffset.MinValue;
        ObserveLanguage();
    }

    public IReadOnlyList<BubbleRecipient> Recipients { get; }
    public bool HasRecipients => Recipients.Count > 0;
    public Brush? RecipientBrush { get; }
    public string? RecipientText => HasRecipients
        ? Loc.F("Chat.Activity.Recipients", string.Join(Loc.IsEnglish ? ", " : "、", Recipients.Select(r => r.Name)))
        : null;

    private static Brush? CreateRecipientBrush(IReadOnlyList<BubbleRecipient> recipients)
    {
        if (recipients.Count == 0) return null;
        if (recipients.Count == 1)
        {
            var solid = new SolidColorBrush(recipients[0].Color);
            solid.Freeze();
            return solid;
        }

        var brush = new LinearGradientBrush { EndPoint = new System.Windows.Point(1, 0) };
        for (var i = 0; i < recipients.Count; i++)
        {
            brush.GradientStops.Add(new GradientStop(recipients[i].Color, (double)i / recipients.Count));
            brush.GradientStops.Add(new GradientStop(recipients[i].Color, (double)(i + 1) / recipients.Count));
        }
        brush.Freeze();
        return brush;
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
    public bool InvolvesMe => MentionsMe || RepliesToMe;
    public ICommand SelectCommand { get; }

    public Guid? StableMessageId => Message?.MessageId ?? (Card is { MessageId: var id } && id != Guid.Empty ? id : null);
    public Guid? StableInteractionId => Card?.InteractionId;

    public bool IsSelected
    {
        get => isSelected;
        internal set
        {
            if (SetProperty(ref isSelected, value))
                OnPropertyChanged(nameof(SegmentStatusText));
        }
    }

    public bool IsLatest
    {
        get => isLatest;
        internal set
        {
            if (!SetProperty(ref isLatest, value)) return;
            OnPropertyChanged(nameof(TooltipText));
            OnPropertyChanged(nameof(SegmentStatusText));
        }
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

    public string SegmentStatusText => IsLatest
        ? Loc.T("Chat.Activity.Latest") + (IsSelected ? $" · {Loc.T("Chat.Activity.CurrentItem")}" : string.Empty)
        : IsSelected
        ? (string.IsNullOrEmpty(MarkerBadgeText) ? Loc.T("Chat.Activity.CurrentItem") : $"{Loc.T("Chat.Activity.CurrentItem")} · {MarkerBadgeText}")
        : (MarkerBadgeText ?? string.Empty);

    public string PreviewText => Message is not null
        ? (!string.IsNullOrWhiteSpace(Message.BodyLine) ? Message.BodyLine : Message.ListAttachmentText ?? Loc.T("Chat.0063"))
        : Card?.Title ?? string.Empty;

    public string TooltipText
    {
        get
        {
            var header = $"#{Number} · {TimeText}";
            if (HasRecipients) header += $" · {RecipientText}";
            if (IsLatest) header += $" · {Loc.T("Chat.Activity.Latest")}";
            if (!string.IsNullOrEmpty(MarkerBadgeText)) header += $" · {MarkerBadgeText}";
            var preview = PreviewText;
            if (preview.Length > 48)
                preview = preview[..(char.IsHighSurrogate(preview[47]) ? 47 : 48)] + "…";
            return string.IsNullOrEmpty(preview) ? header : $"{header}\n{preview}";
        }
    }

    public string AccessibleName => $"{Number}，{TimeText}"
        + (HasRecipients ? $"，{RecipientText}" : string.Empty)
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
    private readonly record struct MemberStatusSessionKey(
        Guid? MembershipId,
        Guid? ConnectorId,
        Guid? BranchId,
        long WorkspaceGeneration,
        Guid? WorkspaceRequestId);

    private readonly GroupViewModel group;
    private readonly bool isMemberStatusBar;
    private MemberViewModel member;
    private MemberStatusSessionKey trackedSessionKey;
    private string? lastWorkSessionKey;
    private bool sawSessionReady;
    private bool isIdleStatus;
    private long? retainedCompactionCount;
    private ChatRuntimeViewModel? retainedRuntime;
    private ChatRuntimeViewModel? ignoredLiveRuntime;
    private ReceiverHistoricalRuntime? retainedHistoricalRuntimeSource;
    private ChatRuntimeViewModel? retainedHistoricalRuntimeView;
    private ReceiverHistoricalRuntime? ignoredHistoricalRuntime;
    private string? lastActiveRoundActionId;
    private Guid? lastActiveExecutionId;
    private readonly List<MessageItemViewModel> messages = [];
    private IReadOnlyList<InteractionCardViewModel> historyCards = [];
    private readonly List<TimelineActivityView> attributedTimelineActivities = [];
    private readonly List<BackgroundTaskItemViewModel> subagentTasks = [];
    private readonly List<BackgroundTaskItemViewModel> backgroundCommandTasks = [];
    private readonly ObservableCollection<BubbleHistoryEntryViewModel> historyEntries = [];
    private readonly ObservableCollection<InteractionCardViewModel> pendingInteractions = [];
    private readonly ObservableCollection<BackgroundTaskItemViewModel> backgroundTasks = [];
    private readonly ObservableCollection<BackgroundTaskItemViewModel> subagentItems = [];
    private readonly ObservableCollection<PlanSegmentItem> planSegments = [];
    private readonly ObservableCollection<BubblePlanStepItem> detailPlanEntries = [];
    private readonly ObservableCollection<BubbleOperationItem> detailRecentOperations = [];
    private readonly ObservableCollection<BubbleUsageSampleItem> recordedUsageSamples = [];

    private readonly LocalCommand previousMessageCommand;
    private readonly LocalCommand nextMessageCommand;
    private readonly LocalCommand jumpToLatestCommand;
    private readonly LocalCommand previousPendingCommand;
    private readonly LocalCommand nextPendingCommand;
    private readonly LocalCommand togglePendingDetailsCommand;
    private readonly LocalCommand toggleTurnCommand;

    private ActivityRowViewModel? activityRow;
    private WorkPlanViewModel? plan;
    private WorkPlanViewModel? frozenHistoricalPlan;
    private DateTimeOffset? deferredAtReport;
    private ChatActivitySnapshotView? durableSnapshot;
    private bool isHistoricalSnapshot;
    private string lastAuthorName;
    private bool hasPlanEntriesNotRecorded;
    private string? planFractionText;
    private bool hasPlanProgress;
    private string? stepBadge;
    private string? stepShortBadge;
    private string? stepText;
    private BubbleHistoryEntryViewModel? currentEntry;
    private BubbleHistoryEntryViewModel? latestEntry;
    private TimelineActivityView? latestTimelineActivity;
    private int selectedIndex = -1;
    private Guid? historyRoot;
    private ReceiverOutcome? recordedOutcome;
    private bool isViewingCurrentRound = true;
    private int newMessagesWhileBrowsing;
    private int activePendingIndex = -1;
    private bool isPendingDetailsExpanded;
    private Guid? anchorRootMessageId;
    private Guid? triggerMessageId;
    private Guid? unloadedAnchorMessageId;
    private string? actionId;
    private int realToolCount;
    private int commandToolCount;
    private int readToolCount;
    private int editToolCount;
    private int otherToolCount;
    private int realBackgroundCommandCount;
    private string processSummaryText = string.Empty;
    private string? lastPublishedElapsedText;

    public FriendActivityBubbleViewModel(GroupViewModel group, MemberViewModel member, string memberKey, string? bubbleKey = null, bool isMemberStatusBar = false)
    {
        this.group = group;
        this.isMemberStatusBar = isMemberStatusBar;
        this.member = member;
        lastAuthorName = member.Name;
        MemberKey = memberKey;
        BubbleKey = string.IsNullOrEmpty(bubbleKey) ? memberKey : bubbleKey;
        if (isMemberStatusBar)
        {
            trackedSessionKey = SessionKeyOf(group, member);
            SyncSessionMetrics(workSessionKey: null, notify: false);
        }

        previousMessageCommand = new LocalCommand(GoPreviousMessage, () => CanGoPrevious);
        nextMessageCommand = new LocalCommand(GoNextMessage, () => CanGoNext);
        jumpToLatestCommand = new LocalCommand(JumpToLatest, () => !IsViewingLatest);
        previousPendingCommand = new LocalCommand(GoPreviousPending, () => CanGoPrevPending);
        nextPendingCommand = new LocalCommand(GoNextPending, () => CanGoNextPending);
        togglePendingDetailsCommand = new LocalCommand(() => IsPendingDetailsExpanded = !IsPendingDetailsExpanded);
        toggleTurnCommand = new LocalCommand(
            () =>
            {
                if (!isHistoricalSnapshot && activityRow is { } row) _ = group.Activity.ToggleTurnAsync(row);
            },
            () => !isHistoricalSnapshot && activityRow is { HasTurn: true, TurnEnabled: true });

        PropertyChangedEventManager.AddHandler(member, OnMemberChanged, string.Empty);
        ObserveLanguage<FriendActivityBubbleViewModel>(static self =>
        {
            self.RebuildProcessSummary();
            self.RaiseAllDisplayProperties();
        });
    }

    public GroupViewModel Group => group;
    public MemberViewModel Member => member;

    internal void RebindMember(MemberViewModel next)
    {
        if (ReferenceEquals(member, next)) return;
        PropertyChangedEventManager.RemoveHandler(member, OnMemberChanged, string.Empty);
        member = next;
        lastAuthorName = next.Name;
        PropertyChangedEventManager.AddHandler(next, OnMemberChanged, string.Empty);
        if (isMemberStatusBar) SyncSessionMetrics(workSessionKey: null, notify: false);
        OnPropertyChanged(nameof(Member));
        OnPropertyChanged(nameof(AgentId));
        OnPropertyChanged(nameof(AuthorName));
        RaiseAllDisplayProperties();
    }
    public string MemberKey { get; }
    public string BubbleKey { get; }
    /// <summary>Stable creation order inside the projection; keeps same-anchor bubbles from swapping.</summary>
    internal long StableOrder { get; set; }
    internal DateTimeOffset? RoundStartedAt { get; set; }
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
        internal set
        {
            if (SetProperty(ref anchorRootMessageId, value))
                RaiseLocateTargetProperties();
        }
    }

    public Guid? TriggerMessageId
    {
        get => triggerMessageId;
        internal set
        {
            if (SetProperty(ref triggerMessageId, value))
                RaiseLocateTargetProperties();
        }
    }

    public Guid? UnloadedAnchorMessageId
    {
        get => unloadedAnchorMessageId;
        internal set
        {
            if (SetProperty(ref unloadedAnchorMessageId, value))
            {
                OnPropertyChanged(nameof(HasUnloadedAnchor));
                RaiseLocateTargetProperties();
            }
        }
    }

    private void RaiseLocateTargetProperties()
    {
        OnPropertyChanged(nameof(LocateMessageTargetId));
        OnPropertyChanged(nameof(CanLocateInChat));
        OnPropertyChanged(nameof(ShowInlineLocateAction));
    }

    public string? ActionId
    {
        get => actionId;
        internal set => SetProperty(ref actionId, value);
    }

    public bool IsAnchoredToRoot => AnchorRootMessageId is not null;
    public bool HasUnloadedAnchor => AnchorRootMessageId is null && UnloadedAnchorMessageId is not null;
    public string UnloadedAnchorText => Loc.T("Chat.Activity.UnloadedAnchor");
    public string UnloadedAnchorTip => Loc.T("Chat.Activity.UnloadedAnchorTip");
    public ChatActivitySnapshotView? DurableSnapshot => durableSnapshot;
    public MessageItemViewModel? LatestMessage => messages.Count > 0 ? messages[^1] : null;
    public IReadOnlyList<MessageItemViewModel> CurrentRoundMessages => messages;
    public bool HasCurrentRoundMessages => messages.Count > 0;

    // Only the round's default message can occupy a row on behalf of the activity.
    // Browsing another entry changes the body without changing ownership of any row.
    internal MessageItemViewModel? HostedMessage => latestEntry?.Message;

    // In-bubble history entries & arbitrary-index navigation.
    public ObservableCollection<BubbleHistoryEntryViewModel> HistoryEntries => historyEntries;
    public BubbleHistoryEntryViewModel? CurrentEntry => currentEntry;
    public IReadOnlyList<MessageItemViewModel> Messages => messages;

    // Manual history selection takes precedence over the latest message of the round.
    private BubbleHistoryEntryViewModel? DisplayEntry => isViewingCurrentRound ? latestEntry : currentEntry;
    public MessageItemViewModel? CurrentMessage => DisplayEntry?.Message;
    public InteractionCardViewModel? CurrentHistoryCard => currentEntry?.Card;
    public bool HasCurrentMessage => CurrentMessage is not null;
    public bool HasCurrentHistoryCard => currentEntry?.Card is not null;
    public bool HasCurrentContent => HasCurrentMessage || HasCurrentHistoryCard;
    public bool CurrentRepliesToMe => DisplayEntry?.RepliesToMe == true;
    public int SelectedIndex => selectedIndex;
    public int TotalEntryCount => historyEntries.Count;
    public int TotalMessageCount => messages.Count;
    public bool HasMultipleMessages => historyEntries.Count > 1;
    public bool ShowsHistoryNavigation => historyEntries.Count > 0;
    public bool IsViewingLatest => isViewingCurrentRound;
    public bool IsBrowsingHistory => !isViewingCurrentRound && selectedIndex >= 0 && selectedIndex < historyEntries.Count;
    public bool CanGoPrevious => isViewingCurrentRound ? historyEntries.Count > 0 : selectedIndex > 0;
    public bool CanGoNext => IsBrowsingHistory;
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

    private bool HasBubbleSurfaceWithoutFooter => ShowsBodyArea || HasWorkspaceWarning || IsWorking || !HasPendingInteractions;

    /// <summary>False when this bubble only hosts a pending approval row with no message/card, active status, plan, or footer.</summary>
    public bool HasBubbleSurface => HasBubbleSurfaceWithoutFooter || HasFooter;

    // Header & status (strictly truthful: historical snapshots never borrow live turn status or live runtime).
    public string? ConnectorOrModelText =>
        !string.IsNullOrWhiteSpace(CurrentMessage?.AuthorConnectorName) ? CurrentMessage!.AuthorConnectorName
        : (!isHistoricalSnapshot && Member.ChatRuntime is { } runtime && (runtime.Snapshot.Model.DisplayName ?? runtime.Snapshot.Model.Id) is { Length: > 0 })
            ? runtime.ModelName
            : (isHistoricalSnapshot && durableSnapshot?.Usage.FirstOrDefault()?.Model?.ModelId is { Length: > 0 } snapModel)
                ? snapModel
                : null;
    public string? DisplayTimeText => DisplayEntry?.TimeText
        ?? (durableSnapshot?.LastOutcome?.At ?? durableSnapshot?.ObservedAt ?? durableSnapshot?.FirstStartedAt)?.ToLocalTime().ToString("HH:mm");
    public string? HistoricalOutcomeText => ResolveHistoricalOutcomeText(durableSnapshot, recordedOutcome);
    public bool HasActivitySnapshot => isHistoricalSnapshot && (durableSnapshot is not null
        || !string.IsNullOrEmpty(ActionId) || frozenHistoricalPlan is not null || HasTools || backgroundTasks.Count > 0);
    public bool ShowsBodyArea => HasCurrentContent || EmptyBodyFallbackText is not null;
    public string? SnapshotStatus => HasActivitySnapshot ? SnapshotTip : null;
    public string SnapshotTip => HistoricalOutcomeText ?? Loc.T("Chat.Activity.SnapshotLabel");
    public bool HasHistoricalOutcome => isHistoricalSnapshot && !string.IsNullOrEmpty(HistoricalOutcomeText);
    public string? EmptyBodyFallbackText => HasCurrentContent || HasCurrentRoundMessages ? null
        : SingleLineSummary(activityRow?.ActivityText) ?? SingleLineSummary(activityRow?.StepText)
          ?? LatestRecordedActivityText();

    private string? LatestRecordedActivityText()
    {
        var latestTime = DateTimeOffset.MinValue;
        string? text = null;
        if (latestTimelineActivity is { } timeline)
        {
            latestTime = timeline.StartedAt == default ? timeline.ObservedAt : timeline.StartedAt;
            text = string.IsNullOrWhiteSpace(timeline.Summary) ? ChatListActivityRowViewModel.KindLabelFor(timeline) : timeline.Summary;
        }
        if (detailRecentOperations.LastOrDefault() is { } operation && operation.SortAt > latestTime)
        {
            latestTime = operation.SortAt;
            text = operation.Title;
        }
        if (backgroundTasks.MaxBy(task => task.Row.Source.Task.StartedAt) is { } background
            && background.Row.Source.Task.StartedAt >= latestTime)
            text = background.Title;
        return SingleLineSummary(text);
    }
    public bool HasRunningBackgroundTasks => backgroundTasks.Any(task => task.IsLiveRunning);
    public bool IsHistoricalBackgroundRunning => isHistoricalSnapshot && HasRunningBackgroundTasks;
    public string Status => isHistoricalSnapshot
        ? (HasPendingInteractions ? "waiting" : HasRunningBackgroundTasks ? "working" : "snapshot")
        : (activityRow?.Status ?? "idle");
    public bool IsIdleStatus => isIdleStatus;
    public bool IsWorking => !isHistoricalSnapshot && !isIdleStatus && activityRow?.IsWorking == true;
    public bool IsWaiting => (!isHistoricalSnapshot && !isIdleStatus && Status is "waiting" or "retrying") || HasPendingInteractions;
    public bool IsPaused => !isHistoricalSnapshot && !isIdleStatus && Status is "paused";
    public bool IsBlocked => !isHistoricalSnapshot && !isIdleStatus && (Status is "blocked" or "unavailable" || HasWorkspaceWarning);
    public bool HasLiveStatus => IsWorking || IsWaiting || IsPaused || IsBlocked || IsHistoricalBackgroundRunning;
    public string? LiveStatusText =>
        !isHistoricalSnapshot && HasWorkspaceWarning ? WorkspaceFailure!.ShortStatusText
        : HasPendingInteractions ? Loc.T("Member.0059")
        : TurnAction == "stopping" ? Loc.T("Member.0066")
        : TurnAction == "resume" ? Loc.T("Member.0063")
        : TurnAction == "resuming" ? Loc.T("Chat.0087")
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
    private ReceiverHistoricalRuntime? EffectiveHistoricalRuntime
    {
        get
        {
            var history = Member.HistoricalRuntime;
            if (history is null || ReferenceEquals(history, ignoredHistoricalRuntime)) return null;
            if (member.Receiver.IsStopped) return null;
            if (trackedSessionKey.WorkspaceGeneration > 0 && history.Generation > 0
                && history.Generation != trackedSessionKey.WorkspaceGeneration)
                return null;
            return history;
        }
    }

    private ChatRuntimeViewModel? HistoricalRuntimeView
    {
        get
        {
            if (EffectiveHistoricalRuntime is not { } history)
            {
                retainedHistoricalRuntimeSource = null;
                retainedHistoricalRuntimeView = null;
                return null;
            }
            if (retainedHistoricalRuntimeView is null || !ReferenceEquals(retainedHistoricalRuntimeSource, history))
            {
                retainedHistoricalRuntimeSource = history;
                retainedHistoricalRuntimeView = new ChatRuntimeViewModel(history);
            }
            return retainedHistoricalRuntimeView;
        }
    }

    private ChatRuntimeViewModel? EffectiveMemberChatRuntime
    {
        get
        {
            var live = Member.ChatRuntime;
            if (live is null) return null;
            if (isMemberStatusBar)
            {
                if (member.Receiver.IsStopped || ReferenceEquals(live, ignoredLiveRuntime)) return null;
                if (member.Workspace is { Generation: > 0 } ws
                    && member.Receiver.Workspace is { Generation: > 0 } rws
                    && ws.Generation != rws.Generation)
                    return null;
            }
            return live;
        }
    }

    private ChatRuntimeViewModel? EffectiveLiveRuntime => isHistoricalSnapshot ? null
        : isMemberStatusBar
            ? (member.Receiver.IsStopped ? null
                : isIdleStatus
                    ? EffectiveMemberChatRuntime ?? retainedRuntime ?? HistoricalRuntimeView
                    : EffectiveMemberChatRuntime)
        : Member.ChatRuntime;

    public bool HasLiveContext => EffectiveLiveRuntime is { HasContext: true };
    public double LiveContextRingValue => EffectiveLiveRuntime is { } rt ? rt.ContextRingValue : double.NaN;
    public string? LiveContextText => HasLiveContext ? EffectiveLiveRuntime!.ChatContextText : null;
    public string? LiveContextDetail => HasLiveContext ? EffectiveLiveRuntime!.ChatContextDetail : null;
    public string? LiveContextAccessibleText => HasLiveContext ? EffectiveLiveRuntime!.ContextAccessibleText : null;
    /// <summary>缓存命中率（2026-12-13 Exia：“给会话活动气泡的第二行状态栏增加一个缓存命中率，位于上下文图标右边”）。</summary>
    public bool HasLiveCacheHit => EffectiveLiveRuntime is { HasCacheHitBar: true };
    public string? LiveCacheHitText => HasLiveCacheHit ? EffectiveLiveRuntime!.ChatCacheHitText : null;
    public string? LiveCacheHitLabel => HasLiveCacheHit ? EffectiveLiveRuntime!.CacheHitLabel : null;
    public string? LiveCacheHitDetail => HasLiveCacheHit ? EffectiveLiveRuntime!.CacheHitBarTip : null;
    public string? LiveCacheHitAccessibleText => HasLiveCacheHit ? EffectiveLiveRuntime!.ChatCacheHitAccessibleText : null;
    public bool HasLiveThroughput => EffectiveLiveRuntime is { HasThroughputValue: true };
    public string? LiveThroughputText => HasLiveThroughput ? EffectiveLiveRuntime!.PillThroughputValueText : null;
    public string? LiveThroughputLine => HasLiveThroughput ? EffectiveLiveRuntime!.ThroughputLine : null;
    public string? LiveThroughputDetail => HasLiveThroughput ? EffectiveLiveRuntime!.ThroughputDetail : null;
    public bool ShowsSpeedMetric => HasModelSpeed || HasLiveThroughput;
    public string? LiveThroughputToolTip => !HasLiveThroughput ? ModelSpeedName
        : (HasModelSpeed ? $"{ModelSpeedName} · " : string.Empty) + $"{LiveThroughputLine}\n{LiveThroughputDetail}";
    public bool HasModelSpeed => !isHistoricalSnapshot && activityRow?.HasModelSpeed == true;
    public string ModelSpeedIcon => HasModelSpeed ? activityRow!.ModelSpeedIcon : "Speedometer";
    public string? ModelSpeedName => HasModelSpeed ? activityRow?.ModelSpeedName : null;
    public bool IsSwitchingModel => !isHistoricalSnapshot && activityRow?.IsSwitchingModel == true;
    public bool HasPendingModelSwitch => !isHistoricalSnapshot && activityRow?.HasPendingModelSwitch == true;
    public string? PendingModelSwitchTip => HasPendingModelSwitch ? activityRow?.PendingModelSwitchTip : null;
    public bool ShowsContextRing => !isHistoricalSnapshot && (HasLiveContext || IsSwitchingModel);
    public bool HasRuntimeMetrics => HasLiveContext || HasLiveCacheHit || HasLiveThroughput || HasModelSpeed || HasPendingModelSwitch;

    // ---- 快照气泡的数值展示：沿用活动气泡的徽标样式，数值只来自这一轮自己的记录，绝不借用当前运行时 ----

    private ReceiverRuntimeContext? snapshotContextSource;
    private ChatRuntimeViewModel? snapshotContextView;

    /// <summary>快照的上下文占用（契约 <see cref="ChatActivitySnapshotView.Context"/>）；Hub 没有持久化时为空。</summary>
    private ChatRuntimeViewModel? SnapshotContext
    {
        get
        {
            var context = isHistoricalSnapshot ? durableSnapshot?.Context : null;
            if (context is null)
            {
                snapshotContextSource = null;
                snapshotContextView = null;
                return null;
            }

            if (snapshotContextView is null || !ReferenceEquals(snapshotContextSource, context))
            {
                snapshotContextSource = context;
                snapshotContextView = new ChatRuntimeViewModel(
                    new ReceiverRuntime { Context = context, ObservedAt = durableSnapshot?.ObservedAt ?? DateTimeOffset.UtcNow },
                    isLive: false);
            }

            return snapshotContextView;
        }
    }

    public bool HasSnapshotContext => SnapshotContext is { HasContext: true };
    public string? SnapshotContextText => SnapshotContext is { HasContext: true } view ? view.ChatContextText : null;
    public string? SnapshotContextDetail => SnapshotContext is { HasContext: true } view ? view.ChatContextDetail : null;
    public string? SnapshotContextAccessibleText => SnapshotContext is { HasContext: true } view ? view.ContextAccessibleText : null;

    /// <summary>
    /// 这一轮的缓存命中率：只累计该轮用量样本里同一条记录内有效配对的 input / cached_input，
    /// 口径与活动气泡一致（coverage=self、input &gt; 0、0 ≤ cached ≤ input，cache write 不计入）；
    /// 没有任何有效配对就是未知，不画成 0%。
    /// </summary>
    private (decimal Percent, bool Approximate, long Cached, long Input, int Paired, int Total)? SnapshotCacheHit
    {
        get
        {
            if (!isHistoricalSnapshot || durableSnapshot is not { Usage.Count: > 0 } snapshot) return null;
            long cached = 0;
            long input = 0;
            var paired = 0;
            var approximate = false;
            foreach (var sample in snapshot.Usage)
            {
                var usage = sample.Usage;
                if (usage is null || usage.Coverage != "self") continue;
                if (usage.CachedInputTokens.Quality is not (MetricQuality.Reported or MetricQuality.Estimated)) continue;
                if (usage.InputTokens.Quality is not (MetricQuality.Reported or MetricQuality.Estimated)) continue;
                if (usage.CachedInputTokens.Value is not { } sampleCached || usage.InputTokens.Value is not { } sampleInput) continue;
                if (sampleInput <= 0 || sampleCached < 0 || sampleCached > sampleInput) continue;

                cached += sampleCached;
                input += sampleInput;
                paired++;
                approximate |= usage.CachedInputTokens.Quality == MetricQuality.Estimated
                    || usage.InputTokens.Quality == MetricQuality.Estimated;
            }

            if (paired == 0 || input <= 0) return null;
            var percent = Math.Round(cached * 100m / input, 1, MidpointRounding.AwayFromZero);
            if (percent >= 100m) percent = cached == input ? 100m : 99.9m;
            return (percent, approximate, cached, input, paired, snapshot.Usage.Count);
        }
    }

    public bool HasSnapshotCacheHit => SnapshotCacheHit is not null;
    public string? SnapshotCacheHitText => SnapshotCacheHit is { } hit
        ? (hit.Approximate ? Loc.T("Usage.0252") : string.Empty) + hit.Percent.ToString("0.0", CultureInfo.InvariantCulture) + "%"
        : null;
    public string? SnapshotCacheHitLabel => Loc.T("Member.0166");
    public string? SnapshotCacheHitDetail
    {
        get
        {
            if (SnapshotCacheHit is not { } hit) return null;
            var lines = new List<string>(4)
            {
                Loc.F("Usage.CacheHit.TooltipTokensLine", MetricText.Readable(hit.Cached), MetricText.Readable(hit.Input)),
                Loc.F("Usage.CacheHit.TooltipSamplesLine",
                    hit.Paired.ToString("N0", CultureInfo.InvariantCulture), hit.Total.ToString("N0", CultureInfo.InvariantCulture))
            };

            // UsageHasMore 表示样本被截断：命中率只覆盖已展示的样本，浮窗里要写明（2026-12-13 龙娘）。
            if (durableSnapshot?.UsageHasMore == true)
                lines.Add(Loc.F("Chat.Activity.CacheHitShownSamplesOnly", hit.Total.ToString("N0", CultureInfo.InvariantCulture)));
            lines.Add(Loc.T("Usage.CacheHit.TooltipRuleNote"));
            return string.Join("\n", lines);
        }
    }
    public string? SnapshotCacheHitAccessibleText => SnapshotCacheHit is { } hit ? $"{SnapshotCacheHitLabel} {SnapshotCacheHitText}" : null;

    // Turn control (real Stop / Resume ONLY on live bubble — historical snapshots and idle status bars NEVER point Stop at a new round!).
    public bool HasTurn => !isHistoricalSnapshot && !isIdleStatus && activityRow?.HasTurn == true;
    public string? TurnAction => isHistoricalSnapshot || isIdleStatus ? null : activityRow?.TurnAction;
    public bool TurnEnabled => !isHistoricalSnapshot && !isIdleStatus && activityRow?.TurnEnabled == true;
    public string TurnTip => isHistoricalSnapshot || isIdleStatus ? string.Empty : activityRow?.TurnTip ?? string.Empty;
    public ICommand ToggleTurnCommand => toggleTurnCommand;

    // Workspace failure recovery (live bubble only).
    public WorkspaceFailureRow? WorkspaceFailure => isHistoricalSnapshot ? null : activityRow?.WorkspaceFailure;
    public bool HasWorkspaceWarning => !isHistoricalSnapshot && activityRow?.HasWorkspaceWarning == true;
    public bool HasWorkspaceSelectionRequired => !isHistoricalSnapshot && activityRow?.HasWorkspaceSelectionRequired == true;

    // Evidence-backed process / plan / activity / background / recorded completed-turn usage summary.
    public ActivityRowViewModel? ActivityRow => isHistoricalSnapshot || isIdleStatus ? null : activityRow;
    public WorkPlanViewModel? Plan => isHistoricalSnapshot ? frozenHistoricalPlan : plan;
    public ObservableCollection<BackgroundTaskItemViewModel> BackgroundTasks => backgroundTasks;
    public IReadOnlyList<BackgroundTaskItemViewModel> SubagentTasks => subagentTasks;
    public IReadOnlyList<BackgroundTaskItemViewModel> BackgroundCommandTasks => backgroundCommandTasks;
    public IReadOnlyList<TimelineActivityView> AttributedTimelineActivities => attributedTimelineActivities;
    public ObservableCollection<PlanSegmentItem> PlanSegments => planSegments;
    public ObservableCollection<BubblePlanStepItem> DetailPlanEntries => detailPlanEntries;
    public ObservableCollection<BubbleOperationItem> DetailRecentOperations => detailRecentOperations;
    public ObservableCollection<BubbleUsageSampleItem> RecordedUsageSamples => recordedUsageSamples;

    internal IEnumerable<WorkItemViewModel> FrozenTools() => frozenHistoricalPlan is { } frozen
        ? frozen.Entries.SelectMany(step => step.Items).Concat(frozen.UnplannedActivity?.Items ?? [])
            .Where(item => !item.IsThought).DistinctBy(item => item.Id)
        : [];

    public int RealToolCount => realToolCount;
    public int CommandToolCount => commandToolCount;
    public int ReadToolCount => readToolCount;
    public int EditToolCount => editToolCount;
    public int OtherToolCount => otherToolCount;
    public bool HasCommandToolCount => commandToolCount > 0;
    public bool HasReadToolCount => readToolCount > 0;
    public bool HasEditToolCount => editToolCount > 0;
    public bool HasOtherToolCount => otherToolCount > 0;
    public bool HasSplitToolCounts => HasCommandToolCount || HasReadToolCount || HasEditToolCount;
    public int RealSubagentCount => subagentTasks.Count;
    public ObservableCollection<BackgroundTaskItemViewModel> SubagentItems => subagentItems;
    public bool ShowsInlineSubagents => !isIdleStatus && subagentItems.Count > 0;

    // Session total: member-card status bar retains the last reported value within the same session
    // across idle and unknown-count next turns, distinguishing explicit 0 from unknown (null).
    public long? CompactionCount => isHistoricalSnapshot
        ? durableSnapshot?.Context?.CompactionCount
        : isMemberStatusBar
            ? (member.Receiver.IsStopped
                ? null
                : EffectiveMemberChatRuntime?.Runtime.Context?.CompactionCount
                    ?? retainedCompactionCount
                    ?? EffectiveHistoricalRuntime?.Runtime.Context?.CompactionCount)
            : ActionId is not null && ActionId == Member.Receiver.ActiveTurn?.ActionId
                ? Member.ChatRuntime?.Runtime.Context?.CompactionCount
                : null;
    public bool HasCompactionCount => CompactionCount.HasValue;
    public string? CompactionToolTip => CompactionCount is { } count
        ? Loc.F("Member.0189", Loc.F("Member.0482", count)) : null;

    public bool HasLeftMetrics => HasSubagents || HasTools || HasCompactionCount || HasPendingInteractions;
    public bool HasRightMetrics => HasLiveContext || HasLiveCacheHit || ShowsSpeedMetric;
    public bool ShowMetricsDivider => HasLeftMetrics && HasRightMetrics;
    public bool HasStatusBarMetrics => HasLeftMetrics || HasRightMetrics || HasPendingModelSwitch || ShowsInlineSubagents;
    public int RealBackgroundCommandCount => realBackgroundCommandCount;
    public bool HasTools => realToolCount > 0;
    public bool HasSubagents => RealSubagentCount > 0;
    public bool HasBackgroundCommands => realBackgroundCommandCount > 0;
    public string ToolsAccessibleName => HasTools ? Loc.F("Chat.Activity.ToolsCount", realToolCount) : string.Empty;
    public string? ToolsToolTip => HasTools ? Loc.F("Chat.Activity.ToolsTip", realToolCount) : null;
    public string SubagentsAccessibleName => HasSubagents ? Loc.F("Chat.Activity.SubagentsCount", RealSubagentCount) : string.Empty;
    public string? SubagentsToolTip => HasSubagents ? Loc.F("Chat.Activity.SubagentsTip", RealSubagentCount) : null;
    public string BackgroundAccessibleName => HasBackgroundCommands ? Loc.F("Chat.Activity.BackgroundCount", realBackgroundCommandCount) : string.Empty;
    public string? BackgroundToolTip => HasBackgroundCommands ? Loc.F("Chat.Activity.BackgroundTip", realBackgroundCommandCount) : null;
    public bool HasPlanProgress => hasPlanProgress;
    public bool HasPlanEntriesNotRecorded => hasPlanEntriesNotRecorded;
    public string? PlanFractionText => planFractionText;
    public string? StepBadge => stepBadge;
    public string? StepShortBadge => stepShortBadge ?? stepBadge;
    public bool HasStep => !string.IsNullOrEmpty(stepBadge);
    public string? StepName => stepText;
    public bool IsStepSummary => HasStep && !string.IsNullOrEmpty(stepText)
        && activityRow is { HasWorkspaceWarning: false, HasActivity: false } && stepText == activityRow.InlineText;
    public string? StepTip => HasStep
        ? Loc.T("Chat.0098") + (string.IsNullOrWhiteSpace(stepText) ? string.Empty : $"\n{stepText}")
        : null;
    public string? StepAccessibleName => HasStep
        ? Loc.F("Chat.0675", stepBadge!) + (string.IsNullOrWhiteSpace(stepText) ? string.Empty : $" · {stepText}")
        : null;
    public string? CurrentActivityText => isHistoricalSnapshot ? null : SingleLineSummary(activityRow?.InlineText);
    public bool CurrentActivityIsCode => !isHistoricalSnapshot && activityRow?.InlineIsCode == true;
    // Completed turns are individual samples, not additive session totals.
    private ChatActivityUsageView? LastRecordedTurn => isHistoricalSnapshot
        ? durableSnapshot?.Usage.MaxBy(sample => sample.OccurredAt ?? sample.ObservedAt) : null;
    public string? RecordedSpeed => FormatThroughputCompact(LastRecordedTurn?.OutputThroughput);
    public string? ElapsedText => isHistoricalSnapshot
        ? LastRecordedTurn?.TurnDurationMs is long ms && ms > 0 ? WorkText.Duration(TimeSpan.FromMilliseconds(ms)) : null
        : !isIdleStatus && activityRow is { IsWorking: true, HasElapsed: true } ? activityRow.ElapsedText : null;
    public string ElapsedTip => Loc.T(isHistoricalSnapshot ? "Chat.Activity.LastDuration" : "Chat.Activity.Elapsed");
    public bool HasElapsed => !string.IsNullOrEmpty(ElapsedText);
    public bool HasRecordedUsage => recordedUsageSamples.Count > 0;
    public bool UsageHasMore => durableSnapshot?.UsageHasMore == true;
    public string RecordedUsageCountText => recordedUsageSamples.Count.ToString(CultureInfo.CurrentCulture) + (UsageHasMore ? "+" : string.Empty);
    public string? RecordedUsageSummaryText => !HasRecordedUsage
        ? null
        : UsageHasMore
            ? Loc.F("Chat.Activity.RecordedUsageTruncated", recordedUsageSamples.Count)
            : Loc.F("Chat.Activity.RecordedUsageCount", recordedUsageSamples.Count);
    public string? RecordedUsageMoreHint => UsageHasMore
        ? Loc.F("Chat.Activity.RecordedUsageMoreHint", recordedUsageSamples.Count)
        : null;
    public string? RecordedUsageToolTip
    {
        get
        {
            if (!HasRecordedUsage) return null;
            var lines = new List<string>(recordedUsageSamples.Count + 2)
            {
                Loc.T("Chat.Activity.RecordedUsageHeading")
            };
            foreach (var sample in recordedUsageSamples)
            {
                var line = $"{sample.HeaderText} · {sample.DetailText}";
                if (!string.IsNullOrEmpty(sample.CostText)) line += $" · {sample.CostText}";
                lines.Add(line);
            }
            if (!string.IsNullOrEmpty(RecordedUsageMoreHint))
                lines.Add(RecordedUsageMoreHint!);
            return string.Join("\n", lines);
        }
    }
    private bool HasProcessSummaryWithoutElapsed =>
        HasTools || HasSubagents || HasBackgroundCommands || HasPlanProgress
        || !string.IsNullOrEmpty(CurrentActivityText);

    private bool HasFooterWithoutElapsed =>
        HasActivitySnapshot || HasStep || HasTurn || HasUnloadedAnchor || ShowsHistoryNavigation || HasCurrentHistoryCard
        || (!HasPendingInteractions && HasLiveStatus) || HasTools || HasSubagents || HasBackgroundCommands
        || HasRuntimeMetrics || HasRecordedUsage;

    public string ProcessSummaryText => processSummaryText;
    public bool HasProcessSummary => HasProcessSummaryWithoutElapsed || HasElapsed;
    public bool HasFooter => HasFooterWithoutElapsed || HasElapsed;
    private static Guid? ValidMessageId(Guid? id) => id is { } value && value != Guid.Empty ? value : null;

    /// <summary>
    /// Target message in the conversation stream to locate from this bubble:
    /// triggering source message, loaded anchor, unloaded anchor, or direct replied-to message.
    /// </summary>
    public Guid? LocateMessageTargetId =>
        ValidMessageId(TriggerMessageId)
        ?? ValidMessageId(AnchorRootMessageId)
        ?? ValidMessageId(UnloadedAnchorMessageId)
        ?? ValidMessageId(CurrentMessage?.QuoteJumpTargetId);

    public bool CanLocateInChat => LocateMessageTargetId is not null;
    public bool ShowInlineLocateAction => HasCurrentMessage && CanLocateInChat;
    public bool CanViewInList => BuildListNavigationTarget().HasStableIdentity;
    public bool ShowInlineListAction => HasCurrentMessage && !HasFooter && CanViewInList;
    public string? CurrentTaskTitle => !isHistoricalSnapshot ? Plan?.CurrentTask?.Title : frozenHistoricalPlan?.CurrentTask?.Title;
    public bool HasCurrentTaskTitle => !string.IsNullOrWhiteSpace(CurrentTaskTitle);

    public override bool CanReply => CurrentMessage?.CanReply == true;

    public override string AccessibleText
    {
        get
        {
            var parts = new List<string> { AuthorName };
            if (HasActivitySnapshot) parts.Add(Loc.T("Chat.Activity.SnapshotLabel"));
            if (!string.IsNullOrEmpty(SnapshotStatus)) parts.Add(SnapshotStatus);
            if (!string.IsNullOrEmpty(LiveStatusText)) parts.Add(LiveStatusText);
            if (HasPendingInteractions) parts.Add(Loc.F("Chat.List.PendingCount", PendingCount));
            if (ShowsHistoryNavigation) parts.Add(HistoryPositionText);
            if (CurrentMessage is { HasBody: true }) parts.Add(CurrentMessage.BodyLine);
            else if (CurrentHistoryCard is { } card) parts.Add(card.Title);
            if (!string.IsNullOrEmpty(ProcessSummaryText)) parts.Add(ProcessSummaryText);
            if (CompactionToolTip is { } compactions) parts.Add(compactions);
            if (HasLiveContext) parts.Add(LiveContextText!);
            if (HasLiveThroughput) parts.Add(LiveThroughputText!);
            return string.Join("，", parts);
        }
    }

    public ChatNavigationTarget BuildListNavigationTarget()
    {
        var entry = DisplayEntry;
        return new(
            BranchId: group.Branches?.ViewedBranchId,
            MessageId: entry?.StableMessageId,
            InteractionId: entry is null ? ActivePendingInteraction?.InteractionId : entry.StableInteractionId,
            ActivityId: attributedTimelineActivities.MaxBy(item => item.Sequence)?.ActivityId,
            SessionTaskId: durableSnapshot?.Plan?.SessionTaskId ?? Plan?.CurrentTask?.TaskId,
            AgentId: Member.AgentId);
    }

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
        isViewingCurrentRound = false;
        selectedIndex = index;
        currentEntry = historyEntries[index];
        PublishSelection();
    }

    internal void UpdateState(
        IReadOnlyList<MessageItemViewModel> roundMessages,
        IReadOnlyList<InteractionCardViewModel> roundHistoryCards,
        IReadOnlyList<InteractionCardViewModel> nextPending,
        ActivityRowViewModel? nextActivityRow,
        WorkPlanViewModel? nextPlan,
        IReadOnlyList<BackgroundTaskItemViewModel> nextBackgroundTasks,
        bool historical,
        IReadOnlyDictionary<Guid, MessageItemViewModel> messageIndex,
        ChatActivitySnapshotView? snapshot = null,
        IReadOnlyList<TimelineActivityView>? attributedActivities = null,
        bool deferDisplayNotification = false)
    {
        var wasHistorical = isHistoricalSnapshot;
        if (historical && !wasHistorical && plan is not null && frozenHistoricalPlan is null)
            frozenHistoricalPlan = plan;

        isHistoricalSnapshot = historical;
        durableSnapshot = snapshot;
        if (historical && Member.Receiver.LastOutcome is { ActionId: not null } outcome && outcome.ActionId == ActionId)
            recordedOutcome = outcome;
        messages.Clear();
        messages.AddRange(roundMessages);
        historyCards = roundHistoryCards;
        UpdatePendingInteractions(nextPending);
        AttachActivityRow(historical ? null : nextActivityRow);
        UpdatePlanActivitiesAndUsage(historical ? frozenHistoricalPlan : nextPlan, nextBackgroundTasks, snapshot, attributedActivities);
        if (!deferDisplayNotification)
        {
            UpdateHistory(AnchorRootMessageId, null, messageIndex, null);
            PublishDisplay();
        }
    }

    // The tool list omits plan rows, which can supply the activity preview.
    internal bool HasSameToolActivity(IReadOnlyList<TimelineActivityView> incoming) =>
        latestTimelineActivity is not { Kind: "plan" } && attributedTimelineActivities.SequenceEqual(incoming);

    internal void PublishDisplay() => RaiseAllDisplayProperties();

    /// <summary>
    /// Freezes the last visible state when the bubble loses its live round before its durable
    /// snapshot has been read. Content is kept at the confirmed anchor; the next snapshot page
    /// updates this same instance through <see cref="UpdateState"/>.
    /// </summary>
    internal void RetainAsHistorical()
    {
        if (isHistoricalSnapshot) return;
        IsHistoricalSnapshot = true;
        AttachActivityRow(null);
        RaiseAllDisplayProperties();
    }

    private static MemberStatusSessionKey SessionKeyOf(GroupViewModel group, MemberViewModel member)
    {
        var branchId = group.Branches is { IsSupported: true } branches
            ? branches.ViewedBranchId
            : member.Workspace?.BranchId ?? member.Receiver.Workspace?.BranchId;
        var generation = member.Workspace?.Generation ?? member.Receiver.Workspace?.Generation ?? 0;
        var requestId = member.Workspace?.RequestId ?? member.Receiver.Workspace?.RequestId;
        return new(member.MembershipId, member.ParticipationConnectorId, branchId, generation, requestId);
    }

    private bool ResetSessionRetainedState()
    {
        var changed = retainedCompactionCount.HasValue
            || retainedRuntime is not null
            || retainedHistoricalRuntimeView is not null
            || lastActiveRoundActionId is not null
            || lastActiveExecutionId is not null;
        retainedCompactionCount = null;
        retainedRuntime = null;
        retainedHistoricalRuntimeSource = null;
        retainedHistoricalRuntimeView = null;
        lastActiveRoundActionId = null;
        lastActiveExecutionId = null;
        changed |= ClearTurnScopedState();
        return changed;
    }

    private bool ClearTurnScopedState()
    {
        var changed = realToolCount > 0 || commandToolCount > 0 || readToolCount > 0 || editToolCount > 0 || otherToolCount > 0
            || realBackgroundCommandCount > 0 || subagentTasks.Count > 0 || backgroundTasks.Count > 0 || subagentItems.Count > 0
            || attributedTimelineActivities.Count > 0 || detailRecentOperations.Count > 0
            || plan is not null || hasPlanProgress || !string.IsNullOrEmpty(stepBadge)
            || latestTimelineActivity is not null || recordedOutcome is not null;
        realToolCount = commandToolCount = readToolCount = editToolCount = otherToolCount = realBackgroundCommandCount = 0;
        subagentTasks.Clear();
        backgroundTasks.Clear();
        backgroundCommandTasks.Clear();
        subagentItems.Clear();
        attributedTimelineActivities.Clear();
        detailRecentOperations.Clear();
        planSegments.Clear();
        detailPlanEntries.Clear();
        recordedUsageSamples.Clear();
        plan = null;
        deferredAtReport = null;
        hasPlanProgress = false;
        hasPlanEntriesNotRecorded = false;
        planFractionText = null;
        stepBadge = stepShortBadge = stepText = null;
        latestTimelineActivity = null;
        recordedOutcome = null;
        processSummaryText = string.Empty;
        return changed;
    }

    private static bool IsSessionSwitched(MemberStatusSessionKey previous, MemberStatusSessionKey next)
    {
        if (previous.MembershipId != next.MembershipId
            || previous.ConnectorId != next.ConnectorId
            || previous.BranchId != next.BranchId)
            return true;
        if (previous.WorkspaceGeneration > 0 && next.WorkspaceGeneration != previous.WorkspaceGeneration)
            return true;
        if (previous.WorkspaceRequestId is not null && next.WorkspaceRequestId != previous.WorkspaceRequestId)
            return true;
        return false;
    }

    internal bool SyncSessionMetrics(string? workSessionKey = null, bool notify = false)
    {
        if (!isMemberStatusBar || isHistoricalSnapshot) return false;
        var changed = false;
        var nextKey = SessionKeyOf(group, member);
        var sessionClosedOrAbsent = member.Receiver.IsStopped
            || (member.Receiver.HasReport
                && member.Receiver.SessionState == ReceiverSessionStates.None
                && member.ChatRuntime is null);
        var sessionRestarted = sawSessionReady
            && member.Receiver.SessionState == ReceiverSessionStates.Starting;
        var workSessionChanged = !string.IsNullOrEmpty(workSessionKey)
            && !string.IsNullOrEmpty(lastWorkSessionKey)
            && !string.Equals(workSessionKey, lastWorkSessionKey, StringComparison.Ordinal);
        if (IsSessionSwitched(trackedSessionKey, nextKey) || workSessionChanged || sessionClosedOrAbsent || sessionRestarted)
        {
            trackedSessionKey = nextKey;
            ignoredLiveRuntime = member.ChatRuntime;
            ignoredHistoricalRuntime = member.HistoricalRuntime;
            changed |= ResetSessionRetainedState();
            lastWorkSessionKey = string.IsNullOrEmpty(workSessionKey) ? null : workSessionKey;
            sawSessionReady = false;
            if (sessionClosedOrAbsent)
            {
                if (notify && changed) RaiseAllDisplayProperties();
                return changed;
            }
        }
        else
        {
            trackedSessionKey = nextKey;
            if (!string.IsNullOrEmpty(workSessionKey))
                lastWorkSessionKey = workSessionKey;
            if (ignoredLiveRuntime is not null && !ReferenceEquals(member.ChatRuntime, ignoredLiveRuntime))
                ignoredLiveRuntime = null;
            if (ignoredHistoricalRuntime is not null && !ReferenceEquals(member.HistoricalRuntime, ignoredHistoricalRuntime))
                ignoredHistoricalRuntime = null;
        }

        if (member.Receiver.SessionState == ReceiverSessionStates.Ready && !member.Receiver.IsStopped)
            sawSessionReady = true;

        var nextLiveRuntime = EffectiveMemberChatRuntime;
        if (nextLiveRuntime is not null && !ReferenceEquals(retainedRuntime, nextLiveRuntime))
        {
            retainedRuntime = nextLiveRuntime;
            changed = true;
        }

        if (nextLiveRuntime?.Runtime.Context?.CompactionCount is { } liveCount)
        {
            if (retainedCompactionCount != liveCount)
            {
                retainedCompactionCount = liveCount;
                changed = true;
            }
        }
        else if (!retainedCompactionCount.HasValue
            && EffectiveHistoricalRuntime?.Runtime.Context?.CompactionCount is { } histCount)
        {
            retainedCompactionCount = histCount;
            changed = true;
        }

        if (notify && changed) RaiseAllDisplayProperties();
        return changed;
    }

    internal void PrepareActiveRound(ActivityRowViewModel row, string? nextActionId, Guid? nextExecutionId, string? workSessionKey)
    {
        SyncSessionMetrics(workSessionKey, notify: false);
        var startingNewRound = isIdleStatus
            ? nextActionId is null
                || !string.Equals(lastActiveRoundActionId, nextActionId, StringComparison.Ordinal)
                || (nextExecutionId is not null && lastActiveExecutionId is not null && nextExecutionId != lastActiveExecutionId)
            : lastActiveRoundActionId is not null
                && !string.Equals(lastActiveRoundActionId, nextActionId, StringComparison.Ordinal);
        if (startingNewRound) ClearTurnScopedState();
        isIdleStatus = false;
        lastActiveRoundActionId = nextActionId;
        lastActiveExecutionId = nextExecutionId;
        AttachActivityRow(row);
    }

    internal void SyncIdleStatus(ActivityRowViewModel row, string? workSessionKey)
    {
        var changed = SyncSessionMetrics(workSessionKey, notify: false);
        var wasRowDifferent = !ReferenceEquals(activityRow, row);
        AttachActivityRow(row);
        if (!isIdleStatus)
        {
            isIdleStatus = true;
            changed = true;
        }
        if (pendingInteractions.Count > 0)
        {
            UpdatePendingInteractions([]);
            changed = true;
        }
        if (subagentItems.Count > 0)
        {
            subagentItems.Clear();
            changed = true;
        }
        if (changed || wasRowDifferent) RaiseAllDisplayProperties();
    }

    internal void Detach()
    {
        PropertyChangedEventManager.RemoveHandler(Member, OnMemberChanged, string.Empty);
        AttachActivityRow(null);
    }

    private void OnMemberChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (lastAuthorName != Member.Name)
        {
            lastAuthorName = Member.Name;
            OnPropertyChanged(nameof(AuthorName));
        }
        else if (isHistoricalSnapshot) return;
        else if (args.PropertyName is nameof(MemberViewModel.ConnectionDot) or nameof(MemberViewModel.ConnectionText))
        {
            OnPropertyChanged(args.PropertyName == nameof(MemberViewModel.ConnectionDot)
                ? nameof(AvatarConnection) : nameof(AvatarConnectionText));
            return;
        }
        else if (isMemberStatusBar)
        {
            if (args.PropertyName is not (null or "" or nameof(MemberViewModel.ChatRuntime)
                or nameof(MemberViewModel.HistoricalRuntime) or nameof(MemberViewModel.Workspace)
                or nameof(MemberViewModel.Receiver)))
                return;
            if (SyncSessionMetrics(workSessionKey: null, notify: false))
            {
                // A session change can reset tool/subagent counts as well as runtime metrics.
                RaiseAllDisplayProperties();
                return;
            }
            if (args.PropertyName == nameof(MemberViewModel.Receiver)) return;
        }
        else if (args.PropertyName is not (null or "" or nameof(MemberViewModel.ChatRuntime))) return;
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
            OnPropertyChanged(nameof(CompactionCount));
            OnPropertyChanged(nameof(HasCompactionCount));
            OnPropertyChanged(nameof(CompactionToolTip));
            OnPropertyChanged(nameof(HasLeftMetrics));
            OnPropertyChanged(nameof(HasRightMetrics));
            OnPropertyChanged(nameof(ShowMetricsDivider));
            OnPropertyChanged(nameof(HasStatusBarMetrics));
            OnPropertyChanged(nameof(HasLiveCacheHit));
            OnPropertyChanged(nameof(LiveCacheHitText));
            OnPropertyChanged(nameof(LiveCacheHitLabel));
            OnPropertyChanged(nameof(LiveCacheHitDetail));
            OnPropertyChanged(nameof(LiveCacheHitAccessibleText));
            OnPropertyChanged(nameof(HasLiveThroughput));
            OnPropertyChanged(nameof(LiveThroughputText));
            OnPropertyChanged(nameof(LiveThroughputLine));
            OnPropertyChanged(nameof(LiveThroughputDetail));
            OnPropertyChanged(nameof(LiveThroughputToolTip));
            OnPropertyChanged(nameof(ShowsSpeedMetric));
            OnPropertyChanged(nameof(ShowsContextRing));
            OnPropertyChanged(nameof(HasRuntimeMetrics));
            OnPropertyChanged(nameof(HasFooter));
            OnPropertyChanged(nameof(ShowInlineListAction));
            OnPropertyChanged(nameof(HasBubbleSurface));
        }
        OnPropertyChanged(nameof(AccessibleText));
    }

    private void AttachActivityRow(ActivityRowViewModel? next)
    {
        if (ReferenceEquals(activityRow, next)) return;
        if (activityRow is not null)
        {
            PropertyChangedEventManager.RemoveHandler(activityRow, OnActivityRowChanged, string.Empty);
            if (activityRow.LiveActivity == this) activityRow.LiveActivity = null;
            if (activityRow.StatusBar == this) activityRow.StatusBar = null;
        }
        activityRow = next;
        lastPublishedElapsedText = ElapsedText;
        if (activityRow is not null)
            PropertyChangedEventManager.AddHandler(activityRow, OnActivityRowChanged, string.Empty);
        toggleTurnCommand.RaiseCanExecuteChanged();
    }

    private void OnActivityRowChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ActivityRowViewModel.LiveActivity) or nameof(ActivityRowViewModel.StatusBar)) return;
        if (args.PropertyName == nameof(ActivityRowViewModel.AvatarConnectionText))
        {
            OnPropertyChanged(nameof(AvatarConnectionText));
            return;
        }
        if (args.PropertyName == nameof(ActivityRowViewModel.ElapsedText))
        {
            if (!isIdleStatus) RaiseElapsedChanged();
            return;
        }
        // The row sets all fields before publishing a group of dependent properties.
        if (args.PropertyName is nameof(ActivityRowViewModel.HasElapsed) or nameof(ActivityRowViewModel.ShowsElapsedRow)
            or nameof(ActivityRowViewModel.ActivityElapsedText) or nameof(ActivityRowViewModel.HasActivityElapsed)
            or nameof(ActivityRowViewModel.TipText)
            or nameof(ActivityRowViewModel.HasTurn) or nameof(ActivityRowViewModel.TurnEnabled) or nameof(ActivityRowViewModel.TurnTip))
            return;
        RefreshStepState();
        RebuildProcessSummary();
        RaiseAllDisplayProperties();
    }

    private void RaiseElapsedChanged()
    {
        var nextElapsed = ElapsedText;
        var prevElapsed = lastPublishedElapsedText;
        if (string.Equals(nextElapsed, prevElapsed, StringComparison.Ordinal))
            return;

        lastPublishedElapsedText = nextElapsed;
        OnPropertyChanged(nameof(ElapsedText));

        var prevHasElapsed = !string.IsNullOrEmpty(prevElapsed);
        var nextHasElapsed = !string.IsNullOrEmpty(nextElapsed);
        if (prevHasElapsed == nextHasElapsed)
            return;

        OnPropertyChanged(nameof(HasElapsed));
        if (!HasProcessSummaryWithoutElapsed)
            OnPropertyChanged(nameof(HasProcessSummary));
        if (!HasFooterWithoutElapsed)
        {
            OnPropertyChanged(nameof(HasFooter));
            if (HasCurrentMessage && CanViewInList)
                OnPropertyChanged(nameof(ShowInlineListAction));
            if (!HasBubbleSurfaceWithoutFooter)
                OnPropertyChanged(nameof(HasBubbleSurface));
        }
    }

    internal void UpdateHistory(
        Guid? rootId,
        IReadOnlyList<MessageItemViewModel>? replies,
        IReadOnlyDictionary<Guid, MessageItemViewModel> messageIndex,
        IReadOnlyDictionary<Guid, MemberViewModel>? recipients,
        bool showLatestMessage = true)
    {
        if (historyRoot != rootId) isViewingCurrentRound = true;
        historyRoot = rootId;
        var wasViewingLatest = isViewingCurrentRound;
        var pinnedMsg = currentEntry?.Message;
        var pinnedCard = currentEntry?.Card;
        var previousCount = historyEntries.Count;
        var previousLatestEntry = historyEntries.Count > 0 ? historyEntries[^1] : null;

        // Keep the original round messages even when their parent is not yet loaded.
        // Other senders and their cards belong to their own activity bubbles.
        var combined = new List<(DateTimeOffset At, MessageItemViewModel? Msg, InteractionCardViewModel? Card)>(messages.Count + historyCards.Count);
        foreach (var msg in messages) combined.Add((msg.ChatTime, msg, null));
        if (replies is { Count: > 0 })
        {
            var seen = messages.Select(m => m.MessageId ?? m.ClientMessageId).ToHashSet();
            foreach (var reply in replies)
            {
                if (reply.Author is not { } author || (author != Member && ActivityBarViewModel.MemberKey(author) != MemberKey)) continue;
                if (seen.Add(reply.MessageId ?? reply.ClientMessageId)) combined.Add((reply.ChatTime, reply, null));
            }
        }
        foreach (var card in historyCards) combined.Add((card.CreatedAt, null, card));
        combined.Sort((a, b) => a.At.CompareTo(b.At));

        var userCallName = group.UserCallName;
        // Keep keyboard focus and button identity when a work refresh leaves the history intact.
        while (historyEntries.Count > combined.Count) historyEntries.RemoveAt(historyEntries.Count - 1);
        for (var i = 0; i < combined.Count; i++)
        {
            var idx = i;
            var (at, msg, card) = combined[i];
            var mentionsMe = msg is { IsMine: false } && MentionText.MentionsSelf(msg.Body, userCallName);
            var repliesToMe = msg is { ReplyToMessageId: { } targetId }
                && messageIndex.TryGetValue(targetId, out var targetMsg)
                && targetMsg.IsMine;
            var targets = ResolveRecipients(msg, messageIndex, recipients);
            var existing = i < historyEntries.Count ? historyEntries[i] : null;
            if (existing is not null && existing.CreatedAt == at && ReferenceEquals(existing.Message, msg) && ReferenceEquals(existing.Card, card)
                && existing.MentionsMe == mentionsMe && existing.RepliesToMe == repliesToMe
                && existing.Recipients.SequenceEqual(targets))
                continue;
            var entry = new BubbleHistoryEntryViewModel(
                idx, msg, card, mentionsMe, repliesToMe,
                new LocalCommand(() => SelectEntry(idx)), targets);
            if (i == historyEntries.Count) historyEntries.Add(entry);
            else historyEntries[i] = entry;
        }

        latestEntry = (isHistoricalSnapshot || showLatestMessage) && LatestMessage is { } last
            ? historyEntries.LastOrDefault(entry => entry.Message == last) : null;

        // Current activity is a separate position after the historical entries.
        // Preserve an explicit selection even when the reply list opens or closes.
        var pinnedIndex = wasViewingLatest ? -1 : FindEntryIndex(pinnedMsg, pinnedCard);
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
            selectedIndex = -1;
            currentEntry = null;
            newMessagesWhileBrowsing = 0;
        }

        SyncEntrySelectionFlags();
        RaiseNavigationCommands();
    }

    private static IReadOnlyList<BubbleRecipient> ResolveRecipients(MessageItemViewModel? message,
        IReadOnlyDictionary<Guid, MessageItemViewModel> messageIndex, IReadOnlyDictionary<Guid, MemberViewModel>? members)
    {
        if (message is null || members is null) return [];
        // ParentMessageId is the thread root, not necessarily the direct addressee.
        var direct = message.ReplyToMessageId is { } id ? messageIndex.GetValueOrDefault(id)?.Author : null;
        if (message.MentionIds.Count == 0 && direct?.AgentId is null) return [];
        if (message.MentionIds.Count == 0 && direct?.AgentId is { } directId)
        {
            if (directId == message.Author?.AgentId) return [];
            var recipient = members.GetValueOrDefault(directId) ?? direct;
            return [new(directId, recipient.Name, recipient.StartColor)];
        }
        var ids = message.MentionIds.ToHashSet();
        if (direct?.AgentId is { } target) ids.Add(target);
        if (message.Author?.AgentId is { } sender) ids.Remove(sender);

        // Stored mentions have no ordering. Keep the same stripes after a reload.
        var result = new List<BubbleRecipient>(ids.Count);
        foreach (var agentId in ids.Order())
        {
            var member = members.GetValueOrDefault(agentId) ?? (direct?.AgentId == agentId ? direct : null);
            if (member is not null) result.Add(new(agentId, member.Name, member.StartColor));
        }
        return result;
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

    internal bool CanResolveDeferredPlan => deferredAtReport is { } report
        && Member.Receiver.ReportedAt > report && Member.Receiver.ActiveTurn?.ActionId == ActionId;

    // Work is session-scoped. Keep the last continuous plan until a full replacement
    // is attributed to this action or a later status still reports the same action.
    internal WorkPlanViewModel? ResolveRoundPlan(WorkPlanViewModel? candidate, string? planAction)
    {
        if (candidate is null || planAction is not null)
        {
            deferredAtReport = null;
            return planAction is not null && planAction != ActionId ? plan : candidate;
        }
        if (plan is { HasPlan: true } prior && candidate != prior
            && (prior.SessionKey != candidate.SessionKey || !prior.Entries.Select(step => (step.Id, step.Text))
                .Intersect(candidate.Entries.Select(step => (step.Id, step.Text))).Any()))
        {
            var report = Member.Receiver.ReportedAt ?? DateTimeOffset.MinValue;
            deferredAtReport ??= report;
            if (report <= deferredAtReport || Member.Receiver.ActiveTurn?.ActionId != ActionId)
                return prior;
        }
        deferredAtReport = null;
        return candidate;
    }

    internal void RefreshSubagents(IReadOnlyList<BackgroundTaskItemViewModel> tasks)
    {
        // Apply updates the same task objects in place, including running → finished.
        if (HasSameBackgroundTasks(tasks)) return;
        SetBackgroundTasks(tasks);
        RebuildProcessSummary();
        OnPropertyChanged(nameof(RealSubagentCount));
        OnPropertyChanged(nameof(HasSubagents));
        OnPropertyChanged(nameof(HasLeftMetrics));
        OnPropertyChanged(nameof(ShowMetricsDivider));
        OnPropertyChanged(nameof(ShowsInlineSubagents));
        OnPropertyChanged(nameof(HasStatusBarMetrics));
        OnPropertyChanged(nameof(SubagentsToolTip));
        OnPropertyChanged(nameof(SubagentsAccessibleName));
    }

    private bool IsActiveSubagent(BackgroundTaskItemViewModel task) =>
        task.IsSubagent && task.IsLiveRunning && group.Background.Contains(task);

    internal bool HasSameBackgroundTasks(IReadOnlyList<BackgroundTaskItemViewModel> tasks) =>
        backgroundTasks.SequenceEqual(tasks) && subagentItems.SequenceEqual(tasks.Where(IsActiveSubagent));

    private void SetBackgroundTasks(IReadOnlyList<BackgroundTaskItemViewModel> nextBackground)
    {
        backgroundTasks.Clear();
        subagentTasks.Clear();
        backgroundCommandTasks.Clear();
        foreach (var task in nextBackground)
        {
            backgroundTasks.Add(task);
            if (task.IsSubagent) subagentTasks.Add(task);
            else backgroundCommandTasks.Add(task);
        }

        // Only the inline list follows the live page. Keep unchanged rows and their focus.
        var index = 0;
        foreach (var task in subagentTasks)
        {
            if (!IsActiveSubagent(task)) continue;
            var at = subagentItems.IndexOf(task);
            if (at < 0) subagentItems.Insert(index, task);
            else if (at != index) subagentItems.Move(at, index);
            index++;
        }
        while (subagentItems.Count > index) subagentItems.RemoveAt(subagentItems.Count - 1);

        realBackgroundCommandCount = backgroundCommandTasks.Count;
    }
    private void UpdatePlanActivitiesAndUsage(
        WorkPlanViewModel? nextPlan,
        IReadOnlyList<BackgroundTaskItemViewModel> nextBackground,
        ChatActivitySnapshotView? snapshot,
        IReadOnlyList<TimelineActivityView>? attributedActivities)
    {
        if (!isHistoricalSnapshot)
            plan = nextPlan;

        var activePlan = isHistoricalSnapshot ? frozenHistoricalPlan : plan;

        SetBackgroundTasks(nextBackground);

        latestTimelineActivity = attributedActivities?
            .Where(activity => activity.Kind is "tool" or "plan" && activity.Subtype != "thought")
            .MaxBy(activity => (activity.StartedAt == default ? activity.ObservedAt : activity.StartedAt, activity.Sequence));
        UpdateTools(activePlan, attributedActivities);

        // 2. Plan progress & checklist: on historical snapshots, prefer official persisted ChatActivitySnapshotView.Plan
        //    for THIS exact action (never backfilling from a later round's SessionTask!).
        planSegments.Clear();
        detailPlanEntries.Clear();
        hasPlanProgress = false;
        hasPlanEntriesNotRecorded = false;
        planFractionText = null;

        if (isHistoricalSnapshot && snapshot?.Plan is { } durablePlan)
        {
            if (durablePlan.Entries is { Count: > 0 } persistedEntries)
            {
                var done = 0;
                foreach (var entry in persistedEntries)
                {
                    var completed = string.Equals(entry.Status, ReceiverWorkPlanStatuses.Completed, StringComparison.OrdinalIgnoreCase);
                    var active = string.Equals(entry.Status, ReceiverWorkPlanStatuses.InProgress, StringComparison.OrdinalIgnoreCase);
                    if (completed) done++;
                    planSegments.Add(new PlanSegmentItem(completed, active));
                    detailPlanEntries.Add(new BubblePlanStepItem(entry.Text, completed, active, FormatPlanEntryStatus(entry.Status)));
                }
                hasPlanProgress = persistedEntries.Count > 0;
                planFractionText = $"{done}/{persistedEntries.Count}";
            }
            else if (durablePlan.Entries is null && durablePlan.StepsTotal is > 0)
            {
                var total = durablePlan.StepsTotal.Value;
                var completed = Math.Clamp(durablePlan.StepsCompleted ?? 0, 0, total);
                var inProgress = Math.Clamp(durablePlan.StepsInProgress ?? 0, 0, Math.Max(0, total - completed));
                for (var i = 0; i < total; i++)
                    planSegments.Add(new PlanSegmentItem(i < completed, i >= completed && i < completed + inProgress));
                hasPlanProgress = true;
                hasPlanEntriesNotRecorded = true;
                planFractionText = $"{completed}/{total}";
            }
        }
        else if (activePlan is { HasPlan: true, Total: > 0 })
        {
            foreach (var entry in activePlan.Entries)
            {
                planSegments.Add(new PlanSegmentItem(entry.IsCompleted, entry.IsActive));
                detailPlanEntries.Add(new BubblePlanStepItem(entry.Text, entry.IsCompleted, entry.IsActive, entry.StatusLabel));
            }
            hasPlanProgress = true;
            planFractionText = activePlan.ProgressText;
        }

        // 3. Recorded completed native turn usage samples from official ChatActivitySnapshotView.Usage (never filled with 0/live values!).
        recordedUsageSamples.Clear();
        if (snapshot?.Usage is { Count: > 0 } samples)
        {
            foreach (var sample in samples)
                recordedUsageSamples.Add(BuildUsageSampleItem(sample));
        }

        RefreshStepState();
        RebuildProcessSummary();
    }

    internal void RefreshTools(IReadOnlyDictionary<TimelineActivityView, TimelineActivityView> revisions)
    {
        var previousPreview = EmptyBodyFallbackText;
        if (latestTimelineActivity is { } latest)
            latestTimelineActivity = revisions.GetValueOrDefault(latest, latest);
        var next = attributedTimelineActivities.Select(item => revisions.GetValueOrDefault(item, item)).ToArray();
        var previousCount = realToolCount;
        UpdateTools(Plan, next);
        if (realToolCount != previousCount)
        {
            // A changed title can affect deduplication against a live work plan.
            RebuildProcessSummary();
            RaiseAllDisplayProperties();
            return;
        }
        // A revised tool title updates the flyout and, for an otherwise empty
        // round, its preview. It doesn't change navigation or turn commands.
        OnPropertyChanged(nameof(AttributedTimelineActivities));
        var preview = EmptyBodyFallbackText;
        if (previousPreview == preview) return;
        OnPropertyChanged(nameof(EmptyBodyFallbackText));
        if (previousPreview is null || preview is null)
        {
            OnPropertyChanged(nameof(ShowsBodyArea));
            OnPropertyChanged(nameof(HasBubbleSurface));
        }
    }

    private void UpdateTools(WorkPlanViewModel? activePlan, IReadOnlyList<TimelineActivityView>? attributedActivities)
    {
        // 1. Real tool/skill operations: prefer attributed TimelineActivityView pagination records (deduped by ActivityId,
        //    highest Sequence wins) for durable historical accuracy; supplement with live WorkPlanViewModel operations when live.
        var recentOps = new List<BubbleOperationItem>();
        var timelineTools = new Dictionary<string, TimelineActivityView>(StringComparer.Ordinal);
        if (attributedActivities is { Count: > 0 })
        {
            foreach (var act in attributedActivities)
            {
                if (!string.Equals(act.Kind, "tool", StringComparison.OrdinalIgnoreCase)) continue;
                if (!timelineTools.TryGetValue(act.ActivityId, out var prev) || act.Sequence > prev.Sequence)
                    timelineTools[act.ActivityId] = act;
            }
        }

        var cmdCount = 0;
        var readCount = 0;
        var editCount = 0;
        var otherCount = 0;
        void TallySubtype(string? subtype)
        {
            switch ((subtype ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "command": cmdCount++; break;
                case "read" or "search" or "fetch": readCount++; break;
                case "edit": editCount++; break;
                default: otherCount++; break;
            }
        }

        attributedTimelineActivities.Clear();
        foreach (var act in timelineTools.Values.OrderBy(a => a.StartedAt == default ? a.ObservedAt : a.StartedAt).ThenBy(a => a.Sequence))
        {
            attributedTimelineActivities.Add(act);
            TallySubtype(act.Subtype);
            // Only copy the labels. This temporary row is never bound to a view.
            var row = new ChatListActivityRowViewModel(act, observeLanguage: false);
            var statusPart = FormatActivityStatus(act.Status);
            var meta = row.MetaText is { Length: > 0 } m ? $"{statusPart} · {m}" : statusPart;
            recentOps.Add(new BubbleOperationItem(row.Title, row.IconKind, meta, row.StartedAt));
        }

        var toolCount = timelineTools.Count;
        if (isHistoricalSnapshot && toolCount == 0)
        {
            foreach (var item in FrozenTools())
            {
                toolCount++;
                TallySubtype(item.Kind);
                recentOps.Add(new BubbleOperationItem(item.Title, item.KindIcon, item.StatusLabel, item.StartedAt));
            }
        }
        else if (!isHistoricalSnapshot && activePlan is not null)
        {
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var timelineTitleCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var op in recentOps)
                timelineTitleCounts[op.Title] = timelineTitleCounts.GetValueOrDefault(op.Title) + 1;

            void CollectWorkItems(IEnumerable<WorkItemViewModel> workItems)
            {
                foreach (var item in workItems)
                {
                    if (item.IsThought) continue;
                    if (!string.IsNullOrEmpty(item.Id) && !seenIds.Add(item.Id)) continue;
                    if (timelineTitleCounts.TryGetValue(item.Title, out var remaining) && remaining > 0)
                    {
                        timelineTitleCounts[item.Title] = remaining - 1;
                        continue;
                    }
                    toolCount++;
                    TallySubtype(item.Kind);
                    var display = !string.IsNullOrWhiteSpace(item.SummaryText) ? item.SummaryText : item.Title;
                    recentOps.Add(new BubbleOperationItem(display, item.KindIcon, item.StatusLabel, item.StartedAt));
                }
            }
            foreach (var entry in activePlan.Entries) CollectWorkItems(entry.Items);
            if (activePlan.UnplannedActivity is { } unplanned) CollectWorkItems(unplanned.Items);
        }
        realToolCount = toolCount;
        commandToolCount = cmdCount;
        readToolCount = readCount;
        editToolCount = editCount;
        otherToolCount = otherCount;

        detailRecentOperations.Clear();
        foreach (var op in recentOps.OrderBy(item => item.SortAt).TakeLast(12))
            detailRecentOperations.Add(op);
    }

    private void RefreshStepState()
    {
        stepBadge = null;
        stepShortBadge = null;
        stepText = null;

        // The member-wide row can already describe the next action.
        if (!isHistoricalSnapshot && plan is not { HasPlan: true } && ActionId is null && activityRow is { HasStep: true, StepBadge: { Length: > 0 } liveBadge })
        {
            stepBadge = liveBadge;
            stepShortBadge = activityRow.StepShortBadge ?? liveBadge;
            stepText = activityRow.StepText;
            return;
        }

        if (isHistoricalSnapshot && durableSnapshot?.Plan is { } durablePlan)
        {
            if (durablePlan.Entries is { Count: > 0 } entries)
            {
                var total = entries.Count;
                var stepNum = 0;
                for (var i = 0; i < total; i++)
                {
                    if (string.Equals(entries[i].Status, ReceiverWorkPlanStatuses.InProgress, StringComparison.OrdinalIgnoreCase))
                    {
                        stepNum = i + 1;
                        break;
                    }
                    if (string.Equals(entries[i].Status, ReceiverWorkPlanStatuses.Completed, StringComparison.OrdinalIgnoreCase))
                        stepNum = i + 1;
                }
                stepBadge = $"Step {stepNum} of {total}";
                stepShortBadge = $"Step {stepNum}";
                stepText = stepNum > 0 ? entries[stepNum - 1].Text : null;
                return;
            }

            if (durablePlan.StepsTotal is > 0)
            {
                var total = durablePlan.StepsTotal.Value;
                var completed = Math.Clamp(durablePlan.StepsCompleted ?? 0, 0, total);
                var inProgress = Math.Clamp(durablePlan.StepsInProgress ?? 0, 0, Math.Max(0, total - completed));
                var stepNum = inProgress > 0 ? Math.Min(total, completed + 1) : completed;
                stepBadge = $"Step {stepNum} of {total}";
                stepShortBadge = $"Step {stepNum}";
                return;
            }
        }

        var activePlan = isHistoricalSnapshot ? frozenHistoricalPlan : plan;
        if (activePlan is { HasPlan: true, Total: > 0 })
        {
            stepBadge = activePlan.StepText;
            stepShortBadge = $"Step {activePlan.StepNumber}";
            stepText = activePlan.Current?.Text ?? activePlan.Entries.LastOrDefault(entry => entry.IsCompleted)?.Text;
        }
    }

    private static string? ResolveHistoricalOutcomeText(ChatActivitySnapshotView? snapshot, ReceiverOutcome? recorded)
    {
        if ((snapshot?.LastOutcome ?? recorded) is { } outcome)
        {
            return outcome.Outcome switch
            {
                ReceiverOutcomes.NoPublicReply => Loc.T("Chat.Activity.OutcomeNoPublicReply"),
                ReceiverOutcomes.Replied => Loc.T("Chat.Activity.OutcomeReplied"),
                ReceiverOutcomes.Failed => Loc.T("Chat.Activity.OutcomeFailed"),
                ReceiverOutcomes.Skipped => Loc.T("Chat.Activity.OutcomeSkipped"),
                _ => Loc.T("Chat.Activity.OutcomeUnknown")
            };
        }
        return snapshot?.LastExecution is not null ? Loc.T("Chat.Activity.ObservedNoOutcome") : null;
    }

    private static string FormatActivityStatus(string? status) =>
        WorkText.ItemStatusLabel(status ?? string.Empty);

    private static string FormatPlanEntryStatus(string? status) =>
        WorkText.PlanStatusLabel(status ?? string.Empty);

    private static BubbleUsageSampleItem BuildUsageSampleItem(ChatActivityUsageView sample)
    {
        var headerParts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(sample.Model?.ModelId))
            headerParts.Add(sample.Model!.ModelId);
        var time = (sample.OccurredAt ?? sample.ObservedAt).ToLocalTime().ToString("HH:mm");
        headerParts.Add(time);
        if (sample.TurnDurationMs is > 0)
            headerParts.Add(sample.TurnDurationMs.Value < 1000
                ? $"{sample.TurnDurationMs.Value}ms"
                : $"{sample.TurnDurationMs.Value / 1000.0:0.0}s");

        var detailParts = new List<string>(4);
        if (sample.Usage.InputTokens.Value is { } input && sample.Usage.InputTokens.Quality != MetricQuality.Unknown)
            detailParts.Add($"In {FormatCompactTokens(input)}");
        if (sample.Usage.OutputTokens.Value is { } output && sample.Usage.OutputTokens.Quality != MetricQuality.Unknown)
            detailParts.Add($"Out {FormatCompactTokens(output)}");
        if (sample.Usage.CachedInputTokens.Value is > 0 && sample.Usage.CachedInputTokens.Quality != MetricQuality.Unknown)
            detailParts.Add($"Cache {FormatCompactTokens(sample.Usage.CachedInputTokens.Value.Value)}");
        if (FormatThroughputCompact(sample.OutputThroughput) is { } tps)
            detailParts.Add(tps);

        string? costText = null;
        if (sample.Cost?.Amounts is { Count: > 0 } amounts)
        {
            var first = amounts[0];
            costText = $"{first.Currency} {first.Amount}";
        }

        return new BubbleUsageSampleItem(
            sample.EntryId,
            string.Join(" · ", headerParts),
            detailParts.Count > 0 ? string.Join(" · ", detailParts) : Loc.T("Usage.0051"),
            costText);
    }

    private static string FormatCompactTokens(long value) =>
        value >= 1_000_000 ? $"{value / 1_000_000.0:0.0}M"
        : value >= 1_000 ? $"{value / 1_000.0:0.0}k"
        : value.ToString(CultureInfo.InvariantCulture);

    private static string? FormatThroughputCompact(ReceiverOutputThroughput? sample)
    {
        if (sample is null) return null;
        if (sample.OutputTokens.Quality == MetricQuality.Unsupported || sample.ElapsedMs.Quality == MetricQuality.Unsupported)
            return null;
        if (sample.OutputTokens.Value is not { } tokens || sample.ElapsedMs.Value is not { } elapsed || elapsed <= 0)
            return null;
        if (sample.TokenBasis == ReceiverTokenBases.Unknown) return null;
        var rate = tokens * 1000m / elapsed;
        var estimated = sample.OutputTokens.Quality == MetricQuality.Estimated
            || sample.ElapsedMs.Quality == MetricQuality.Estimated;
        var text = rate == 0m ? "0"
            : rate >= 100m ? rate.ToString("0", CultureInfo.InvariantCulture)
            : rate >= 10m ? rate.ToString("0.0", CultureInfo.InvariantCulture)
            : rate.ToString("0.00", CultureInfo.InvariantCulture);
        return (estimated ? "≈" : string.Empty) + text + " tok/s";
    }

    private const int MaxSingleLineSummaryLength = 512;

    private static string? SingleLineSummary(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var builder = new System.Text.StringBuilder(Math.Min(text.Length, MaxSingleLineSummaryLength + 1));
        var pendingSpace = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch))
            {
                if (builder.Length > 0) pendingSpace = true;
                continue;
            }

            var isSurrogatePair = char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
            var needed = (pendingSpace ? 1 : 0) + (isSurrogatePair ? 2 : 1);
            if (builder.Length + needed > MaxSingleLineSummaryLength)
            {
                if (builder.Length > 0 && builder[^1] != '…')
                    builder.Append('…');
                break;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(ch);
            if (isSurrogatePair)
                builder.Append(text[++i]);
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    private void RebuildProcessSummary()
    {
        var parts = new List<string>(5);
        if (realToolCount > 0) parts.Add(Loc.F("Chat.Activity.ToolsCount", realToolCount));
        if (RealSubagentCount > 0) parts.Add(Loc.F("Chat.Activity.SubagentsCount", RealSubagentCount));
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
        if (selectedIndex == historyEntries.Count - 1) JumpToLatest();
        else SelectEntry(selectedIndex + 1);
    }

    private void JumpToLatest()
    {
        isViewingCurrentRound = true;
        newMessagesWhileBrowsing = 0;
        selectedIndex = -1;
        currentEntry = null;
        PublishSelection();
    }

    private void PublishSelection()
    {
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
        OnPropertyChanged(nameof(CanViewInList));
        OnPropertyChanged(nameof(ShowInlineListAction));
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
        lastPublishedElapsedText = ElapsedText;
        RaiseNavigationCommands();
        previousPendingCommand.RaiseCanExecuteChanged();
        nextPendingCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(string.Empty);
    }
}
