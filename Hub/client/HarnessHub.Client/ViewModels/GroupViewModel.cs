using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>Where a written message goes: the command service, or the local demo.</summary>
public interface IMessageChannel
{
    /// <summary>Delivers (or re-delivers with the same ids) and reports the outcome; never throws.</summary>
    Task<SendOutcome> SendAsync(MessageItemViewModel message);
}

/// <param name="BranchConflict">The service answered BRANCH_CONFLICT: the conversation moved to another branch before this send.</param>
public sealed record SendOutcome(SendState State, Guid? MessageId = null, string? Error = null,
    bool BranchConflict = false, bool RestoreDraft = false,
    Guid? WorkspaceRecoveryMembershipId = null, Guid? WorkspaceRecoveryBranchId = null,
    DateTimeOffset? ServerCreatedAt = null);

internal delegate void ComposerMessageSent(ThreadViewModel? thread, MessageItemViewModel message, Task? confirmation);

/// <summary>A group chat (one project). Content comes from a real project connection or demo data.</summary>
public sealed partial class GroupViewModel : ObservableObject
{
    private static readonly TimeSpan GroupingWindow = TimeSpan.FromMinutes(5);

    private readonly IMessageChannel channel;
    private IReadOnlyList<MemberViewModel> members;
    private IReadOnlyList<MemberViewModel>? mentionCandidates;
    public IReadOnlyList<MemberViewModel> MentionMembers
    {
        get
        {
            if (mentionCandidates is null) return Members;
            var branchId = Branches is { IsSupported: true } known ? known.ViewedBranchId : null;
            return Members
                .Concat(mentionCandidates.Where(member => !member.IsClone ||
                    (branchId is not null && member.ScopeBranchId == branchId)))
                .DistinctBy(member => member.AgentId)
                .ToArray();
        }
    }
    public void SetMentionCandidates(IReadOnlyList<MemberViewModel> values)
    {
        if (mentionCandidates is not null && mentionCandidates.Select(member => (member.AgentId, member.Name, member.Version))
            .SequenceEqual(values.Select(member => (member.AgentId, member.Name, member.Version)))) return;
        mentionCandidates = values;
        OnPropertyChanged(nameof(MentionMembers));
    }
    private MemberViewModel? directPeer;
    private ProjectOverviewViewModel? overview;
    private string draft = string.Empty;
    // P7: the send button follows the draft/attachments locally instead of asking every
    // command in the window to re-evaluate on each keystroke.
    private LocalCommand? sendCommand;
    private int lastMessageIndex = -1;
    private readonly Dictionary<Guid, MessageItemViewModel> timelineMessagesById = [];
    private readonly HashSet<MessageItemViewModel> observedTimelineMessages = [];
    private readonly HashSet<MessageItemViewModel> unconfirmedTimelineMessages = [];
    private MessageItemViewModel? replyTarget;
    private ThreadViewModel? thread;
    private readonly Dictionary<Guid, ThreadViewModel> inlineThreads = [];
    private OverviewScope selectedOverviewScope = OverviewScope.WholeGroup;
    private int unreadCount;
    private long readThroughSeq;
    private DateTimeOffset? pinnedAt;
    private DateTimeOffset? hiddenAt;
    private DateTime? lastItemDate;
    private GroupResourcesViewModel? resources;
    private string name;
    private string topic;
    private string? repository;
    private string? defaultBranch;
    private ConversationWorkspaceViewModel? workspaceSessions;
    private object? historyLoadOwner;
    private (string Author, string Body, DateTimeOffset At)? latestElsewhere;
    private readonly TimeProvider clock;

    internal TimeProvider Clock => clock;

    public GroupViewModel(
        string name,
        string topic,
        IReadOnlyList<Color> palette,
        IReadOnlyList<MemberViewModel> members,
        IMessageChannel channel,
        TimeProvider? activityClock = null)
    {
        this.name = name;
        this.topic = topic;
        Palette = palette;
        this.members = members;
        this.channel = channel;
        clock = activityClock ?? TimeProvider.System;
        Thinking = new ThinkingIndicatorViewModel(activityClock);
        Composer = new ComposerAttachmentsViewModel(text =>
        {
            Draft = string.IsNullOrEmpty(Draft) ? text : Draft + (Draft.EndsWith('\n') ? string.Empty : "\n") + text;
            ComposerFocusRequested?.Invoke();
        });
        sendCommand = new LocalCommand(() => Send(), () => CanSend && HasRequiredRecipient && Composer.IsSendable && (!string.IsNullOrWhiteSpace(Draft) || Composer.HasReady || HasPendingQuotes));
        SendCommand = sendCommand;
        ExplainBlockedSendCommand = new LocalCommand(() => Composer.ExplainBlockedSend(), () => Composer.HasItems);
        Composer.PropertyChanged += (_, changed) =>
        {
            if (changed.PropertyName is nameof(Composer.SendBlockReason) or nameof(Composer.HasNotice))
                OnPropertyChanged(nameof(SendToolTip));
            if (changed.PropertyName is nameof(Composer.HasReady) or nameof(Composer.IsSendable))
            {
                sendCommand?.RaiseCanExecuteChanged();
            }
        };
        Items.CollectionChanged += (_, changed) =>
        {
            // Track the newest message by timeline position: every property below used to walk the
            // whole Items list, which made a long first screen O(n²) (P7).
            TrackLastMessage(changed);
            TrackTimelineMessageIndex(changed);
            OnPropertyChanged(nameof(ShowsEmptyBranch));
            OnPropertyChanged(nameof(LastPreview));
            OnPropertyChanged(nameof(LastTimeText));
            OnPropertyChanged(nameof(LastActivityAt));
            RaiseFolderLock();
            SyncViewedBranchLiveTraceSummary();
        };
        InitializeApprovalRuns();
        ObserveLanguage<GroupViewModel>(static self =>
        {
            self.OnPropertyChanged(nameof(ComposerHint));
            self.OnPropertyChanged(nameof(LastTimeText));
            self.OnPropertyChanged(nameof(LastPreview));
            self.OnPropertyChanged(nameof(RailTipSummary));
            self.RaiseRailBranchTip();
            self.OnPropertyChanged(nameof(FolderDisplayPath));
            self.RaiseFolderLock();
        });
        // 回复 (2026-11-02): a stored message opens its thread inline under itself and the main composer answers into
        // that thread; a stored reply is answered inside the same thread (one level, no nesting). Demo messages keep the
        // old inline quote in the main timeline.
        ReplyCommand = new RelayCommand(parameter =>
        {
            if (parameter is not MessageItemViewModel message)
            {
                return;
            }

            if (ThreadOpener is not { } open)
            {
                ReplyTarget = message;
                ComposerFocusRequested?.Invoke();
                return;
            }

            // A message still being sent has no thread yet.
            if (message.MessageId is null)
            {
                return;
            }

            if (ThreadFor(message) is { } existing)
            {
                Thread = existing;
                ReplyTarget = message;
                ComposerFocusRequested?.Invoke();
                return;
            }

            if (message.IsReply)
            {
                return;
            }

            ReplyTarget = message;
            ComposerFocusRequested?.Invoke();
            _ = OpenReplyThreadAsync(open, message);
        });

        QuoteCommand = new RelayCommand(parameter =>
        {
            if (parameter is not MessageItemViewModel message || !message.HasBody)
            {
                return;
            }

            InsertQuote(message);
        });
        ToggleThreadCommand = new RelayCommand(parameter =>
        {
            if (parameter is not MessageItemViewModel { MessageId: not null, IsReply: false } message || ThreadOpener is not { } open)
            {
                return;
            }

            if (message.InlineThread is { } existing)
            {
                Thread = existing;
                message.IsThreadFolded = !message.IsThreadFolded;
                if (!message.IsThreadFolded && (existing.Error is not null || existing.NeedsRefresh)) _ = open(message);
            }
            else
            {
                _ = open(message);
            }
        });
        CloseThreadCommand = new RelayCommand(() => Thread = null);
        CancelReplyCommand = new RelayCommand(() =>
        {
            RestorePendingThreadReply(notice: null);
            ReplyTarget = null;
        });
        OpenMemberCommand = new RelayCommand(parameter =>
        {
            if (parameter is MemberViewModel member)
            {
                OpenMember?.Invoke(ResolveCurrentMember(member));
            }
        });
        RemoveBranchReferenceCommand = new RelayCommand(parameter =>
        {
            if (parameter is BranchReferenceViewModel reference) RemoveBranchReference(reference);
        });
        RemoveExtensionReferenceCommand = new RelayCommand(parameter =>
        {
            if (parameter is ExtensionReferenceViewModel reference) RemoveExtensionReference(reference);
        });
        RemoveQuoteCommand = new RelayCommand(parameter =>
        {
            if (parameter is ComposerQuoteViewModel quote) RemoveQuote(quote);
        });
        DismissBranchNoticeCommand = new RelayCommand(() => BranchNotice = null);
        RetryDetachedAttachmentSendsCommand = new RelayCommand(() => _ = RetryDetachedAttachmentSendsAsync(),
            () => CanSend && HasDetachedAttachmentSends && !retryingDetachedAttachmentSends);
        BranchReferences.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasBranchReferences));
            RefreshBranchReferenceWarning();
        };
        ExtensionReferences.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasExtensionReferences));
        PendingQuotes.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasPendingQuotes));
            sendCommand?.RaiseCanExecuteChanged();
        };
        CopyCommand = new RelayCommand(parameter =>
        {
            if (parameter is MessageItemViewModel message)
            {
                CopyToClipboard(message.Body);
            }
        });
        Work.Changed += _ => SyncMemberPlans();
    }

    /// <summary>Service identity; null for demo groups.</summary>
    public Guid? ProjectId { get; init; }

    /// <summary>Desktop-only initial history preparation; ordinary incremental refreshes stay readable.</summary>
    public bool IsHistoryLoading => historyLoadOwner is not null;

    internal void BeginHistoryLoad(object owner)
    {
        var wasLoading = IsHistoryLoading;
        historyLoadOwner = owner;
        if (!wasLoading) OnPropertyChanged(nameof(IsHistoryLoading));
        OnPropertyChanged(nameof(ShowsEmptyBranch));
        RaiseFolderLock();
    }

    internal void EndHistoryLoad(object owner)
    {
        if (!ReferenceEquals(historyLoadOwner, owner)) return;
        historyLoadOwner = null;
        OnPropertyChanged(nameof(IsHistoryLoading));
        OnPropertyChanged(nameof(ShowsEmptyBranch));
        RaiseFolderLock();
    }

    public Guid? TeamId { get; init; }

    /// <summary>A direct conversation with one fixed friend rather than a group.</summary>
    public bool IsDirect { get; init; }

    public bool ReceiversLocked { get; private set; }

    public void SetReceiversLocked(bool value)
    {
        if (ReceiversLocked == value) return;
        ReceiversLocked = value;
        OnPropertyChanged(nameof(ReceiversLocked));
    }

    public bool IsTaskConversation { get; init; }
    public bool HideTaskAuthors => IsTaskConversation && Members.Count <= 1;

    /// <summary>全景 work panel: files the harnesses changed and their own plans (receiver-work.md); empty without a live connection.</summary>
    public Overview.Work.ConversationWorkViewModel Work { get; } = new();

    /// <summary>后台任务 of the viewed branch: harness-started sub-agents and background commands (receiver-background-tasks.md).</summary>
    public Background.BackgroundTasksViewModel Background { get; } = new();

    public ReceiverTurnControlsViewModel? TurnControls { get; private set; }
    public void SetTurnControls(ReceiverTurnControlsViewModel value)
    {
        TurnControls?.Dispose();
        TurnControls = value;
        OnPropertyChanged(nameof(TurnControls));
    }

    private bool canSend = true;
    private string? readOnlyReason;
    public bool CanManageConversation => canSend;
    /// <summary>branch-sessions.md §11: every branch can send; the first message starts that branch's sessions.</summary>
    public bool CanSend => canSend && Branches?.HasNoBranches != true;
    /// <summary>Why the conversation is read-only (archived, no permission…).</summary>
    public string? ReadOnlyReason => readOnlyReason;

    /// <summary>branch-sessions.md §6.3: minutes an idle background branch session stays open (5–30, default 30).</summary>
    public int IdleCloseMinutes { get; private set; } = Contracts.Branches.BranchSessionLimits.DefaultIdleCloseMinutes;
    public void SetIdleCloseMinutes(int value)
    {
        if (value <= 0 || IdleCloseMinutes == value) return;
        IdleCloseMinutes = value;
        OnPropertyChanged(nameof(IdleCloseMinutes));
    }

    /// <summary>
    /// A branch window (branch-sessions.md §11): this group is a second view of <see cref="BranchViewSource"/> bound to
    /// one branch for its whole life; it is never listed in the rail and its connection is disposed with the window.
    /// </summary>
    public Guid? PinnedBranchId { get; init; }

    /// <summary>The listed conversation a branch window was opened from; null for listed conversations.</summary>
    public GroupViewModel? BranchViewSource { get; init; }

    public bool IsBranchView => PinnedBranchId is not null;

    private Func<MemberViewModel, RouteModelPickerViewModel?>? memberModelPickerProvider;
    internal Func<MemberViewModel, RouteModelPickerViewModel?>? MemberModelPickerProvider
    {
        get => memberModelPickerProvider;
        set
        {
            memberModelPickerProvider = value;
            OnPropertyChanged(nameof(HasModelPicker));
        }
    }

    internal event Action? RouteModelPickersInvalidated;
    internal event Action? ModelSwitchStateChanged;

    private readonly Dictionary<Guid, ModelChange> modelChanges = [];

    private sealed record ModelChange(RouteModelPickerViewModel Picker, Guid Membership, Guid? Branch, string Friend)
    {
        public bool IsCurrent => Picker.MembershipId == Membership && Picker.BranchId == Branch;
    }

    public string? ModelChangeNotice
    {
        get
        {
            foreach (var change in modelChanges.Values)
                if (change.IsCurrent && change.Picker.ModelChangeProblem is { } problem)
                    return $"{change.Friend} · {problem}";
            return null;
        }
    }

    internal bool IsSwitchingModel(Guid? membership) => FindTrackedModelPicker(membership)?.IsSwitchingModel == true;

    internal string? PendingModelSwitchTip(Guid? membership) => FindTrackedModelPicker(membership)?.PendingModelSwitchTip;

    private RouteModelPickerViewModel? FindTrackedModelPicker(Guid? membership)
    {
        if (membership is not { } id) return null;
        if (modelChanges.TryGetValue(id, out var change) && change.Picker.MembershipId == id)
            return change.Picker;
        return modelPicker is { } direct && direct.MembershipId == id ? direct : null;
    }

    internal void ObserveModelChange(RouteModelPickerViewModel picker, string friend)
    {
        if (picker.MembershipId is not { } membership) return;
        if (modelChanges.TryGetValue(membership, out var previous))
        {
            if (ReferenceEquals(previous.Picker, picker) && previous.Branch == picker.BranchId && previous.Friend == friend)
                return;
            PropertyChangedEventManager.RemoveHandler(previous.Picker, OnModelChange, string.Empty);
        }
        modelChanges[membership] = new ModelChange(picker, membership, picker.BranchId, friend);
        PropertyChangedEventManager.AddHandler(picker, OnModelChange, string.Empty);
        OnPropertyChanged(nameof(ModelChangeNotice));
        ModelSwitchStateChanged?.Invoke();
    }

    private void OnModelChange(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (null or "" or nameof(RouteModelPickerViewModel.ModelChangeProblem)
            or nameof(RouteModelPickerViewModel.IsSwitchingModel)
            or nameof(RouteModelPickerViewModel.PendingModelSwitchTip)
            or nameof(RouteModelPickerViewModel.IsWaitingForIdle))) return;
        OnPropertyChanged(nameof(ModelChangeNotice));
        ModelSwitchStateChanged?.Invoke();
    }

    internal void NotifyRouteModelPickersChanged()
    {
        OnPropertyChanged(nameof(HasModelPicker));
        RouteModelPickersInvalidated?.Invoke();
    }

    /// <summary>
    /// Resolves a possibly historical or placeholder (<c>ContractMapping.Stranger</c>) member avatar
    /// against the currently viewed branch's live member snapshot. Matches strictly by membership/agent
    /// identity (never by display name or clone source) so departed friends, clones scoped to other
    /// branches, and same-name peers never alias onto an unrelated current member.
    /// </summary>
    internal MemberViewModel? FindCurrentMember(MemberViewModel? member)
    {
        if (member is null) return null;
        var viewedBranchId = Branches is { IsSupported: true } branches ? branches.ViewedBranchId : null;
        bool InViewedBranch(MemberViewModel candidate) =>
            !candidate.IsClone || (viewedBranchId is not null && candidate.ScopeBranchId == viewedBranchId);

        if (Members.Contains(member))
            return InViewedBranch(member) ? member : null;

        if (member.MembershipId is { } membershipId && membershipId != Guid.Empty)
        {
            var byMembership = Members.FirstOrDefault(item =>
                item.MembershipId == membershipId
                && (member.AgentId is null || item.AgentId == member.AgentId)
                && InViewedBranch(item));
            if (byMembership is not null) return byMembership;
        }

        if (member.AgentId is { } agentId && agentId != Guid.Empty)
        {
            var byAgent = Members.FirstOrDefault(item =>
                item.AgentId == agentId
                && InViewedBranch(item));
            if (byAgent is not null) return byAgent;
        }

        return null;
    }

    internal MemberViewModel ResolveCurrentMember(MemberViewModel member) =>
        FindCurrentMember(member) ?? member;

    public RouteModelPickerViewModel? GetMemberModelPicker(MemberViewModel member)
    {
        var current = FindCurrentMember(member);
        if (current is null) return null;
        var picker = MemberModelPickerProvider?.Invoke(current);
        if (picker is null && IsDirect && ModelPicker is { HasRoute: true } directPicker
            && current.MembershipId is { } membership && directPicker.MembershipId == membership)
        {
            picker = directPicker;
        }
        if (picker is not null) ObserveModelChange(picker, current.Name);
        return picker;
    }

    /// <summary>True when this conversation has at least one friend or direct route eligible for model settings.</summary>
    public bool HasModelPicker => Branches?.HasNoBranches != true && (IsDirect
        ? ModelPicker is { HasRoute: true }
          || (MemberModelPickerProvider is not null && Members.Any(member => member.IsClone && member.MembershipId is not null))
        : (MemberModelPickerProvider is not null && Members.Any(member => member.MembershipId is not null))
          || ModelPicker is { HasRoute: true });

    /// <summary>Returns all active friends with their current branch-scoped model pickers for the composer dialog.</summary>
    public IReadOnlyList<(MemberViewModel Member, RouteModelPickerViewModel Picker)> GetRouteModelPickers()
    {
        if (Branches?.HasNoBranches == true) return [];
        if (IsDirect)
        {
            var directRoutes = new List<(MemberViewModel, RouteModelPickerViewModel)>();
            Guid? directMembership = null;
            if (ModelPicker is { HasRoute: true } directPicker)
            {
                var friend = DirectFriend ?? DirectPeer ?? (Members.Count > 0 ? Members[0] : null)
                    ?? new MemberViewModel(Name, string.Empty, Palette[0], Palette[1], Presence.Idle, string.Empty, [])
                    {
                        AgentId = DirectAgentId,
                        MembershipId = directPicker.MembershipId
                    };
                directMembership = directPicker.MembershipId;
                directRoutes.Add((friend, directPicker));
            }
            foreach (var member in Members)
            {
                if (!member.IsClone || member.MembershipId == directMembership) continue;
                if (GetMemberModelPicker(member) is { } clonePicker)
                    directRoutes.Add((member, clonePicker));
            }
            return directRoutes;
        }
        var pickers = new List<(MemberViewModel, RouteModelPickerViewModel)>();
        foreach (var member in Members)
        {
            if (GetMemberModelPicker(member) is { } picker) pickers.Add((member, picker));
        }
        if (pickers.Count == 0 && ModelPicker is { HasRoute: true } fallback && Members.Count > 0)
        {
            pickers.Add((Members[0], fallback));
        }
        return pickers;
    }
    public void ApplyReadOnly(bool readOnly, string? reason)
    {
        canSend = !readOnly;
        readOnlyReason = readOnly ? reason : null;
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanManageConversation));
        OnPropertyChanged(nameof(CanRemoveMembers));
        OnPropertyChanged(nameof(ReadOnlyReason));
        sendCommand?.RaiseCanExecuteChanged();
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>The friend of a direct conversation; null for groups.</summary>
    public Guid? DirectAgentId { get; init; }

    /// <summary>The friend of a direct conversation once the snapshot has loaded them.</summary>
    public MemberViewModel? DirectFriend => IsDirect ? Members.FirstOrDefault(member => member.AgentId == DirectAgentId) : null;

    /// <summary>
    /// The team's instance of a direct conversation's friend, linked by the shell from the friend list, so
    /// the conversation entry can show the friend's avatar before (or without) the snapshot loading.
    /// </summary>
    public MemberViewModel? DirectPeer
    {
        get => directPeer;
        set
        {
            if (SetProperty(ref directPeer, value))
            {
                OnPropertyChanged(nameof(RailTipPeer));
            }
        }
    }

    public string Name
    {
        get => name;
        private set
        {
            if (SetProperty(ref name, value))
            {
                OnPropertyChanged(nameof(Initial));
                OnPropertyChanged(nameof(AccessibleName));
                OnPropertyChanged(nameof(ComposerHint));
                OnPropertyChanged(nameof(HeaderTitle));
            }
        }
    }

    /// <summary>Chat header primary title: viewed branch title once loaded on branch-capable servers, otherwise conversation name.</summary>
    public string HeaderTitle => Branches is { IsSupported: true, ViewedBranch.Title: { Length: > 0 } branchTitle }
        ? branchTitle
        : Name;

    public string Initial => Name[..1];

    private string? avatarRef;
    private ImageSource? avatarImage;
    private IReadOnlyList<MemberViewModel> avatarMembers = [];
    private IReadOnlyList<GroupAvatarCell> avatarCells = [];
    private int avatarLoadGeneration;
    private bool avatarLoading;
    private long avatarRetryAfterTicks;

    /// <summary>Custom group avatar reference; null means the friends montage (or the group-name placeholder).</summary>
    public string? AvatarRef => avatarRef;

    /// <summary>Loaded custom picture; null while it loads, when it cannot be read, or when there is none.</summary>
    public ImageSource? AvatarImage => avatarImage;

    /// <summary>
    /// Up to four friends for the default montage: current, non-archived members ordered by display name
    /// (<see cref="StringComparer.Ordinal"/>) and then by agent id. Empty for a direct conversation.
    /// </summary>
    public IReadOnlyList<GroupAvatarCell> AvatarCells => avatarCells;

    /// <summary>All friends the montage is composed from (the cells show the first four in sort order).</summary>
    public IReadOnlyList<MemberViewModel> AvatarMembers => avatarMembers;

    /// <summary>Loads friend and custom pictures for the montage; null in in-memory checks (initials only).</summary>
    public AvatarStore? Avatars { get; init; }

    /// <summary>
    /// Follows the saved custom avatar. A picture that is still loading (or unavailable) leaves the
    /// reference in place and the montage visible, so the group never flashes the name placeholder.
    /// A failed download is retried on a later refresh of the same reference, but never concurrently and
    /// never by a request that a newer reference already replaced (2026-11-09 review).
    /// </summary>
    public void SetAvatar(string? newRef, AvatarStore? store)
    {
        newRef = string.IsNullOrEmpty(newRef) ? null : newRef;
        var changed = !string.Equals(newRef, avatarRef, StringComparison.Ordinal);
        if (changed)
        {
            avatarRef = newRef;
            OnPropertyChanged(nameof(AvatarRef));
            SetAvatarImage(null);
            // Any request for the old reference is now stale; it must not report a picture any more.
            avatarLoadGeneration++;
            avatarLoading = false;
            avatarRetryAfterTicks = 0;
        }
        else if (avatarImage is not null || avatarLoading || Environment.TickCount64 < avatarRetryAfterTicks)
        {
            // Already shown, already loading, or the last attempt just failed: do not pile on requests.
            return;
        }

        if (newRef is null || store is null)
        {
            return;
        }

        if (store.TryGetLoaded(newRef, out var loaded) && loaded is not null)
        {
            SetAvatarImage(loaded);
            return;
        }

        var generation = ++avatarLoadGeneration;
        avatarLoading = true;
        _ = LoadAvatarAsync(newRef, store, generation);
    }

    private async Task LoadAvatarAsync(string reference, AvatarStore store, int generation)
    {
        ImageSource? image;
        try
        {
            image = await store.LoadAsync(reference);
        }
        catch (Exception)
        {
            // A picture that cannot be read falls back to the montage; the reference is kept for a later retry.
            image = null;
        }

        if (generation != avatarLoadGeneration)
        {
            // A newer reference (or a newer attempt) replaced this request; never let it overwrite the state.
            return;
        }

        avatarLoading = false;
        if (image is null)
        {
            // The store forgets a failed download, so the next refresh may try again after a short pause.
            avatarRetryAfterTicks = Environment.TickCount64 + 1000;
        }

        if (string.Equals(avatarRef, reference, StringComparison.Ordinal))
        {
            SetAvatarImage(image);
        }
    }

    private void SetAvatarImage(ImageSource? image)
    {
        if (ReferenceEquals(avatarImage, image))
        {
            return;
        }

        avatarImage = image;
        OnPropertyChanged(nameof(AvatarImage));
    }

    /// <summary>
    /// Supplies the friends a group's default avatar is composed from. Open groups pass their live members;
    /// the shell and the background watcher fill this for groups that are not open, so the rail is correct
    /// before the group is ever opened.
    /// </summary>
    public void SetAvatarMembers(IReadOnlyList<MemberViewModel> members)
    {
        members = OrdinaryFriends(members);
        if (ReferenceEquals(avatarMembers, members))
        {
            return;
        }

        foreach (var member in avatarMembers)
        {
            member.PropertyChanged -= OnAvatarMemberChanged;
        }

        avatarMembers = members;
        foreach (var member in members)
        {
            member.PropertyChanged += OnAvatarMemberChanged;
        }

        RebuildAvatarCells();
    }

    /// <summary>
    /// Maps the montage friends onto the shell's refreshed friend instances and drops friends that left the
    /// team or were archived. The full member list is kept, so the fifth friend moves up when one disappears
    /// (2026-11-09 review). Unknown instances (demo members) stay as they are.
    /// </summary>
    public void SyncAvatarMembers(IReadOnlyDictionary<Guid, MemberViewModel> friends)
    {
        if (avatarMembers.Count == 0)
        {
            return;
        }

        var next = new List<MemberViewModel>(avatarMembers.Count);
        foreach (var member in avatarMembers)
        {
            if (member.AgentId is not { } id)
            {
                next.Add(member);
            }
            else if (friends.TryGetValue(id, out var live))
            {
                next.Add(live);
            }
        }

        if (!next.SequenceEqual(avatarMembers))
        {
            SetAvatarMembers(next);
        }
    }

    private static IReadOnlyList<MemberViewModel> OrdinaryFriends(IReadOnlyList<MemberViewModel> members) =>
        members.Any(member => member.IsClone) ? members.Where(member => !member.IsClone).ToArray() : members;

    private void OnAvatarMemberChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs changed)
    {
        if (changed.PropertyName == nameof(MemberViewModel.IsClone) && sender is MemberViewModel { IsClone: true })
        {
            SetAvatarMembers(avatarMembers);
            return;
        }

        // An empty name means "everything changed" (MemberViewModel.UpdateProfile does that).
        if (string.IsNullOrEmpty(changed.PropertyName)
            || changed.PropertyName is nameof(MemberViewModel.AvatarImage) or nameof(MemberViewModel.Name))
        {
            RebuildAvatarCells();
        }
    }

    private void RebuildAvatarCells()
    {
        var cells = IsDirect
            ? []
            : avatarMembers
                .OrderBy(member => member.Name, StringComparer.Ordinal)
                .ThenBy(member => member.AgentId?.ToString("D") ?? string.Empty, StringComparer.Ordinal)
                .Take(4)
                .Select(member => new GroupAvatarCell(member.Name, member.Initial, member.StartColor, member.EndColor, member.AvatarImage))
                .ToArray();
        if (cells.SequenceEqual(avatarCells))
        {
            return;
        }

        avatarCells = cells;
        OnPropertyChanged(nameof(AvatarCells));
    }


    public string MembersSectionTitle => IsDirect ? Loc.T("Shell.0030") : Loc.T("Shell.0031");

    /// <summary>Members are updated in place; call after a refresh so summaries follow their state.</summary>
    public void RefreshMemberSummary()
    {
        // The roster and DirectPeer setters already notify the identity and
        // author visibility bindings. A status change only affects summaries.
        OnPropertyChanged(nameof(MemberSummary));
        RaiseRailTip();
    }

    /// <summary>
    /// Whether the friend can receive this direct chat, from the service's routing facts only; a
    /// receiver report, when there is one, is the more current fact than the participation receipt.
    /// </summary>
    private static string DirectReach(MemberViewModel friend) => friend.ParticipationConnectorId is null
        ? Loc.T("Shell.0032")
        : friend.Receiver.HasReport
            ? Loc.F("Shell.0033", friend.Receiver.ShortLine)
            : friend.ParticipationState switch
        {
            "loaded" => Loc.T("Shell.0034"),
            "waiting" => Loc.T("Shell.0035"),
            "blocked" => Loc.T("Shell.0036"),
            _ => Loc.T("Shell.0037")
        };

    /// <summary>Placeholder in the composer; a direct chat names the friend.</summary>
    public string ComposerHint => IsDirect ? Loc.F("Shell.0038", Name) : Loc.T("Shell.0039");

    /// <summary>Default send tooltip, or the concrete attachment reason while sending is blocked.</summary>
    public string SendToolTip => !HasRequiredRecipient ? Loc.T("Chat.SideQuestion.Choose") : Composer.SendBlockReason ?? Loc.T("Chat.0696");

    private ConversationBranchItemViewModel? GroupSideQuestion =>
        Branches is { IsGroupConversation: true, ViewedBranch: { IsSideQuestion: true } side } ? side : null;

    public bool ShowsSideQuestionRecipient => GroupSideQuestion is not null;
    public bool CanChooseSideQuestionRecipient => GroupSideQuestion is { SideQuestionRecipientAgentId: null, IsRecipientLocked: false };
    public IReadOnlyList<MemberViewModel> SideQuestionFriends => ShowsSideQuestionRecipient
        ? Members.Where(member => member is { AgentId: not null, MembershipId: not null, ScopeBranchId: null }).ToArray() : [];

    public Guid? SideQuestionRecipientId
    {
        get => GroupSideQuestion is { } side ? side.SideQuestionRecipientAgentId ?? side.DraftRecipientId : null;
        set
        {
            if (!CanChooseSideQuestionRecipient || GroupSideQuestion is not { } side || value is not { } id
                || side.DraftRecipientId == id || !SideQuestionFriends.Any(member => member.AgentId == id)) return;
            side.DraftRecipientId = id;
            RefreshSideQuestionRecipient();
        }
    }

    public string SideQuestionRecipientName => Members.FirstOrDefault(member => member.AgentId == SideQuestionRecipientId)?.Name
        ?? Loc.T("Chat.SideQuestion.Unavailable");

    private bool HasRequiredRecipient => !ShowsSideQuestionRecipient
        || SideQuestionRecipientId is { } id && Members.Any(member => member.AgentId == id);

    private void RefreshSideQuestionRecipient()
    {
        OnPropertyChanged(nameof(ShowsSideQuestionRecipient));
        OnPropertyChanged(nameof(CanChooseSideQuestionRecipient));
        OnPropertyChanged(nameof(SideQuestionFriends));
        OnPropertyChanged(nameof(SideQuestionRecipientId));
        OnPropertyChanged(nameof(SideQuestionRecipientName));
        OnPropertyChanged(nameof(SendToolTip));
        sendCommand?.RaiseCanExecuteChanged();
    }

    public string Topic
    {
        get => topic;
        private set
        {
            if (SetProperty(ref topic, value))
            {
                OnPropertyChanged(nameof(LastPreview));
            }
        }
    }

    /// <summary>The project's version as last read; edits send it so a stale form cannot overwrite a newer change.</summary>
    public int ProjectVersion { get; private set; }

    /// <summary>Three soft colors for the backdrop glow; the first one also tints the group icon.</summary>
    public IReadOnlyList<Color> Palette { get; }

    public Color StartColor => Palette[0];

    public Color EndColor => Palette[1];

    public IReadOnlyList<MemberViewModel> Members
    {
        get => members;
        set
        {
            if (SetProperty(ref members, value))
            {
                OnPropertyChanged(nameof(MembersByActivity));
                if (ShowsSideQuestionRecipient) RefreshSideQuestionRecipient();
                OnPropertyChanged(nameof(MemberSummary));
                OnPropertyChanged(nameof(DirectFriend));
                OnPropertyChanged(nameof(MentionMembers));
                OnPropertyChanged(nameof(HideTaskAuthors));
                OnPropertyChanged(nameof(RailTipPeer));
                OnPropertyChanged(nameof(HasModelPicker));
                SetAvatarMembers(value);
                SyncMemberPlans();
                RaiseRailTip();
                RefreshWorkspaceFailures();
            }
        }
    }

    private void SyncMemberPlans()
    {
        foreach (var member in members)
        {
            member.UpdateCurrentPlan(member.AgentId is { } aid ? Work.FindPlan(aid) : null);
        }
    }

    public IEnumerable<MemberViewModel> MembersByActivity => Members.OrderBy(member => member.Presence);

    public string MemberSummary
    {
        get
        {
            if (IsDirect)
            {
                return DirectFriend is { } friend ? DirectReach(friend) : Loc.T("Shell.0040");
            }

            var friends = OrdinaryFriends(Members);
            if (friends.Count == 0)
            {
                return Loc.T("Shell.0028");
            }

            var busy = friends.Count(member => member.IsBusy);
            var own = busy == 0 ? Loc.F("Chat.0014", friends.Count) : Loc.F("Shell.0026", friends.Count, busy);
            return own;
        }
    }

    private (string Label, Guid? AgentId)? pendingOverview;

    internal void RefreshSessionOverview(string label, Guid? agentId)
    {
        // Most windows only show the activity and files tiles. Aggregate
        // session counters and currencies once, when a totals view reads them.
        pendingOverview = (label, agentId);
        overview = null;
        OnPropertyChanged(nameof(Overview));
    }

    public ProjectOverviewViewModel? Overview
    {
        get
        {
            if (pendingOverview is { } scope)
            {
                overview = ProjectOverviewViewModel.FromSessions(scope.Label, Members, scope.AgentId);
                pendingOverview = null;
            }
            return overview;
        }
        set
        {
            if (pendingOverview is null && ReferenceEquals(overview, value)) return;
            pendingOverview = null;
            overview = value;
            OnPropertyChanged();
        }
    }

    private readonly ObservableCollection<OverviewScope> overviewScopes = [OverviewScope.WholeGroup];

    /// <summary>Scopes "全景" can total: all current friends or one current friend.</summary>
    public IReadOnlyList<OverviewScope> OverviewScopes => overviewScopes;

    public bool HasScopeChoices => OverviewScopes.Count > 1;

    public OverviewScope SelectedOverviewScope
    {
        get => selectedOverviewScope;
        set
        {
            if (value is null)
            {
                // A selector can temporarily clear itself while the bound collection changes.
                return;
            }

            // A retiring ItemsSource can still push its old selected item after the new choices
            // arrive. Resolve by stable identity against the current choices before accepting it.
            var current = overviewScopes.FirstOrDefault(scope => scope.Kind == value.Kind && scope.Id == value.Id);
            if (current is null) return;
            if (SetProperty(ref selectedOverviewScope, current))
            {
                OverviewScopeChanged?.Invoke();
            }
        }
    }

    /// <summary>Set by the live connection to synchronously project the current session scope.</summary>
    public Action? OverviewScopeChanged { get; set; }

    /// <summary>Reconciles choices by stable identity, keeping live item and selection references.</summary>
    public void SetOverviewScopes(IReadOnlyList<OverviewScope> scopes)
    {
        if (scopes.Select(scope => (scope.Kind, scope.Id, scope.Label))
            .SequenceEqual(overviewScopes.Select(scope => (scope.Kind, scope.Id, scope.Label))))
        {
            return;
        }

        // Selector retains internal item identities. Keep the collection and each choice
        // stable through a rename; only update the observable label.
        var keep = SelectedOverviewScope;
        var oldLabel = keep.Label;
        var desired = scopes.Select(scope =>
        {
            var current = overviewScopes.FirstOrDefault(item => item.Kind == scope.Kind && item.Id == scope.Id);
            if (current is null) return scope;
            current.Rename(scope.Label);
            return current;
        }).ToArray();
        selectedOverviewScope = desired.FirstOrDefault(scope => scope.Kind == keep.Kind && scope.Id == keep.Id) ?? OverviewScope.WholeGroup;
        // Choose the existing fallback before removing a selected item from the live collection.
        OnPropertyChanged(nameof(SelectedOverviewScope));
        for (var index = 0; index < desired.Length; index++)
        {
            var currentIndex = overviewScopes.IndexOf(desired[index]);
            if (currentIndex < 0) overviewScopes.Insert(index, desired[index]);
            else if (currentIndex != index) overviewScopes.Move(currentIndex, index);
        }
        while (overviewScopes.Count > desired.Length) overviewScopes.RemoveAt(overviewScopes.Count - 1);
        OnPropertyChanged(nameof(SelectedOverviewScope));
        OnPropertyChanged(nameof(HasScopeChoices));
        if (selectedOverviewScope.Kind != keep.Kind || selectedOverviewScope.Id != keep.Id || selectedOverviewScope.Label != oldLabel)
        {
            OverviewScopeChanged?.Invoke();
        }
    }

    /// <summary>Called by the shell to open the member dialog.</summary>
    public Action<MemberViewModel>? OpenMember { get; set; }

    /// <summary>The group's folder (repository path) and default branch, if one was chosen.</summary>
    public string? Repository => repository;

    public string? DefaultBranch => defaultBranch;

    /// <summary>"群资源" tab content; demo groups get an empty one.</summary>
    public GroupResourcesViewModel Resources
    {
        get
        {
            if (resources is null)
            {
                resources = new GroupResourcesViewModel(ResourceTreeFolder, DefaultBranch);
                resources.SetRemoteSource(WorkspaceSessions?.RemoteResources);
            }
            return resources;
        }
    }

    public ConversationWorkspaceViewModel? WorkspaceSessions => workspaceSessions;
    public bool ShowsWorkspaceTools => !IsTaskConversation && workspaceSessions is not null;

    public string? FolderDisplayPath =>
        WorkspaceSessions?.FolderWorkspace is { State: "ready" } readyWorkspace
            && WorkspaceSessions.FolderReport is { State: "ready", ActualPath: { Length: > 0 } } applied
            ? WorkspaceSessions.LocalFolder ?? applied.ActualPath
            : ResourceTreeFolder ?? (WorkspaceSessions?.FolderWorkspace is { } workspace
                ? workspace.RequestedPath ?? ViewedWorkspacePath
                : ViewedWorkspacePath ?? Repository);

    public string FolderDisplayName => FolderDisplayPath is { Length: > 0 } path
        ? System.IO.Path.GetFileName(path.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : path
        : Loc.T("Shell.0041");

    /// <summary>A branch override takes precedence over the selected friend's base workspace.</summary>
    public string? ResourceFolder => ViewedWorkspacePath is { } configured
        ? WorkspaceSessions?.LocalFolder ?? (WorkspaceSessions?.FolderReport?.State == "ready" ? null : MapConfiguredFolder(configured))
        : WorkspaceSessions?.HasMembers == true ? WorkspaceSessions.LocalFolder : IsDirect ? null : Repository;

    /// <summary>The configured group folder remains browsable while native sessions are unopened or pending.</summary>
    private string? ResourceTreeFolder
    {
        get
        {
            if (ResourceFolder is { } confirmed) return confirmed;
            if (ViewedWorkspacePath is not null || IsDirect || IsTaskConversation || WorkspaceSessions?.RemoteResources is not null
                || Repository is not { } configured)
                return null;
            return MapConfiguredFolder(configured);
        }
    }

    private static string? MapConfiguredFolder(string configured)
    {
        var path = WorkspaceIndex.MapWslPath(configured);
        return System.IO.Path.IsPathFullyQualified(path) && !WorkspaceIndex.IsPrivatePath(path) ? path : null;
    }

    public string ResourcesTitle => IsDirect || IsTaskConversation ? Loc.T("Shell.0042") : Loc.T("Shell.0043");

    public bool ShowsArtifacts => false;

    public void SetWorkspaceSessions(ConversationWorkspaceViewModel value)
    {
        if (workspaceSessions is not null)
        {
            workspaceSessions.PropertyChanged -= OnWorkspaceChanged;
            workspaceSessions.DetachConversation();
        }

        workspaceSessions = value;
        value.AttachConversation(this);
        value.PropertyChanged += OnWorkspaceChanged;
        OnPropertyChanged(nameof(WorkspaceSessions));
        OnPropertyChanged(nameof(ShowsWorkspaceTools));
        OnPropertyChanged(nameof(ShowsLegacySessionExtensions));
        RefreshResourceFolder();
        RefreshWorkspaceFailures();
    }

    private void OnWorkspaceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ConversationWorkspaceViewModel.LocalFolder) or nameof(ConversationWorkspaceViewModel.HasMembers)
            or nameof(ConversationWorkspaceViewModel.RemoteResources) or nameof(ConversationWorkspaceViewModel.StatusText)
            or nameof(ConversationWorkspaceViewModel.FolderWorkspaceStatusText) or null or "")
        {
            RefreshResourceFolder();
            RefreshWorkspaceFailures();
        }
    }

    private void RefreshResourceFolder()
    {
        OnPropertyChanged(nameof(FolderDisplayPath));
        OnPropertyChanged(nameof(FolderDisplayName));
        OnPropertyChanged(nameof(ResourceFolder));
        resources?.SetFolder(ResourceTreeFolder, defaultBranch);
        resources?.SetRemoteSource(WorkspaceSessions?.RemoteResources);
    }

    /// <summary>not_required or required: legacy: whether a task executor needed the user's go-ahead before starting.</summary>
    public string ExecutionApproval { get; private set; } = ExecutionApprovalPolicies.NotRequired;

    /// <summary>flexible or independent: legacy: what finishing a task needed.</summary>
    public string ReviewPolicy { get; private set; } = ReviewPolicies.Flexible;

    /// <summary>The saved group setting; drafts live only in GroupSettingsViewModel.</summary>
    public bool NotifyUnmentionedMembers { get; private set; }
    public bool AllowHarnessAcceptanceRequests { get; private set; } = true;

    public bool RequiresExecutionApproval => ExecutionApproval == ExecutionApprovalPolicies.Required;

    public bool RequiresIndependentReview => ReviewPolicy == ReviewPolicies.Independent;

    /// <summary>
    /// Takes the service's current details and policies on load, refresh and after an edit.
    /// Null optional policies keep current values when older event payloads carry none.
    /// </summary>
    private string? userCallName;

    /// <summary>What friends call the user (team-level, from the Hub's ProjectView); null = not set.</summary>
    public string? UserCallName => userCallName;

    /// <summary>The name in “@名字” that mentions the user in friends' messages: the call name, else “用户”.</summary>
    public string UserSelfName => MentionText.SelfName(userCallName);

    public void SetUserCallName(string? value)
    {
        value = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (value == userCallName) return;
        userCallName = value;
        OnPropertyChanged(nameof(UserCallName));
        OnPropertyChanged(nameof(UserSelfName));
    }

    /// <summary>A new friend message in this conversation mentions the user (“@称呼”): the host may notify.</summary>
    public event Action<MessageItemViewModel>? UserMentioned;

    public void NoteIncoming(MessageItemViewModel message)
    {
        if (message.Author is not null && MentionText.MentionsSelf(message.Body, userCallName)) UserMentioned?.Invoke(message);
    }

    public void ApplyDetails(
        string newName,
        string? newRepository,
        string? newBranch,
        int version,
        string? executionApproval = null,
        string? reviewPolicy = null,
        bool? notifyUnmentionedMembers = null,
        bool? allowHarnessAcceptanceRequests = null,
        string? newAvatarRef = null)
    {
        if (version < ProjectVersion)
        {
            // A slower, older read must not undo a newer one.
            return;
        }

        ProjectVersion = version;
        Name = newName;
        Topic = IsDirect ? Loc.T("Ui.0153") : FolderTopic(newRepository);
        repository = string.IsNullOrWhiteSpace(newRepository) ? null : newRepository;
        defaultBranch = string.IsNullOrWhiteSpace(newBranch) ? null : newBranch;
        ExecutionApproval = executionApproval ?? ExecutionApproval;
        ReviewPolicy = reviewPolicy ?? ReviewPolicy;
        NotifyUnmentionedMembers = notifyUnmentionedMembers ?? NotifyUnmentionedMembers;
        AllowHarnessAcceptanceRequests = allowHarnessAcceptanceRequests ?? AllowHarnessAcceptanceRequests;
        OnPropertyChanged(nameof(Repository));
        OnPropertyChanged(nameof(DefaultBranch));
        OnPropertyChanged(nameof(ExecutionApproval));
        OnPropertyChanged(nameof(ReviewPolicy));
        OnPropertyChanged(nameof(NotifyUnmentionedMembers));
        OnPropertyChanged(nameof(AllowHarnessAcceptanceRequests));
        OnPropertyChanged(nameof(RequiresExecutionApproval));
        OnPropertyChanged(nameof(RequiresIndependentReview));
        // Read projection: null means "no custom avatar", not "keep", so a restored default clears it.
        SetAvatar(newAvatarRef, Avatars);
        RefreshResourceFolder();
    }

    /// <summary>Short line under the group name: the folder's name when there is one.</summary>
    public static string FolderTopic(string? folder) =>
        string.IsNullOrWhiteSpace(folder)
            ? Loc.T("Ui.0154")
            : System.IO.Path.GetFileName(folder.TrimEnd('\\', '/')) is { Length: > 0 } leaf ? leaf : folder;

    public ObservableCollection<ChatItemViewModel> Items { get; } = [];

    /// <summary>"思考中" above the composer; driven by the live connection only (demo groups never show it).</summary>
    public ThinkingIndicatorViewModel Thinking { get; }

    /// <summary>The activity bar above the composer (2026-11-07): who is working now, on which step, running what.</summary>
    public ActivityBarViewModel Activity => activity ??= new ActivityBarViewModel(this);
    private ActivityBarViewModel? activity;
    internal IDisposable? BeginMemberUpdate() => activity?.BeginMemberUpdate();

    private MessageItemViewModel? LastMessage => lastMessageIndex >= 0 && lastMessageIndex < Items.Count
        ? Items[lastMessageIndex] as MessageItemViewModel
        : null;

    /// <summary>Keeps <see cref="lastMessageIndex"/> on the last message by position, not by timestamp.</summary>
    private void TrackLastMessage(NotifyCollectionChangedEventArgs changed)
    {
        switch (changed.Action)
        {
            case NotifyCollectionChangedAction.Add when changed.NewItems is { Count: > 0 } added && changed.NewStartingIndex >= 0:
            {
                var start = changed.NewStartingIndex;
                if (lastMessageIndex >= start) lastMessageIndex += added.Count;
                for (var offset = added.Count - 1; offset >= 0; offset--)
                {
                    if (added[offset] is not MessageItemViewModel) continue;
                    // Only a message inserted after the tracked one becomes the new last message.
                    if (start + offset >= lastMessageIndex) lastMessageIndex = start + offset;
                    break;
                }

                break;
            }
            case NotifyCollectionChangedAction.Remove when changed.OldItems is { Count: > 0 } && changed.OldStartingIndex >= 0:
            {
                var start = changed.OldStartingIndex;
                var count = changed.OldItems.Count;
                if (lastMessageIndex < start) break;
                if (lastMessageIndex >= start + count) lastMessageIndex -= count;
                else lastMessageIndex = FindLastMessageIndex(start - 1);
                break;
            }
            default:
                // Replace / Move / Reset are rare; rebuild the index from the current timeline.
                lastMessageIndex = FindLastMessageIndex(Items.Count - 1);
                break;
        }
    }

    internal bool HasTimelineMessages => timelineMessagesById.Count > 0;

    internal MessageItemViewModel? FindTimelineMessage(Guid messageId) => timelineMessagesById.GetValueOrDefault(messageId);

    internal IReadOnlyCollection<MessageItemViewModel> UnconfirmedTimelineMessages => unconfirmedTimelineMessages;

    private void TrackTimelineMessageIndex(NotifyCollectionChangedEventArgs changed)
    {
        if (changed.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var message in observedTimelineMessages) message.PropertyChanged -= OnTimelineMessageChanged;
            observedTimelineMessages.Clear();
            timelineMessagesById.Clear();
            unconfirmedTimelineMessages.Clear();
            foreach (var message in Items.OfType<MessageItemViewModel>()) IndexTimelineMessage(message);
            return;
        }
        if (changed.OldItems is not null)
        {
            foreach (var message in changed.OldItems.OfType<MessageItemViewModel>())
            {
                if (observedTimelineMessages.Remove(message)) message.PropertyChanged -= OnTimelineMessageChanged;
                unconfirmedTimelineMessages.Remove(message);
                if (message.MessageId is { } oldId
                    && timelineMessagesById.TryGetValue(oldId, out var current) && ReferenceEquals(current, message))
                {
                    timelineMessagesById.Remove(oldId);
                }
            }
        }
        if (changed.NewItems is not null)
        {
            foreach (var message in changed.NewItems.OfType<MessageItemViewModel>()) IndexTimelineMessage(message);
        }
    }

    private void IndexTimelineMessage(MessageItemViewModel message)
    {
        if (observedTimelineMessages.Add(message)) message.PropertyChanged += OnTimelineMessageChanged;
        if (message.MessageId is { } id)
        {
            unconfirmedTimelineMessages.Remove(message);
            timelineMessagesById[id] = message;
        }
        else
        {
            unconfirmedTimelineMessages.Add(message);
        }
    }

    private void OnTimelineMessageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MessageItemViewModel.MessageId)
            && sender is MessageItemViewModel message
            && message.MessageId is { } id)
        {
            unconfirmedTimelineMessages.Remove(message);
            timelineMessagesById[id] = message;
        }
    }

    private int FindLastMessageIndex(int from)
    {
        for (var index = Math.Min(from, Items.Count - 1); index >= 0; index--)
        {
            if (Items[index] is MessageItemViewModel) return index;
        }

        return -1;
    }

    /// <summary>
    /// The newest line known for the group list: from the open timeline, or reported while the group
    /// was not open (see <see cref="ShowLatest"/>), whichever is newer.
    /// </summary>
    private (string Author, string Body, DateTimeOffset At)? Latest
    {
        get
        {
            var shown = LastMessage is { } message ? (message.AuthorName, message.Body, message.CreatedAt) : ((string, string, DateTimeOffset)?)null;
            return latestElsewhere is { } other && (shown is null || other.At > shown.Value.Item3) ? other : shown;
        }
    }

    /// <summary>Latest line for the expanded group list, e.g. "小岚：v2 提交啦…".</summary>
    public string LastPreview => Latest is { } latest ? $"{latest.Author}：{Shorten(latest.Body, 30)}" : Topic;

    /// <summary>When the newest known line was written; orders the 会话 list (no line yet sorts last).</summary>
    public DateTimeOffset LastActivityAt => Latest?.At ?? DateTimeOffset.MinValue;

    /// <summary>Today: 14:05; yesterday: 昨天; earlier: 10/21.</summary>
    public string LastTimeText
    {
        get
        {
            if (Latest is not { } latest)
            {
                return string.Empty;
            }

            var local = latest.At.ToLocalTime();
            var days = (DateTime.Today - local.Date).Days;
            return days switch
            {
                <= 0 => local.ToString("HH:mm", CultureInfo.InvariantCulture),
                1 => Loc.T("Shell.0044"),
                _ => local.ToString("M/d", CultureInfo.InvariantCulture)
            };
        }
    }

    /// <summary>Newest message seen while this group is not open (the open timeline covers the rest).</summary>
    public void ShowLatest(string author, string body, DateTimeOffset at)
    {
        if (latestElsewhere is { } known && known.At >= at)
        {
            return;
        }

        latestElsewhere = (author, body, at);
        OnPropertyChanged(nameof(LastPreview));
        OnPropertyChanged(nameof(LastTimeText));
        OnPropertyChanged(nameof(LastActivityAt));
        RaiseFolderLock();
    }

    /// <summary>
    /// Text set without key presses (UI Automation, i.e. speech and assistive tools) raises no input
    /// event, so the send button is re-checked here rather than waiting for the next keystroke.
    /// </summary>
    public string Draft
    {
        get => draft;
        set
        {
            var wasEmpty = string.IsNullOrWhiteSpace(draft);
            if (SetProperty(ref draft, value))
            {
                if (activeLocalShortcutNotice is not null && !KeyVaultShortcutText.ContainsCommand(value))
                {
                    if (string.Equals(Composer.Notice, activeLocalShortcutNotice, StringComparison.Ordinal))
                    {
                        Composer.Notice = null;
                    }
                    activeLocalShortcutNotice = null;
                }

                if (wasEmpty != string.IsNullOrWhiteSpace(value))
                {
                    // Only the send button depends on the draft: no global requery on every keystroke (P7).
                    sendCommand?.RaiseCanExecuteChanged();
                }
            }
        }
    }

    public MessageItemViewModel? ReplyTarget
    {
        get => replyTarget;
        set
        {
            if (SetProperty(ref replyTarget, value))
            {
                OnPropertyChanged(nameof(ReplyPreview));
            }
        }
    }

    public string? ReplyPreview => ReplyTarget is { } target
        ? Loc.F("Shell.0045", target.AuthorName, target.PreviewLine)
        : null;

    public int UnreadCount
    {
        get => unreadCount;
        set
        {
            if (SetProperty(ref unreadCount, value))
            {
                OnPropertyChanged(nameof(HasUnread));
                OnPropertyChanged(nameof(AccessibleName));
            }
        }
    }

    public bool HasUnread => UnreadCount > 0;

    /// <summary>
    /// The last project-event sequence the user has actually opened this conversation through (2026-11-08). Clearing the badge
    /// records it, so a watcher resumed from an older <c>ProjectConnection.SeenCursor</c> cannot count those old events again;
    /// events after it still raise the badge. Long reads/writes are atomic on x64, and callers only ever move it forward.
    /// </summary>
    public long ReadThroughSeq => Volatile.Read(ref readThroughSeq);

    /// <summary>Opens the conversation: clears the badge and remembers the event sequence that was already counted.</summary>
    public void MarkRead(long? throughSeq = null)
    {
        InitializeBranchReadBaseline(ReadThroughSeq);
        if (throughSeq is { } seq && AdvanceReadThrough(seq))
        {
            OnPropertyChanged(nameof(ReadThroughSeq));
        }

        if (Branches is { IsSupported: true, ViewedBranchId: { } shown }) MarkBranchRead(shown, throughSeq ?? ReadThroughSeq);
        else UnreadCount = 0;
        MarkUnbranchedRead(throughSeq);
    }

    /// <summary>
    /// The read position saved on this computer (UiStateStore), applied when the conversation is listed at start, so a
    /// restart counts only what arrived after it. Does not touch the badge and raises no change (nothing new to save).
    /// </summary>
    public void RestoreReadThrough(long seq) => AdvanceReadThrough(seq);

    private bool AdvanceReadThrough(long seq)
    {
        var current = Volatile.Read(ref readThroughSeq);
        while (seq > current)
        {
            var seen = Interlocked.CompareExchange(ref readThroughSeq, seq, current);
            if (seen == current) return true;
            current = seen;
        }

        return false;
    }

    private Guid? preferredBranchId;

    /// <summary>
    /// The conversation branch the user last chose to look at (saved on this computer); the branch list opens on it
    /// instead of the most recently active one while it still exists. Null: no choice yet, or it was deleted.
    /// </summary>
    public Guid? PreferredBranchId
    {
        get => preferredBranchId;
        set => SetProperty(ref preferredBranchId, value);
    }

    /// <summary>When the user pinned this conversation; pinned ones lead the 会话 list, newest pin first.</summary>
    public DateTimeOffset? PinnedAt
    {
        get => pinnedAt;
        set
        {
            if (SetProperty(ref pinnedAt, value))
            {
                OnPropertyChanged(nameof(IsPinned));
                OnPropertyChanged(nameof(AccessibleName));
            }
        }
    }

    public bool IsPinned => PinnedAt is not null;

    /// <summary>When the user removed this entry from 会话 ("删除会话"); the conversation itself is untouched.</summary>
    public DateTimeOffset? HiddenAt
    {
        get => hiddenAt;
        set => SetProperty(ref hiddenAt, value);
    }

    /// <summary>Shown in 会话 unless removed there, and back again once anything newer is said.</summary>
    public bool IsListed => HiddenAt is not { } hidden || LastActivityAt > hidden;

    public string AccessibleName => (IsDirect ? Loc.F("Shell.0046", Name) : Name) + (IsPinned ? Loc.T("Shell.0047") : string.Empty) +
                                    (HasUnread ? Loc.F("Shell.0048", UnreadCount) : string.Empty);

    public ICommand SendCommand { get; }

    /// <summary>Shows the concrete attachment reason when Enter cannot send; does not alter the send policy.</summary>
    public ICommand ExplainBlockedSendCommand { get; }

    public ICommand ReplyCommand { get; }

    public ICommand CloseThreadCommand { get; }

    /// <summary>Unfolds or folds a root message's replies in the timeline.</summary>
    public ICommand ToggleThreadCommand { get; }

    /// <summary>Asks the view to put the caret in the main composer (after choosing 回复 from a menu).</summary>
    public event Action? ComposerFocusRequested;

    public event Action? ComposerQuoteInserted;

    /// <summary>A reply sent from a folded thread was confirmed; reveal that exact stored reply.</summary>
    public event Action<Guid>? StoredReplySent;

    internal event Action<MessageItemViewModel>? TopLevelSentWithoutComposer;

    private void OnReplyConfirmed(MessageItemViewModel message)
    {
        if (message.MessageId is { } id) StoredReplySent?.Invoke(id);
    }

    /// <summary>The most recently selected thread. Each root manages its own expansion.</summary>
    public ThreadViewModel? Thread
    {
        get => thread;
        set
        {
            if (ReferenceEquals(thread, value)) return;
            if (value is null)
            {
                var open = inlineThreads.Values.ToArray();
                inlineThreads.Clear();
                foreach (var item in open) DetachThread(item);
            }
            else if (!ContainsInlineThread(value))
            {
                if (inlineThreads.Remove(value.RootId, out var previous)) DetachThread(previous);
                inlineThreads.Add(value.RootId, value);
                value.ReplyConfirmed += OnReplyConfirmed;
                value.ConfigureDeliveryRecovery(() => ContainsInlineThread(value), RestoreDetachedSend, RestoreAfterCanceledUpload);
                value.Attach();
                ObserveInlineThread(value);
            }

            SetProperty(ref thread, value);
        }
    }

    private void DetachThread(ThreadViewModel item)
    {
        UnobserveInlineThread(item);
        item.ReplyConfirmed -= OnReplyConfirmed;
        item.Detach();
        item.RecoverFailedSends();
        if (ReplyTarget is { } target && (ReferenceEquals(item.Root, target) || item.Replies.Contains(target)))
            ReplyTarget = null;
    }

    internal IReadOnlyCollection<ThreadViewModel> InlineThreads => inlineThreads.Values;

    internal ThreadViewModel? FindInlineThread(Guid rootId) => inlineThreads.GetValueOrDefault(rootId);

    internal bool ContainsInlineThread(ThreadViewModel item) => ReferenceEquals(FindInlineThread(item.RootId), item);

    private ThreadViewModel? ThreadFor(MessageItemViewModel message)
    {
        var rootId = message.ParentMessageId ?? message.MessageId;
        if (rootId is not { } id)
        {
            return null;
        }

        var open = FindInlineThread(id)
            ?? (Thread?.RootId == id ? Thread : null)
            ?? (ResolveTimelineLocation(id)?.Target is MessageItemViewModel root ? root.InlineThread : null);
        if (open is null)
        {
            return null;
        }

        return message.IsReply
            || ReferenceEquals(open.Root, message)
            || open.Root.MessageId == message.MessageId
            || open.Replies.Any(reply => ReferenceEquals(reply, message)
                || (message.MessageId is not null && reply is MessageItemViewModel item && item.MessageId == message.MessageId))
            ? open
            : null;
    }

    internal void RebindOpenThreadRoots()
    {
        foreach (var open in InlineThreads)
        {
            if (ResolveTimelineLocation(open.RootId) is not { } location)
            {
                continue;
            }

            if (location.Target is MessageItemViewModel root && !ReferenceEquals(open.Root, root))
            {
                var wasTarget = ReferenceEquals(ReplyTarget, open.Root);
                open.RebindRoot(root);
                if (wasTarget)
                {
                    ReplyTarget = root;
                }
            }

            open.TimelineRoot = location.Outer;
        }
    }

    /// <summary>Independent quote cards queued above the composer; formatted into Markdown only when sent.</summary>
    public ObservableCollection<ComposerQuoteViewModel> PendingQuotes { get; } = [];

    public bool HasPendingQuotes => PendingQuotes.Count > 0;

    public ICommand RemoveQuoteCommand { get; }

    public void RemoveQuote(ComposerQuoteViewModel quote) => PendingQuotes.Remove(quote);

    private void InsertQuote(MessageItemViewModel message)
    {
        var quote = FormatQuote(message);
        if (string.IsNullOrEmpty(quote))
        {
            return;
        }

        PendingQuotes.Add(new ComposerQuoteViewModel(message.MessageId, message.AuthorName, message.Body, quote));
        ComposerQuoteInserted?.Invoke();
    }

    internal static string ComposeQuotedBody(IReadOnlyList<ComposerQuoteViewModel> quotes, string userDraft)
    {
        if (quotes.Count == 0)
        {
            return userDraft;
        }

        var quotedBlock = string.Join("\n\n", quotes.Select(item => item.FormattedMarkdown.TrimEnd('\n')));
        return string.IsNullOrEmpty(userDraft)
            ? quotedBlock
            : quotedBlock + "\n\n" + userDraft;
    }

    private void RestorePendingQuotes(IReadOnlyList<ComposerQuoteViewModel> quotes)
    {
        if (quotes.Count == 0) return;
        var insertAt = 0;
        foreach (var quote in quotes)
        {
            if (PendingQuotes.Any(existing => existing.QuoteId == quote.QuoteId)) continue;
            PendingQuotes.Insert(insertAt++, quote);
        }
    }

    internal static string FormatQuote(MessageItemViewModel message, string? selectedText = null)
    {
        var body = (selectedText ?? message.Body ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim('\n');
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        var lines = new List<string>();
        var sender = message.AuthorName?.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (!string.IsNullOrEmpty(sender))
        {
            lines.Add("> " + Loc.F("Chat.0810", sender));
        }

        foreach (var line in body.Split('\n'))
        {
            lines.Add(line.Length == 0 ? ">" : "> " + line);
        }

        return string.Join("\n", lines) + "\n\n";
    }

    /// <summary>Opens a stored message's thread; set by the live connection, null for demo groups.</summary>
    public Func<MessageItemViewModel, Task>? ThreadOpener { get; set; }

    internal Func<MemberViewModel, CloneFriendViewModel?>? CloneFriendProvider { get; set; }

    internal bool CanCloneMember(MemberViewModel? member) => !IsTaskConversation && CanSend
        && CloneFriendProvider is not null && Branches is { IsSupported: true, ViewedBranchId: not null }
        && FindCurrentMember(member) is { AgentId: not null, MembershipId: not null };

    internal CloneFriendViewModel? CreateCloneFriendViewModel(MemberViewModel member) =>
        FindCurrentMember(member) is { } current && CanCloneMember(current) ? CloneFriendProvider?.Invoke(current) : null;

    private Func<Guid, Task<string?>>? removeMember;

    internal Func<Guid, Task<string?>>? RemoveMemberHandler
    {
        get => removeMember;
        set
        {
            if (removeMember == value) return;
            removeMember = value;
            OnPropertyChanged(nameof(CanRemoveMembers));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool CanRemoveMembers => CanManageConversation && !IsDirect && !IsTaskConversation && removeMember is not null;

    internal bool CanRemoveMember(MemberViewModel? member) =>
        CanRemoveMembers && FindCurrentMember(member)?.AgentId is not null;

    internal Task<string?> RemoveMemberAsync(MemberViewModel member) =>
        FindCurrentMember(member) is { AgentId: { } agentId } current && CanRemoveMember(current) && removeMember is { } remove
            ? remove(agentId)
            : Task.FromResult<string?>(Loc.T("Shell.0049"));

    internal void RefreshMentionScope() => OnPropertyChanged(nameof(MentionMembers));


    public ICommand CancelReplyCommand { get; }

    internal Action<string> CopyToClipboard { get; set; } = TryCopy;
    public ICommand CopyCommand { get; }

    public ICommand QuoteCommand { get; }

    // Member menus have no message of their own. Freeze the latest loaded public row when the draft opens.
    internal Guid? LatestPublicMessageId()
    {
        Guid? latest = null;
        var time = DateTimeOffset.MinValue;
        foreach (var item in Items.Concat(InlineThreads.SelectMany(thread => thread.Replies)))
        {
            var (id, at) = item switch
            {
                MessageItemViewModel { MessageId: { } stored } message => (stored, message.ChatTime),
                InteractionCardViewModel card => (card.MessageId, card.CreatedAt),
                DecisionCardViewModel card => (card.MessageId, card.CreatedAt),
                _ => (Guid.Empty, default)
            };
            if (id == Guid.Empty || at < time) continue;
            latest = id;
            time = at;
        }
        return latest;
    }

    public ICommand OpenMemberCommand { get; }

    public override string ToString() => AccessibleName;

    /// <summary>Clears the conversation before a fresh first screen.</summary>
    public void ResetTimeline(Guid? branchId = null)
    {
        Items.Clear();
        lastItemDate = null;
        timelineFolderBranchId = branchId;
        RaiseFolderLock();
    }

    /// <summary>Appends an item, joining consecutive messages from the same author into one visual group.</summary>
    public void Append(ChatItemViewModel item)
    {
        if (item is MessageItemViewModel message)
        {
            message.IsGroupStart = StartsGroup(Items.LastOrDefault(), message);
        }

        Items.Add(item);
    }

    /// <summary>Appends a dated item at the end of the timeline, inserting a day label ("今天" / "昨天" / date) when needed.</summary>
    public void AppendTimeline(ChatItemViewModel item, DateTimeOffset at)
    {
        var date = at.ToLocalTime().Date;
        if (lastItemDate != date)
        {
            Items.Add(new DayDividerViewModel(date));
            lastItemDate = date;
        }

        Append(item);
    }

    /// <summary>Inserts a server item chronologically when recovering an earlier gap, leaving trailing items (e.g. clock-skewed local sends) at the tail.</summary>
    internal void InsertTimelineChronologically(ChatItemViewModel item, DateTimeOffset at)
    {
        var insertAt = 0;
        while (insertAt < Items.Count && (CreatedAtOf(Items[insertAt]) is not { } existingAt || existingAt <= at))
        {
            insertAt++;
        }

        if (insertAt == Items.Count)
        {
            AppendTimeline(item, at);
            return;
        }

        var date = at.ToLocalTime().Date;
        while (insertAt > 0 && Items[insertAt - 1] is DayDividerViewModel divider && divider.Date != date)
        {
            insertAt--;
        }

        DayDividerViewModel? precedingDivider = null;
        for (var i = insertAt - 1; i >= 0; i--)
        {
            if (Items[i] is DayDividerViewModel existingDivider)
            {
                precedingDivider = existingDivider;
                break;
            }
        }
        if (precedingDivider is null || precedingDivider.Date != date)
        {
            Items.Insert(insertAt++, new DayDividerViewModel(date));
        }

        var before = insertAt > 0 ? Items[insertAt - 1] : null;
        if (item is MessageItemViewModel message)
        {
            message.IsGroupStart = StartsGroup(before, message);
        }
        Items.Insert(insertAt, item);
        if (insertAt + 1 < Items.Count && Items[insertAt + 1] is MessageItemViewModel after)
        {
            after.IsGroupStart = StartsGroup(item, after);
        }
    }

    internal static DateTimeOffset? CreatedAtOf(ChatItemViewModel item) => item switch
    {
        MessageItemViewModel message => message.ServerCreatedAt ?? message.CreatedAt,
        InteractionCardViewModel interaction => interaction.CreatedAt,
        DecisionCardViewModel decision => decision.CreatedAt,
        TaskCardViewModel task => task.CreatedAt,
        _ => null
    };

    /// <summary>True while an older page is being inserted above the current history.</summary>
    internal bool IsPrependingHistory { get; private set; }

    /// <summary>Raised once after a batched <see cref="PrependTimeline"/> finishes updating <see cref="Items"/> and <see cref="TimelineItems"/>.</summary>
    internal event Action? HistoryPrependCompleted;

    /// <summary>
    /// Inserts older history (oldest first) right after <paramref name="afterIndex"/>, keeping day labels
    /// unique at the junction and regrouping the first message that used to be on top.
    /// </summary>
    public void PrependTimeline(IReadOnlyList<(ChatItemViewModel Item, DateTimeOffset At)> older, int afterIndex)
    {
        if (older.Count == 0)
        {
            return;
        }

        IsPrependingHistory = true;
        try
        {
            var insertAt = afterIndex + 1;
            var junction = insertAt < Items.Count ? Items[insertAt] : null;
            DateTime? previousDate = null;
            ChatItemViewModel? previousItem = null;
            foreach (var (item, at) in older)
            {
                var date = at.ToLocalTime().Date;
                if (previousDate != date)
                {
                    Items.Insert(insertAt++, new DayDividerViewModel(date));
                    previousDate = date;
                    previousItem = null;
                }

                if (item is MessageItemViewModel message)
                {
                    message.IsGroupStart = StartsGroup(previousItem, message);
                }

                Items.Insert(insertAt++, item);
                previousItem = item;
            }

            // The old top started with its own day label; drop it when the inserted block ends on the same day.
            if (junction is DayDividerViewModel divider && divider.Date == previousDate)
            {
                Items.Remove(divider);
                if (insertAt < Items.Count && Items[insertAt] is MessageItemViewModel first)
                {
                    first.IsGroupStart = StartsGroup(previousItem, first);
                }
            }

            lastItemDate ??= previousDate;
        }
        finally
        {
            try
            {
                RebuildApprovalRuns();
            }
            finally
            {
                IsPrependingHistory = false;
            }
        }

        HistoryPrependCompleted?.Invoke();
    }

    /// <summary>The day turned: "今天" becomes "昨天" and so on, in labels and in the group list's time.</summary>
    public void RefreshDayLabels()
    {
        foreach (var divider in Items.OfType<DayDividerViewModel>())
        {
            divider.Refresh();
        }

        OnPropertyChanged(nameof(LastTimeText));
        OnPropertyChanged(nameof(LastActivityAt));
    }

    public static string DayLabel(DateTime date)
    {
        var today = DateTime.Today;
        if (date == today)
        {
            return Loc.T("Shell.0050");
        }

        if (date == today.AddDays(-1))
        {
            return Loc.T("Shell.0044");
        }

        return date.Year == today.Year
            ? date.ToString(Loc.T("Shell.0051"), CultureInfo.InvariantCulture)
            : date.ToString(Loc.T("Shell.0052"), CultureInfo.InvariantCulture);
    }

    internal static bool StartsGroup(ChatItemViewModel? previous, MessageItemViewModel message) =>
        previous is not MessageItemViewModel last
        || last.Author != message.Author
        || last.AuthorConnectorName != message.AuthorConnectorName
        || message.CreatedAt - last.CreatedAt > GroupingWindow
        || message.ReplyToText is not null;

    // ---- Conversation branches (conversation-branches.md) and the direct chat's model pill ------------------

    private ConversationBranchesViewModel? branches;
    private readonly HashSet<Guid> deletedBranchReferences = [];
    private RouteModelPickerViewModel? modelPicker;
    private string? branchNotice;
    private bool branchNoticeIsLimit;
    private string? branchReferenceWarning;

    /// <summary>Branches of a service conversation; null for demo groups (the header button stays hidden).</summary>
    public ConversationBranchesViewModel? Branches => branches;

    public void SetBranches(ConversationBranchesViewModel? value)
    {
        if (ReferenceEquals(branches, value)) return;
        branches?.Dispose();
        if (branches is not null)
        {
            branches.PropertyChanged -= OnBranchesChanged;
            branches.BranchDeleted -= OnBranchDeleted;
            branches.SessionStateChanged -= RefreshWorkspaceFailures;
        }
        branches = value;
        if (value is not null)
        {
            value.PropertyChanged += OnBranchesChanged;
            value.BranchDeleted += OnBranchDeleted;
            value.SessionStateChanged += RefreshWorkspaceFailures;
        }
        deletedBranchReferences.Clear();
        BranchReferences.Clear();
        BranchNotice = null;
        OnPropertyChanged(nameof(Branches));
        RefreshSideQuestionRecipient();
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(HeaderTitle));
        ObserveLiveRailBranches(value);
        ResetRailBranchTipFromLive(value);
        RaiseRailBranches();
        OnPropertyChanged(nameof(ShowsEmptyBranch));
        OnPropertyChanged(nameof(EmptyBranchText));
        TrackFolderLockBranches(value);
        RefreshWorkspaceFailures();
    }

    public event Action<int>? DecisionRulesChanged;
    public event Action? ViewedBranchChanged;

    internal void NotifyDecisionRulesChanged(int version) => DecisionRulesChanged?.Invoke(version);

    private void OnBranchesChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ConversationBranchesViewModel.ViewedBranchId) or nameof(ConversationBranchesViewModel.IsListLoaded))
        {
            RefreshSideQuestionRecipient();
            SyncViewedBranchLiveTraceSummary();
        }
        if (args.PropertyName == nameof(ConversationBranchesViewModel.HasNoBranches))
        {
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(ShowsEmptyBranch));
            sendCommand?.RaiseCanExecuteChanged();
        }
        if (args.PropertyName == nameof(ConversationBranchesViewModel.ViewedBranchId))
        {
            ReconcileBranchReferences();
            InvalidateAvailableExtensions(clearItems: false);
            RaiseRailBranches();
            RaiseFolderLock();
            RaiseViewedWorkspacePath();
            RefreshWorkspaceFailures();
            ViewedBranchChanged?.Invoke();
        }
        if (args.PropertyName == nameof(ConversationBranchesViewModel.IsListLoaded))
        {
            railBranchTipPreferStandalone = false;
            RaiseFolderLock();
            RaiseRailBranches();
            RefreshWorkspaceFailures();
        }
        if (args.PropertyName is nameof(ConversationBranchesViewModel.ActiveTitle)
            or nameof(ConversationBranchesViewModel.ViewedBranch)
            or nameof(ConversationBranchesViewModel.ViewedBranchId)
            or nameof(ConversationBranchesViewModel.IsSupported)
            or nameof(ConversationBranchesViewModel.IsListLoaded)
            or null or "")
        {
            OnPropertyChanged(nameof(HeaderTitle));
        }
        if (args.PropertyName is nameof(ConversationBranchesViewModel.ActiveTitle) or nameof(ConversationBranchesViewModel.IsSupported)
            or nameof(ConversationBranchesViewModel.BranchRevision))
        {
            if (args.PropertyName == nameof(ConversationBranchesViewModel.IsSupported)) ResetRailBranchTipFromLive(branches);
            RaiseRailBranchTip();
        }
        if (args.PropertyName is nameof(ConversationBranchesViewModel.ActiveTitle)
            or nameof(ConversationBranchesViewModel.IsSupported)
            or nameof(ConversationBranchesViewModel.IsListLoaded)
            or nameof(ConversationBranchesViewModel.BranchRevision)
            or nameof(ConversationBranchesViewModel.ViewedBranch)
            or nameof(ConversationBranchesViewModel.ViewedBranchId)
            or nameof(ConversationBranchesViewModel.IsViewingPrimary)
            or null or "")
        {
            OnPropertyChanged(nameof(ShowsEmptyBranch));
            OnPropertyChanged(nameof(EmptyBranchText));
        }
    }

    private void OnBranchDeleted(Guid branchId)
    {
        deletedBranchReferences.Add(branchId);
        var removed = BranchReferences.Where(reference => reference.BranchId == branchId).ToArray();
        foreach (var reference in removed) BranchReferences.Remove(reference);
        if (removed.Length > 0) BranchNotice = Loc.T("Shell.0053");
    }

    /// <summary>Model &amp; effort settings for direct chats (kept for route picker binding &amp; legacy direct fallback).</summary>
    public RouteModelPickerViewModel? ModelPicker => modelPicker;

    public void SetModelPicker(RouteModelPickerViewModel? value)
    {
        if (ReferenceEquals(modelPicker, value)) return;
        if (modelPicker is not null) modelPicker.PropertyChanged -= OnDirectModelPickerChanged;
        modelPicker?.Dispose();
        modelPicker = value;
        if (modelPicker is not null) modelPicker.PropertyChanged += OnDirectModelPickerChanged;
        OnPropertyChanged(nameof(ModelPicker));
        OnPropertyChanged(nameof(HasModelPicker));
        OnPropertyChanged(nameof(ModelChangeNotice));
        ModelSwitchStateChanged?.Invoke();
        RouteModelPickersInvalidated?.Invoke();
    }

    private void OnDirectModelPickerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(RouteModelPickerViewModel.HasRoute) or nameof(RouteModelPickerViewModel.MembershipId) or null or "")
        {
            OnPropertyChanged(nameof(HasModelPicker));
            RouteModelPickersInvalidated?.Invoke();
        }
        if (args.PropertyName is null or "" or nameof(RouteModelPickerViewModel.ModelChangeProblem)
            or nameof(RouteModelPickerViewModel.IsSwitchingModel)
            or nameof(RouteModelPickerViewModel.PendingModelSwitchTip)
            or nameof(RouteModelPickerViewModel.IsWaitingForIdle))
        {
            OnPropertyChanged(nameof(ModelChangeNotice));
            ModelSwitchStateChanged?.Invoke();
        }
    }

    /// <summary>@branch references waiting in the composer, shown as inline chips; sent as context_branch_ids in this order.</summary>
    public ObservableCollection<BranchReferenceViewModel> BranchReferences { get; } = [];

    public bool HasBranchReferences => BranchReferences.Count > 0;

    /// <summary>A branch without messages yet (e.g. just created): the timeline says so instead of looking broken.</summary>
    public bool ShowsEmptyBranch => Branches is { IsSupported: true, HasNoBranches: false, IsListLoaded: true, ViewedBranch: { } viewed }
        && (Branches.BranchRevision > 1 || !viewed.IsActive)
        && !IsHistoryLoading
        && !Items.Any(item => item is not HistoryEdgeViewModel and not DayDividerViewModel);

    public string EmptyBranchText => Branches?.ViewedBranch?.IsSideQuestion == true
        ? Loc.T("Chat.SideQuestion.Empty") : Loc.F("Shell.0055", Branches?.ActiveTitle ?? Loc.T("Shell.0054"));

    public ICommand RemoveBranchReferenceCommand { get; }

    public ICommand DismissBranchNoticeCommand { get; }

    /// <summary>Why a send did not go (the conversation moved to another branch) or a reference was not added.</summary>
    public string? BranchNotice
    {
        get => branchNotice;
        set
        {
            if (SetProperty(ref branchNotice, value))
            {
                if (value is null) branchNoticeIsLimit = false;
                OnPropertyChanged(nameof(HasBranchNotice));
            }
        }
    }

    public bool HasBranchNotice => BranchNotice is not null;

    /// <summary>"XX 的接收端不支持读取分支上下文" for referenced recipients; informative, never blocks sending (§7.4).</summary>
    public string? BranchReferenceWarning
    {
        get => branchReferenceWarning;
        private set { if (SetProperty(ref branchReferenceWarning, value)) OnPropertyChanged(nameof(HasBranchReferenceWarning)); }
    }

    public bool HasBranchReferenceWarning => BranchReferenceWarning is not null;

    /// <summary>Adds an @branch chip (other branches than the one being sent to, up to the per-message limit); false with a notice otherwise.</summary>
    public bool AddBranchReference(Guid branchId, string title)
    {
        if (Branches is not { } known || !known.IsSupported) return false;
        if (deletedBranchReferences.Contains(branchId) || known.IsListLoaded && known.TitleOf(branchId) is null)
        {
            BranchNotice = Loc.T("Shell.0056");
            return false;
        }
        if (branchId == known.ViewedBranchId)
        {
            BranchNotice = Loc.T("Shell.0057");
            return false;
        }
        if (BranchReferences.Any(item => item.BranchId == branchId)) return true;
        if (BranchReferences.Count >= known.ContextLimit)
        {
            branchNoticeIsLimit = true;
            BranchNotice = Loc.F("Shell.0058", known.ContextLimit);
            return false;
        }
        BranchReferences.Add(new BranchReferenceViewModel(branchId, title));
        if (branchNoticeIsLimit) { branchNoticeIsLimit = false; BranchNotice = null; }
        return true;
    }

    public void RemoveBranchReference(BranchReferenceViewModel reference)
    {
        BranchReferences.Remove(reference);
        if (branchNoticeIsLimit) { branchNoticeIsLimit = false; BranchNotice = null; }
    }

    /// <summary>After the view moved, chips that now point at the shown branch (or a vanished one) are dropped with a note.</summary>
    public void ReconcileBranchReferences()
    {
        if (Branches is not { } known) return;
        var unavailable = BranchReferences.Where(item => deletedBranchReferences.Contains(item.BranchId)
            || known.IsListLoaded && known.TitleOf(item.BranchId) is null).ToList();
        var stale = BranchReferences.Where(item => item.BranchId == known.ViewedBranchId || unavailable.Contains(item)).ToList();
        foreach (var item in stale) BranchReferences.Remove(item);
        if (unavailable.Count > 0) BranchNotice = Loc.T("Shell.0060");
        else if (stale.Count > 0) BranchNotice = Loc.T("Shell.0061");
        RefreshBranchReferenceWarning();
    }

    /// <summary>Recomputed when chips or members change: who will not read the referenced transcript.</summary>
    public void RefreshBranchReferenceWarning()
    {
        if (BranchReferences.Count == 0)
        {
            BranchReferenceWarning = null;
            return;
        }
        var recipients = IsDirect && DirectFriend is { } friend ? [friend] : Members;
        var unsupported = recipients.Where(member => member.ParticipationConnectorId is not null && member.Receiver.HasReport && !member.Receiver.SupportsConversationBranches)
            .Select(member => member.Name).ToList();
        BranchReferenceWarning = unsupported.Count == 0 ? null
            : Loc.F("Shell.0062", ConversationBranchesViewModel.Join(unsupported));
    }

    /// <summary>
    /// A send rejected with BRANCH_CONFLICT (the branch changed under it, e.g. a reply target in another branch): drop the
    /// local bubble and put the text, chips and attachments back so nothing typed is lost, then tell the user.
    /// </summary>
    internal void RestoreAfterBranchConflict(MessageItemViewModel message)
    {
        RestoreSendToComposer(message);
        BranchNotice = Loc.T("Shell.0063");
        ComposerFocusRequested?.Invoke();
        _ = Branches?.RefreshAsync();
    }

    internal void RestoreDetachedSend(MessageItemViewModel message)
    {
        if (message.AttachmentCommitUnconfirmed)
        {
            RetainDetachedAttachmentSend(message);
            return;
        }

        RestoreSendToComposer(message);
        BranchNotice = Loc.T("Shell.0064");
        ComposerFocusRequested?.Invoke();
    }

    private void RestoreAfterCanceledUpload(MessageItemViewModel message, MessageItemViewModel? replyTarget)
    {
        RestoreSendToComposer(message);
        if (replyTarget is not null && ReplyTarget is null) ReplyTarget = replyTarget;
        Composer.Notice = string.IsNullOrWhiteSpace(message.SendError)
            ? Loc.T("Shell.0065")
            : message.SendError;
        ComposerFocusRequested?.Invoke();
    }

    private void RestoreSendToComposer(MessageItemViewModel message)
    {
        if (message.IsRecoveredToComposer) return;
        message.IsRecoveredToComposer = true;
        Items.Remove(message);
        var bodyToRestore = message.ComposerQuotes.Count > 0 ? message.ComposerDraftBody : message.Body;
        if (!string.IsNullOrWhiteSpace(bodyToRestore))
            Draft = string.IsNullOrWhiteSpace(Draft) ? bodyToRestore : bodyToRestore + Environment.NewLine + Draft;
        RestorePendingQuotes(message.ComposerQuotes);
        foreach (var reference in message.ContextBranchReferences)
            if (BranchReferences.All(item => item.BranchId != reference.BranchId) && Branches?.ViewedBranchId != reference.BranchId
                && !deletedBranchReferences.Contains(reference.BranchId)
                && !(Branches is { IsListLoaded: true } known && known.TitleOf(reference.BranchId) is null)
                && BranchReferences.Count < (Branches?.ContextLimit ?? 0))
                BranchReferences.Add(reference);
        foreach (var ext in message.ExtensionReferences) AddExtensionReference(ext);
        if (message.Outgoing.Count > 0) Composer.Restore(message.Outgoing);
    }

    /// <summary>Structured @mcp / @skill chips attached to the next message (max 16, never wakes friends).</summary>
    public ObservableCollection<ExtensionReferenceViewModel> ExtensionReferences { get; } = [];
    public bool HasExtensionReferences => ExtensionReferences.Count > 0;
    public ICommand RemoveExtensionReferenceCommand { get; }

    private static readonly TimeSpan ExtensionsCacheTtl = TimeSpan.FromSeconds(15);
    private IReadOnlyList<ExtensionReferenceViewModel> availableExtensions = [];
    private bool extensionsLoaded;
    private DateTimeOffset extensionsLoadedAt;
    private bool supportsUnifiedExtensions;
    private bool supportsLocalExtensionMentions;
    private bool supportsBuiltinExtensionMentions;
    private string? activeExtensionNotice;
    private string? activeLocalShortcutNotice;
    private long extensionsGeneration;
    private long appliedExtensionsGeneration;
    private Task<bool>? inFlightExtensionsLoad;
    private long inFlightExtensionsGeneration;
    private Func<Task<IReadOnlyList<ExtensionReferenceViewModel>>>? loadAvailableExtensions;

    public IReadOnlyList<ExtensionReferenceViewModel> AvailableExtensions => availableExtensions;
    public bool ExtensionsLoaded => extensionsLoaded;
    public bool NeedsExtensionsRefresh => !extensionsLoaded || (clock.GetUtcNow() - extensionsLoadedAt) >= ExtensionsCacheTtl;
    internal bool CanLoadExtensions => SupportsLocalExtensionMentions && loadAvailableExtensions is not null;

    public Func<Task<IReadOnlyList<ExtensionReferenceViewModel>>>? LoadAvailableExtensions
    {
        get => loadAvailableExtensions;
        set
        {
            if (ReferenceEquals(loadAvailableExtensions, value)) return;
            loadAvailableExtensions = value;
            extensionsGeneration++;
            inFlightExtensionsLoad = null;
            inFlightExtensionsGeneration = 0;
        }
    }

    /// <summary>True when connected to a Hub supporting unified extensions; hides legacy per-session button.</summary>
    public bool SupportsUnifiedExtensions
    {
        get => supportsUnifiedExtensions;
        set
        {
            if (SetProperty(ref supportsUnifiedExtensions, value))
            {
                OnPropertyChanged(nameof(ShowsLegacySessionExtensions));
                UpdateExtensionSelectionNotice();
            }
        }
    }

    /// <summary>True when connected to a read-only local-extensions Hub supporting @ mentions of Receiver-installed extensions.</summary>
    public bool SupportsLocalExtensionMentions
    {
        get => supportsLocalExtensionMentions;
        set
        {
            if (SetProperty(ref supportsLocalExtensionMentions, value))
            {
                if (!value) InvalidateAvailableExtensions(clearItems: true);
                UpdateExtensionSelectionNotice();
            }
        }
    }

    /// <summary>True when connected to a Hub supporting built-in capability @mentions (e.g. web drafts &amp; artifacts).</summary>
    public bool SupportsBuiltinExtensionMentions
    {
        get => supportsBuiltinExtensionMentions;
        set
        {
            if (SetProperty(ref supportsBuiltinExtensionMentions, value))
                UpdateExtensionSelectionNotice();
        }
    }

    /// <summary>Legacy per-session exclusive extension selector; shown only for older Hubs without unified_extensions.</summary>
    public bool ShowsLegacySessionExtensions => WorkspaceSessions is not null && !SupportsUnifiedExtensions;

    public void InvalidateAvailableExtensions(bool clearItems = false)
    {
        extensionsGeneration++;
        inFlightExtensionsLoad = null;
        inFlightExtensionsGeneration = 0;
        extensionsLoaded = false;
        extensionsLoadedAt = default;
        if (clearItems)
        {
            appliedExtensionsGeneration = 0;
            availableExtensions = [];
            OnPropertyChanged(nameof(AvailableExtensions));
        }
    }

    public void SetAvailableExtensions(IReadOnlyList<ExtensionReferenceViewModel> items)
    {
        var generation = ++extensionsGeneration;
        inFlightExtensionsLoad = null;
        inFlightExtensionsGeneration = 0;
        ApplyAvailableExtensionsCore(items, generation);
    }

    private void ApplyAvailableExtensionsCore(IReadOnlyList<ExtensionReferenceViewModel>? items, long generation)
    {
        availableExtensions = SupportsLocalExtensionMentions ? (items ?? []) : [];
        extensionsLoaded = SupportsLocalExtensionMentions;
        extensionsLoadedAt = extensionsLoaded ? clock.GetUtcNow() : default;
        appliedExtensionsGeneration = extensionsLoaded ? generation : 0;
        // Keep user-selected chips and draft intact; warn and block sending if any chip is stale/unavailable.
        UpdateExtensionSelectionNotice();
        OnPropertyChanged(nameof(AvailableExtensions));
    }

    public Task EnsureExtensionsLoadedAsync(bool forceRefresh = false) =>
        RefreshExtensionsIfNeededAsync(forceRefresh);

    internal Task<bool> RefreshExtensionsIfNeededAsync(bool forceRefresh = false)
    {
        if (!SupportsLocalExtensionMentions)
        {
            InvalidateAvailableExtensions(clearItems: true);
            return Task.FromResult(false);
        }

        var loader = loadAvailableExtensions;
        if (loader is null)
        {
            return Task.FromResult(false);
        }

        if (!forceRefresh && !NeedsExtensionsRefresh)
        {
            return Task.FromResult(false);
        }

        if (!forceRefresh && inFlightExtensionsLoad is { IsCompleted: false } existing)
        {
            return existing;
        }

        var generation = ++extensionsGeneration;
        var task = RunExtensionsLoadAsync(loader, generation);
        if (!task.IsCompleted && generation == extensionsGeneration)
        {
            inFlightExtensionsLoad = task;
            inFlightExtensionsGeneration = generation;
        }
        return task;
    }

    private async Task<bool> RunExtensionsLoadAsync(
        Func<Task<IReadOnlyList<ExtensionReferenceViewModel>>> loader,
        long generation)
    {
        try
        {
            var items = await loader();
            if (generation != extensionsGeneration || !SupportsLocalExtensionMentions)
            {
                return await FollowSupersededExtensionsLoadAsync(generation);
            }

            ApplyAvailableExtensionsCore(items, generation);
            return true;
        }
        catch
        {
            // Keep existing list silently; user can retry or open settings.
            return await FollowSupersededExtensionsLoadAsync(generation);
        }
        finally
        {
            if (inFlightExtensionsGeneration == generation)
            {
                inFlightExtensionsLoad = null;
                inFlightExtensionsGeneration = 0;
            }
        }
    }

    private async Task<bool> FollowSupersededExtensionsLoadAsync(long generation)
    {
        if (SupportsLocalExtensionMentions
            && inFlightExtensionsLoad is { IsCompleted: false } newer
            && inFlightExtensionsGeneration > generation)
        {
            return await newer;
        }

        return SupportsLocalExtensionMentions && extensionsLoaded && appliedExtensionsGeneration > generation;
    }

    public bool AddExtensionReference(ExtensionReferenceViewModel reference)
    {
        var existingIndex = -1;
        for (var i = 0; i < ExtensionReferences.Count; i++)
        {
            if (ExtensionReferences[i].Kind == reference.Kind
                && ExtensionReferences[i].Id == reference.Id
                && (reference.IsBuiltin || string.Equals(ExtensionReferences[i].DefinitionVersion, reference.DefinitionVersion, StringComparison.Ordinal)))
            {
                existingIndex = i;
                break;
            }
        }
        if (existingIndex >= 0)
        {
            ExtensionReferences[existingIndex] = reference;
            UpdateExtensionSelectionNotice();
            return true;
        }
        if (ExtensionReferences.Count >= 16) return false;
        ExtensionReferences.Add(reference);
        UpdateExtensionSelectionNotice();
        return true;
    }

    public void RemoveExtensionReference(ExtensionReferenceViewModel reference)
    {
        ExtensionReferences.Remove(reference);
        UpdateExtensionSelectionNotice();
    }

    private IReadOnlyList<ExtensionReferenceViewModel> FindStaleExtensionReferences()
    {
        if (ExtensionReferences.Count == 0 || !extensionsLoaded) return [];
        return ExtensionReferences.Where(chip => !chip.IsBuiltin && !availableExtensions.Any(candidate =>
            candidate.Kind == chip.Kind && candidate.Id == chip.Id && candidate.Version == chip.Version
            && (string.IsNullOrEmpty(chip.DefinitionVersion) || string.Equals(candidate.DefinitionVersion, chip.DefinitionVersion, StringComparison.Ordinal)))).ToList();
    }

    private string? EvaluateExtensionSelectionWarning()
    {
        if (ExtensionReferences.Count == 0) return null;
        if (ExtensionReferences.Any(item => item.IsBuiltin) && !SupportsBuiltinExtensionMentions)
            return Loc.T("Conn.0106");
        if (ExtensionReferences.Any(item => !item.IsBuiltin) && !SupportsLocalExtensionMentions)
            return Loc.T("Conn.0008");
        var stale = FindStaleExtensionReferences();
        if (stale.Count == 0) return null;
        var names = string.Join("、", stale.Select(item => item.DisplayName));
        return Loc.F("Shell.0066", names);
    }

    private void UpdateExtensionSelectionNotice()
    {
        var warning = EvaluateExtensionSelectionWarning();
        if (warning is not null)
        {
            activeExtensionNotice = warning;
            Composer.Notice = warning;
        }
        else if (activeExtensionNotice is not null && string.Equals(Composer.Notice, activeExtensionNotice, StringComparison.Ordinal))
        {
            activeExtensionNotice = null;
            Composer.Notice = null;
        }
        else
        {
            activeExtensionNotice = null;
        }
    }

    /// <summary>Pictures and files waiting in this conversation's composer; sent with the next message.</summary>
    public ComposerAttachmentsViewModel Composer { get; }

    private sealed record PendingThreadReply(MessageItemViewModel Target, string Text, string UserDraft,
        IReadOnlyList<ComposerQuoteViewModel> Quotes,
        IReadOnlyList<OutgoingAttachment> Outgoing, IReadOnlyList<MessageAttachmentViewModel> Shown,
        IReadOnlyList<Branches.BranchReferenceViewModel> References,
        IReadOnlyList<ExtensionReferenceViewModel> Extensions, ComposerMessageSent? OnSent);

    private MessageItemViewModel? openingThreadTarget;
    private PendingThreadReply? pendingThreadReply;

    private async Task OpenReplyThreadAsync(Func<MessageItemViewModel, Task> open, MessageItemViewModel target)
    {
        openingThreadTarget = target;
        try { await open(target); }
        finally
        {
            if (ReferenceEquals(openingThreadTarget, target)) openingThreadTarget = null;
            CompletePendingThreadReply(target);
        }
    }

    private void CompletePendingThreadReply(MessageItemViewModel target)
    {
        if (pendingThreadReply is not { } pending || !ReferenceEquals(pending.Target, target)) return;
        pendingThreadReply = null;
        if (ReferenceEquals(ReplyTarget, target) && ThreadFor(target) is { CanSendNow: true } open)
        {
            open.ReplyTarget = ReferenceEquals(target, open.Root) ? null : target;
            open.Send(pending.Text, pending.Outgoing, pending.Shown, pending.References, pending.OnSent, pending.Extensions,
                pending.UserDraft, pending.Quotes);
            ReplyTarget = null;
            Composer.Notice = null;
            return;
        }
        RestorePendingThreadReply(pending, Loc.T("Shell.0067"));
    }

    private void RestorePendingThreadReply(string? notice)
    {
        if (pendingThreadReply is not { } pending) return;
        pendingThreadReply = null;
        RestorePendingThreadReply(pending, notice);
    }

    private void RestorePendingThreadReply(PendingThreadReply pending, string? notice)
    {
        var bodyToRestore = pending.Quotes.Count > 0 ? pending.UserDraft : pending.Text;
        if (!string.IsNullOrWhiteSpace(bodyToRestore))
            Draft = string.IsNullOrWhiteSpace(Draft) ? bodyToRestore : bodyToRestore + Environment.NewLine + Draft;
        RestorePendingQuotes(pending.Quotes);
        foreach (var reference in pending.References)
            if (BranchReferences.All(item => item.BranchId != reference.BranchId) && Branches?.ViewedBranchId != reference.BranchId
                && !deletedBranchReferences.Contains(reference.BranchId)
                && !(Branches is { IsListLoaded: true } known && known.TitleOf(reference.BranchId) is null)
                && BranchReferences.Count < (Branches?.ContextLimit ?? 0))
                BranchReferences.Add(reference);
        foreach (var ext in pending.Extensions) AddExtensionReference(ext);
        if (pending.Outgoing.Count > 0) Composer.Restore(pending.Outgoing);
        Composer.Notice = notice;
    }

    internal void SendFromComposer(ComposerMessageSent onSent) => Send(onSent);

    private void Send(ComposerMessageSent? onSent = null)
    {
        if (!CanSend || !HasRequiredRecipient || (string.IsNullOrWhiteSpace(Draft) && !Composer.HasReady && !HasPendingQuotes)) return;
        if (!Composer.IsSendable)
        {
            Composer.ExplainBlockedSend();
            return;
        }
        if (EvaluateExtensionSelectionWarning() is { } extWarning)
        {
            activeExtensionNotice = extWarning;
            Composer.Notice = extWarning;
            return;
        }
        if (KeyVaultShortcutText.ContainsCommand(Draft))
        {
            activeLocalShortcutNotice = Loc.T("Chat.0808");
            Composer.Notice = activeLocalShortcutNotice;
            return;
        }

        var userDraft = Draft.Trim();
        var quotes = PendingQuotes.ToArray();
        var text = ComposeQuotedBody(quotes, userDraft);
        if (SideQuestionRecipientId is { } selected && TextMentions(text).Any(id => id != selected))
        {
            BranchNotice = Loc.T("Chat.SideQuestion.OnlyRecipient");
            return;
        }
        // Answering into a thread: the open thread's own pipeline sends it as a reply (with the reply it answers,
        // if any), and it appears as an indented bubble under the root.
        if (ReplyTarget is { } target && ThreadFor(target) is { } open)
        {
            open.ReplyTarget = ReferenceEquals(target, open.Root) ? null : target;
            if (open.CanSendNow && Composer.Take() is var forThread)
            {
                open.Send(text, forThread?.Outgoing ?? [], forThread?.Shown ?? [], BranchReferences.ToArray(), onSent, ExtensionReferences.ToArray(),
                    userDraft, quotes);
                BranchReferences.Clear();
                ExtensionReferences.Clear();
                PendingQuotes.Clear();
                Draft = string.Empty;
                ReplyTarget = null;
            }

            return;
        }

        // The thread for a stored target is still opening: queue the reply for that thread rather than
        // dropping the Enter keypress or letting a reply fall into the main timeline.
        if (ReplyTarget is { MessageId: not null } pendingTarget && ThreadOpener is { } opener)
        {
            if (pendingThreadReply is null && Composer.Take() is var queued)
            {
                pendingThreadReply = new PendingThreadReply(pendingTarget, text, userDraft, quotes,
                    queued?.Outgoing ?? [], queued?.Shown ?? [], BranchReferences.ToArray(), ExtensionReferences.ToArray(), onSent);
                BranchReferences.Clear();
                ExtensionReferences.Clear();
                PendingQuotes.Clear();
                Draft = string.Empty;
                Composer.Notice = Loc.T("Shell.0068");
                if (!ReferenceEquals(openingThreadTarget, pendingTarget)) _ = OpenReplyThreadAsync(opener, pendingTarget);
            }
            return;
        }
        var taken = Composer.Take();
        var message = new MessageItemViewModel(null, text, DateTimeOffset.Now, SendState.Pending)
        {
            IsNew = true,
            ReplyToText = ReplyPreview,
            MentionIds = ResolveMentions(text),
            IsFirstSideQuestion = GroupSideQuestion is { SideQuestionRecipientAgentId: null },
            Attachments = taken?.Shown ?? [],
            Outgoing = taken?.Outgoing ?? [],
            ContextBranchReferences = BranchReferences.ToArray(),
            ExtensionReferences = ExtensionReferences.ToArray(),
            ComposerDraftBody = userDraft,
            ComposerQuotes = quotes,
            // branch-sessions.md §4.1: the branch on screen is the target; captured once so a retry targets the same one.
            ExpectedBranchId = Branches is { IsSupported: true } shown ? shown.ViewedBranchId : null
        };
        BranchReferences.Clear();
        ExtensionReferences.Clear();
        PendingQuotes.Clear();
        BranchNotice = null;
        bool CanRetry() => CanSend && message.IsFailed
            && (!message.IsFirstSideQuestion || !message.IsRecoveredToComposer
                && message.ExpectedBranchId == GroupSideQuestion?.BranchId
                && message.MentionIds is [var target] && target == SideQuestionRecipientId);
        message.RetryCommand = new RelayCommand(parameter =>
        {
            if (CanRetry()) StartMessageDelivery(message, parameter as ComposerMessageSent);
        }, _ => CanRetry());
        Draft = string.Empty;
        ReplyTarget = null;
        StartMessageDelivery(message, onSent, append: true);
    }

    private void StartMessageDelivery(MessageItemViewModel message, ComposerMessageSent? onSent, bool append = false)
    {
        if (onSent is not null)
            onSent(null, message, null);
        else if (TopLevelSentWithoutComposer?.GetInvocationList() is [Action<MessageItemViewModel> observer])
            observer(message);
        if (append) AppendTimeline(message, message.CreatedAt);
        _ = DeliverAsync(message);
    }

    private async Task DeliverAsync(MessageItemViewModel message)
    {
        var side = GroupSideQuestion;
        if (side is not { SideQuestionRecipientAgentId: null } || message.ExpectedBranchId != side.BranchId)
        {
            await DeliverToChannelAsync(message);
            return;
        }

        // A timeout can mean the first send committed. Keep its target visible
        // and fixed through retries, including while a branch refresh is delayed.
        side.IsRecipientLocked = true;
        RefreshSideQuestionRecipient();
        try
        {
            await DeliverToChannelAsync(message);
            if (message.MessageId.HasValue && Branches is { } current) await current.RefreshAsync();
        }
        finally
        {
            if (message.IsRecoveredToComposer && !unconfirmedTimelineMessages.Any(other =>
                other.IsFirstSideQuestion && other.ExpectedBranchId == side.BranchId))
                side.IsRecipientLocked = false;
            RefreshSideQuestionRecipient();
        }
    }

    private Task DeliverToChannelAsync(MessageItemViewModel message) => DeliverAsync(channel, message, Items, RestoreAfterBranchConflict,
        isAttached: () => Items.Contains(message) || message.IsTimelineBuildAttached, onDetachedFailure: RestoreDetachedSend,
        onRestoreDraft: item => RestoreAfterCanceledUpload(item, null),
        onWorkspaceSelectionRequired: RecordPreflightWorkspaceSelection,
        onWorkspaceDeliverySucceeded: ClearPreflightWorkspaceFailure);

    /// <summary>Sends (or re-sends with the same ids) and settles the bubble; shared by the group and its threads.</summary>
    internal static async Task DeliverAsync(IMessageChannel channel, MessageItemViewModel message, IList<ChatItemViewModel> items,
        Action<MessageItemViewModel>? onBranchConflict = null, Func<bool>? isAttached = null,
        Action<MessageItemViewModel>? onDetachedFailure = null, Action<MessageItemViewModel>? onRestoreDraft = null,
        Action<Guid, Guid?, string?>? onWorkspaceSelectionRequired = null, Action<Guid, Guid?>? onWorkspaceDeliverySucceeded = null)
    {
        // A successful send only confirms this client message, not every recipient on its branch.
        // Keep the server-reported membership and branch from a previous preflight rejection of
        // this same message; neither mentions nor the currently viewed branch prove its destination.
        var rejectedMembershipId = message.WorkspaceRecoveryMembershipId;
        var rejectedBranchId = message.WorkspaceRecoveryBranchId;
        void ConfirmWorkspaceDelivery()
        {
            message.SetWorkspaceRecovery(null, null);
            if (rejectedMembershipId is { } membershipId)
                onWorkspaceDeliverySucceeded?.Invoke(membershipId, rejectedBranchId);
        }

        // A stream/page may have confirmed this exact client message before a queued retry runs.
        if (message.MessageId is not null)
        {
            message.SendError = null;
            message.SendState = SendState.Received;
            message.Outgoing = [];
            ConfirmWorkspaceDelivery();
            return;
        }
        message.SendState = SendState.Pending;
        message.SendError = null;
        message.SetWorkspaceRecovery(null, null);
        var outcome = await channel.SendAsync(message);

        // The command result is authoritative; if an event refresh already appended the server copy
        // (or attached this id elsewhere), drop that duplicate.
        message.MessageId ??= outcome.MessageId;
        message.ServerCreatedAt ??= outcome.ServerCreatedAt;
        if (message.MessageId is { } id && items.Contains(message))
        {
            foreach (var duplicate in items.OfType<MessageItemViewModel>().Where(other => other != message && other.MessageId == id).ToList())
            {
                items.Remove(duplicate);
            }
        }

        // A matching server projection is also authoritative: a lost HTTP acknowledgement cannot undo it.
        var confirmed = message.MessageId is not null;
        message.SendError = confirmed ? null : outcome.Error;
        message.SendState = confirmed ? SendState.Received : outcome.State;
        if (confirmed || outcome.State == SendState.Received)
        {
            ConfirmWorkspaceDelivery();
        }
        else if (outcome.State == SendState.Failed)
        {
            var recoveryBranchId = outcome.WorkspaceRecoveryBranchId ?? message.ExpectedBranchId;
            message.SetWorkspaceRecovery(outcome.WorkspaceRecoveryMembershipId,
                outcome.WorkspaceRecoveryMembershipId is not null ? recoveryBranchId : null);
            if (outcome.WorkspaceRecoveryMembershipId is { } recoveryMembershipId)
                onWorkspaceSelectionRequired?.Invoke(recoveryMembershipId, recoveryBranchId, outcome.Error);
        }
        if (outcome.BranchConflict && message.MessageId is null)
        {
            if (onBranchConflict is not null) onBranchConflict(message);
            else message.SendError = Loc.T("Shell.0069");
        }
        else if (!confirmed && outcome.RestoreDraft && onRestoreDraft is not null) onRestoreDraft(message);
        else if (message.MessageId is null && outcome.State == SendState.Failed
            && !(isAttached?.Invoke() ?? items.Contains(message))) onDetachedFailure?.Invoke(message);
        if (message.SendState == SendState.Received)
        {
            // Stored: the outgoing snapshots are no longer needed for a retry.
            message.Outgoing = [];
        }

        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>"@名字" mentions of known members become member ids for the service.</summary>
    internal IReadOnlyList<Guid> ResolveMentions(string text) =>
        SideQuestionRecipientId is { } recipient ? [recipient] : TextMentions(text);

    internal IReadOnlyList<Guid> TextMentions(string text)
    {
        // Same longest-name rule as the highlight, so what is marked is exactly who is notified.
        var mentioned = MentionText.Find(text, MentionText.NamesOf(MentionMembers), fallback: false)
            .Select(span => text.Substring(span.Start + 1, span.Length - 1))
            .ToHashSet(StringComparer.Ordinal);
        return MentionMembers
            .Where(member => member.AgentId is not null && mentioned.Contains(member.Name))
            .Select(member => member.AgentId!.Value)
            .ToList();
    }

    private static void TryCopy(string text)
    {
        // Another process may hold the clipboard briefly; a failed copy must never crash the app.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return;
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                System.Threading.Thread.Sleep(30);
            }
        }
    }

    private string? lastObservedActivityKey;

    private void SyncViewedBranchLiveTraceSummary()
    {
        var viewed = branches?.ViewedBranch ?? RailBranches.FirstOrDefault(item => item.IsViewed);
        if (viewed is null) return;
        if (timelineFolderBranchId is { } timelineBranch && timelineBranch != viewed.BranchId) return;

        string? messageSummary = null;
        DateTimeOffset messageTime = default;
        var hasMessage = false;
        var messageFromUser = false;
        if (LastMessage is { } message)
        {
            var body = FormatLiveBranchSnippet(message);
            if (!string.IsNullOrEmpty(body))
            {
                messageSummary = string.IsNullOrWhiteSpace(message.AuthorName) ? body : $"{message.AuthorName}：{body}";
                messageTime = message.ChatTime;
                hasMessage = true;
                messageFromUser = message.Author is null;
            }
        }

        string? activitySummary = null;
        string? activityKey = null;
        DateTimeOffset activityTime = default;
        var hasActivity = false;
        if (timelineActivities is { Items.Count: > 0 })
        {
            var latestActivity = timelineActivities.Items
                .Where(row => row.View.BranchId == viewed.BranchId || row.View.BranchId == Guid.Empty)
                .OrderByDescending(row => row.View.ObservedAt)
                .ThenByDescending(row => row.View.Sequence)
                .FirstOrDefault();
            if (latestActivity is not null)
            {
                var formatted = FormatLiveActivitySummary(latestActivity);
                if (!string.IsNullOrEmpty(formatted))
                {
                    activitySummary = formatted;
                    activityTime = latestActivity.View.ObservedAt;
                    activityKey = $"{latestActivity.View.BranchId:N}:{latestActivity.View.Sequence}:{latestActivity.View.ActivityId}:{latestActivity.View.ObservedAt.UtcTicks}:{latestActivity.View.Status}:{latestActivity.View.Summary}";
                    hasActivity = true;
                }
            }
        }
        if (!hasActivity)
            lastObservedActivityKey = null;

        if (hasActivity && (!hasMessage || activityTime > messageTime || (activityTime == messageTime && messageFromUser)))
        {
            if (!string.Equals(lastObservedActivityKey, activityKey, StringComparison.Ordinal) || !viewed.HasServerTraceSummary)
            {
                lastObservedActivityKey = activityKey;
                viewed.SetLiveTraceSummary(activitySummary, activityTime);
            }
            return;
        }

        if (hasMessage)
        {
            // Do not let an already-loaded historical message overwrite a newer server trace summary (e.g. tool activity).
            if (viewed.HasServerTraceSummary && messageTime <= viewed.LastActiveAt)
                return;
            viewed.SetLiveTraceSummary(messageSummary, messageTime);
            return;
        }

        if (!IsHistoryLoading && timelineFolderBranchId == viewed.BranchId && Items.Count == 0 && !hasActivity)
            viewed.SetLiveTraceSummary(null);
    }

    private string? FormatLiveActivitySummary(ChatListActivityRowViewModel row)
    {
        var view = row.View;
        var snippet = FormatCompactLine(view.Summary);
        if (string.IsNullOrEmpty(snippet))
        {
            snippet = view.Kind switch
            {
                "plan" => view.Subtype switch
                {
                    "initial" => Loc.T("Chat.List.Plan.initial"),
                    "adjustment" => Loc.T("Chat.List.Plan.adjustment"),
                    "cleared" => Loc.T("Chat.List.Plan.cleared"),
                    _ => Loc.T("Chat.List.Plan.adjustment")
                },
                "tool" => view.Subtype switch
                {
                    "command" => Loc.IsEnglish ? "Run command" : "执行命令",
                    "edit" => Loc.IsEnglish ? "Edit file" : "编辑文件",
                    "read" => Loc.IsEnglish ? "Read file" : "读取文件",
                    "search" => Loc.T("Chat.List.Tool.search"),
                    "fetch" => Loc.IsEnglish ? "Fetch web" : "抓取网页",
                    "skill" => Loc.IsEnglish ? "Load Skill" : "加载 Skill",
                    _ => Loc.IsEnglish ? "Tool call" : "工具调用"
                },
                "skill" => Loc.IsEnglish ? "Load Skill" : "加载 Skill",
                "subagent" => Loc.IsEnglish ? "Subagent activity" : "子代理活动",
                _ => null
            };
        }
        if (string.IsNullOrEmpty(snippet)) return null;

        var author = Members.FirstOrDefault(member => member.AgentId == view.AgentId)?.Name
            ?? (DirectPeer?.AgentId == view.AgentId ? DirectPeer.Name : null)
            ?? row.OwnerName;
        return string.IsNullOrWhiteSpace(author) ? snippet : $"{author}：{snippet}";
    }

    private static string? FormatLiveBranchSnippet(MessageItemViewModel message)
    {
        var text = FormatCompactLine(message.Body);
        if (!string.IsNullOrEmpty(text)) return text;
        if (message.HasAttachments) return Loc.IsEnglish ? "[Attachment]" : "[附件]";
        return null;
    }

    private static string? FormatCompactLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var rawLine in text.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("```", StringComparison.Ordinal)) continue;
            while (trimmed.Length > 0 && (trimmed[0] == '#' || trimmed[0] == '>'))
                trimmed = trimmed[1..].TrimStart();
            if (trimmed.Length == 0) continue;
            return Shorten(trimmed, 72);
        }
        return null;
    }

    private static string Shorten(string text, int length)
    {
        var singleLine = text.ReplaceLineEndings(" ");
        return singleLine.Length <= length ? singleLine : singleLine[..length] + "…";
    }
}
